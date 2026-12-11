using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Communication.CallAutomation;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;

namespace VoiceReset.Api.Voice;

/// <summary>Which calls this instance is serving. Keeps the concurrency cap and one bridge per call.</summary>
public sealed class CallRegistry
{
    private readonly ConcurrentDictionary<string, bool> _calls = new();

    public int Count => _calls.Count;

    public bool TryReserve(string sessionId, int limit)
    {
        if (_calls.Count >= limit)
        {
            return false;
        }

        _calls.TryAdd(sessionId, false);
        return true;
    }

    /// <summary>True once per answered call: a second audio connection for the same call is refused.</summary>
    public bool TryStartBridge(string sessionId) => _calls.TryUpdate(sessionId, true, false);

    public void Release(string sessionId) => _calls.TryRemove(sessionId, out _);
}

public static class VoiceModule
{
    private const string AcsScheme = "AcsCallAutomation";
    private const string AcsPolicy = "AcsCallAutomation";
    private const string AcsIssuer = "https://acscallautomation.communication.azure.com";

    /// <summary>
    /// Registers the telephony side. Without ACS and Voice Live configuration the service still
    /// runs (form, recovery core, reconciler) and simply takes no calls.
    /// </summary>
    public static VoiceOptions AddVoice(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(VoiceOptions.Section).Get<VoiceOptions>() ?? new VoiceOptions();
        if (!options.TelephonyConfigured)
        {
            services.AddSingleton<ICallControl, NoCallControl>();
            return options;
        }

        services.AddSingleton<TokenCredential>(_ => new DefaultAzureCredential());
        services.AddSingleton(provider => string.IsNullOrWhiteSpace(options.AcsConnectionString)
            ? new CallAutomationClient(new Uri(options.AcsEndpoint!), provider.GetRequiredService<TokenCredential>())
            : new CallAutomationClient(options.AcsConnectionString));
        services.AddSingleton<ICallControl, AcsCallControl>();
        services.AddSingleton<CallRegistry>();
        services.AddSingleton<IVoiceConnector, VoiceLiveConnector>();
        services.AddSingleton<CallBridgeFactory>();

        // ACS signs its mid-call callbacks and its audio WebSocket. With the resource id configured,
        // both are refused without a valid token; without it, the unguessable session id in the
        // path is the only guard, which the setup notes call out as a limitation.
        var authentication = services.AddAuthentication();
        services.AddAuthorization(authorization =>
        {
            if (string.IsNullOrWhiteSpace(options.AcsResourceId))
            {
                authorization.AddPolicy(AcsPolicy, policy => policy.RequireAssertion(_ => true));
                return;
            }

            authorization.AddPolicy(AcsPolicy, policy => policy
                .AddAuthenticationSchemes(AcsScheme)
                .RequireAuthenticatedUser());
        });

        if (!string.IsNullOrWhiteSpace(options.AcsResourceId))
        {
            authentication.AddJwtBearer(AcsScheme, jwt =>
            {
                jwt.MetadataAddress = AcsIssuer + "/calling/.well-known/acsopenidconfiguration";
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = AcsIssuer,
                    ValidAudience = options.AcsResourceId,
                };
            });
        }

        return options;
    }

    public static void MapVoice(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapPost("/api/events/incoming-call", HandleIncomingCallAsync);
        app.MapPost("/api/calls/callbacks/{sessionId}", HandleCallbackAsync).RequireAuthorization(AcsPolicy);
        app.Map("/ws/audio/{sessionId}", HandleAudioAsync).RequireAuthorization(AcsPolicy);
    }

    /// <summary>
    /// Event Grid webhook. Delivery is at-least-once, so the event id is recorded before anything
    /// is done and a redelivery does nothing. The caller's number is never read: it proves nothing.
    /// </summary>
    private static async Task<IResult> HandleIncomingCallAsync(
        HttpRequest request,
        CallAutomationClient client,
        RecoveryOrchestrator orchestrator,
        ISessionStore store,
        CallRegistry registry,
        IOptions<VoiceOptions> options,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var log = loggers.CreateLogger("VoiceReset.Api.Voice.IncomingCall");
        var voice = options.Value;

        // This route is read before any credential is checked (the handshake carries none), so
        // what an unauthenticated sender can make it do is bounded: a small body, and 400 for
        // anything that is not a list of events.
        if (request.ContentLength > MaxEventBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxEventBytes;
        }

        JsonDocument parsed;
        try
        {
            parsed = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        catch (BadHttpRequestException)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        using var body = parsed;
        if (body.RootElement.ValueKind != JsonValueKind.Array)
        {
            return Results.BadRequest();
        }

        foreach (var gridEvent in body.RootElement.EnumerateArray())
        {
            var eventType = Text(gridEvent, "eventType");
            if (gridEvent.ValueKind != JsonValueKind.Object || !gridEvent.TryGetProperty("data", out var data))
            {
                continue;
            }

            if (eventType == "Microsoft.EventGrid.SubscriptionValidationEvent")
            {
                // The subscription handshake. It grants nothing: events still need the secret below.
                return Text(data, "validationCode") is { } validationCode
                    ? Results.Ok(new { validationResponse = validationCode })
                    : Results.BadRequest();
            }

            if (eventType != "Microsoft.Communication.IncomingCall")
            {
                continue;
            }

            if (!SecretMatches(request, voice.EventGridSecret))
            {
                return Results.Unauthorized();
            }

            var eventId = Text(gridEvent, "id");
            var context = Text(data, "incomingCallContext");
            var correlationId = Text(data, "correlationId");
            if (eventId is null || context is null || correlationId is null)
            {
                continue;
            }

            if (!await store.TryMarkEventProcessedAsync("incoming-call:" + eventId, ct))
            {
                continue;
            }

            var session = await orchestrator.BeginCallAsync(correlationId, ct);
            if (session.CallConnectionId is not null || session.State.IsTerminal())
            {
                continue; // the same call under a different event id
            }

            if (!registry.TryReserve(session.Id, voice.MaxConcurrentCalls))
            {
                // Declining is kinder than answering a call this instance cannot serve well.
                log.LogWarning("Session {SessionId}: at capacity, call declined", session.Id);
                await client.RejectCallAsync(new RejectCallOptions(context) { CallRejectReason = CallRejectReason.Busy }, ct);
                await orchestrator.CallEndedAsync(session.Id, ct);
                continue;
            }

            try
            {
                var origin = voice.PublicBaseUrl!.TrimEnd('/');
                var answer = new AnswerCallOptions(context, new Uri($"{origin}/api/calls/callbacks/{session.Id}"))
                {
                    MediaStreamingOptions = new MediaStreamingOptions(MediaStreamingAudioChannel.Mixed)
                    {
                        TransportUri = new Uri($"{origin.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)}/ws/audio/{session.Id}"),
                        MediaStreamingContent = MediaStreamingContent.Audio,
                        StartMediaStreaming = true,
                        EnableBidirectional = true,
                        AudioFormat = AudioFormat.Pcm24KMono,
                        EnableDtmfTones = true,
                    },
                };
                var answered = await client.AnswerCallAsync(answer, ct);
                await orchestrator.AttachCallAsync(session.Id, answered.Value.CallConnection.CallConnectionId, ct);
                log.LogInformation("Session {SessionId}: call answered", session.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Session {SessionId}: could not answer ({Error})", session.Id, ex.GetType().Name);
                if ((await store.GetAsync(session.Id, ct))?.CallConnectionId is not null)
                {
                    // Another event for the same call won the race to answer it. That call is
                    // live and keeps its session; only this duplicate is dropped.
                    continue;
                }

                registry.Release(session.Id);
                await orchestrator.CallEndedAsync(session.Id, ct);
            }
        }

        return Results.Ok();
    }

    /// <summary>Mid-call events from ACS. Every branch is safe to receive twice.</summary>
    private static async Task<IResult> HandleCallbackAsync(
        string sessionId,
        HttpRequest request,
        RecoveryOrchestrator orchestrator,
        CallRegistry registry,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var log = loggers.CreateLogger("VoiceReset.Api.Voice.Callbacks");
        if (await orchestrator.GetStateAsync(sessionId, ct) is null)
        {
            return Results.NotFound();
        }

        CallAutomationEventBase[] events;
        try
        {
            events = CallAutomationEventParser.ParseMany(await BinaryData.FromStreamAsync(request.Body, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Session {SessionId}: unreadable callback ({Error})", sessionId, ex.GetType().Name);
            return Results.Ok();
        }

        foreach (var callEvent in events)
        {
            switch (callEvent)
            {
                case CallDisconnected or AnswerFailed:
                    registry.Release(sessionId);
                    await orchestrator.CallEndedAsync(sessionId, ct);
                    log.LogInformation("Session {SessionId}: call ended ({Event})", sessionId, callEvent.GetType().Name);
                    break;

                case MediaStreamingFailed or MediaStreamingStopped:
                    log.LogWarning("Session {SessionId}: {Event}", sessionId, callEvent.GetType().Name);
                    break;
            }
        }

        return Results.Ok();
    }

    /// <summary>The call's audio WebSocket, opened by ACS to the address given when the call was answered.</summary>
    private static async Task HandleAudioAsync(
        string sessionId,
        HttpContext context,
        ISessionStore store,
        CallRegistry registry,
        CallBridgeFactory bridges)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var session = await store.GetAsync(sessionId, context.RequestAborted);
        if (session is null || session.State.IsTerminal() || !session.CallActive)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!registry.TryStartBridge(sessionId))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await bridges.Create(sessionId, session.CallConnectionId, socket).RunAsync(context.RequestAborted);
        }
        finally
        {
            registry.Release(sessionId);
        }
    }

    private const int MaxEventBytes = 64 * 1024;

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool SecretMatches(HttpRequest request, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        var presented = request.Headers["x-webhook-secret"].ToString();
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));
    }

    private sealed class AcsCallControl(CallAutomationClient client) : ICallControl
    {
        public Task HangUpAsync(string callConnectionId, CancellationToken ct) =>
            client.GetCallConnection(callConnectionId).HangUpAsync(forEveryone: true, ct);
    }

    private sealed class NoCallControl : ICallControl
    {
        public Task HangUpAsync(string callConnectionId, CancellationToken ct) => Task.CompletedTask;
    }
}
