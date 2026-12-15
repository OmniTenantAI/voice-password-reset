using System.Text.Json;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services.Mock;
using VoiceReset.Api.Voice;

namespace VoiceReset.Api.Web;

/// <summary>
/// Stand-in mode only, and only when Mocks:DevEndpoints is set. Drives the same tool surface the
/// voice agent uses, and shows the stand-in inbox, so the journey can be run and restarted
/// without telephony. Every route here is refused without the dev key when one is configured
/// (<see cref="DevAccess"/>); the session view shows what a caller must never learn (whether
/// the account exists).
/// </summary>
public static class DevEndpoints
{
    public static void MapDevEndpoints(this WebApplication app)
    {
        var dev = app.MapGroup("/dev").AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<DevAccess>().Allows(context.HttpContext.Request)
                ? await next(context)
                : Results.Unauthorized());

        dev.MapGet("/inbox/{account}", (string account, MockEnterprise enterprise) => enterprise.ReadInbox(account));

        dev.MapGet("/accounts", (MockEnterprise enterprise) =>
            enterprise.Accounts.Select(account => new { account.Identifier, account.Locked }));

        dev.MapGet("/tickets", (MockTicketService tickets) =>
            tickets.Tickets.Select(t => new { t.Reference, t.Ticket.SessionId, Outcome = t.Ticket.Outcome.ToString(), t.Ticket.Reason, t.Ticket.ReceiptId, At = tickets.RecordedAt(t.Reference) }));

        // The tool surface exactly as the model is given it.
        dev.MapGet("/tools", () => ToolDispatcher.Tools);

        dev.MapPost("/calls", async (RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            var session = await orchestrator.BeginCallAsync("dev-" + Guid.NewGuid().ToString("N"), ct);
            return new { sessionId = session.Id, startedAt = session.CreatedAt, greeting = AgentPrompt.Greeting };
        });

        dev.MapPost("/calls/{sessionId}/tools/{name}", async (
            string sessionId, string name, HttpRequest request, ToolDispatcher tools, RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            if (await orchestrator.GetStateAsync(sessionId, ct) is null)
            {
                return Results.NotFound();
            }

            // Read rather than trust Content-Length: a chunked body has none.
            JsonElement arguments = default;
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    arguments = JsonSerializer.Deserialize<JsonElement>(body);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }
            }

            await orchestrator.HeartbeatAsync(sessionId, ct);
            var outcome = await tools.InvokeAsync(sessionId, name, arguments, ct);
            return Results.Ok(new { status = outcome.Status, guidance = outcome.Guidance, endCall = outcome.EndCall });
        });

        // The call's audio without the telephone: the same bridge ACS's audio socket gets, speaking
        // the same messages, for a session started over /dev/calls. Absent unless the voice service
        // is configured.
        dev.Map("/calls/{sessionId}/audio", async (string sessionId, HttpContext context, ISessionStore store) =>
        {
            if (context.RequestServices.GetService<CallBridgeFactory>() is not { } bridges
                || await store.GetAsync(sessionId, context.RequestAborted) is not { CallActive: true } session
                || session.State.IsTerminal())
            {
                return Results.NotFound();
            }

            if (!context.WebSockets.IsWebSocketRequest)
            {
                return Results.BadRequest();
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await bridges.Create(sessionId, callConnectionId: null, socket).RunAsync(context.RequestAborted);
            return Results.Empty;
        });

        dev.MapPost("/calls/{sessionId}/hangup", async (string sessionId, RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            if (await orchestrator.GetStateAsync(sessionId, ct) is null)
            {
                return Results.NotFound();
            }

            await orchestrator.CallEndedAsync(sessionId, ct);
            return Results.NoContent();
        });

        dev.MapGet("/calls/{sessionId}", async (string sessionId, ISessionStore store, IOptions<RecoveryOptions> options, ToolTrace trace, CancellationToken ct) =>
            await store.GetAsync(sessionId, ct) is { } session
                ? Results.Ok(new
                {
                    state = session.State.ToString(),
                    session.CallActive,
                    session.AccountIdentifier,
                    session.Decoy,
                    session.ChallengesIssued,
                    maxChallenges = options.Value.MaxChallengesPerCall,
                    codeExpiresAt = session.CodeSentAt + options.Value.CodeLifetime,
                    linkExpiresAt = session.LinkSentAt + options.Value.LinkLifetime,
                    outcome = session.Outcome?.ToString(),
                    session.CloseReason,
                    session.ReceiptId,
                    session.Unlocked,
                    session.TicketSettled,
                    session.TicketReference,
                    tools = trace.For(sessionId),
                })
                : Results.NotFound());

        // What was said on recent calls, as CallTranscript kept it: redacted on the way in, in
        // memory only. Absent where no transcript is kept.
        dev.MapGet("/transcripts", (HttpContext context) =>
        {
            if (context.RequestServices.GetService<CallTranscript>() is not { } transcript)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { redaction = TranscriptView.Redaction, calls = transcript.Recent() });
        });

        dev.MapGet("/calls/{sessionId}/transcript", async (string sessionId, string? format, HttpContext context, ISessionStore store, CancellationToken ct) =>
        {
            if (context.RequestServices.GetService<CallTranscript>() is not { } transcript || await store.GetAsync(sessionId, ct) is null)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "no-store";
            var lines = transcript.For(sessionId);
            return format == "text"
                ? Results.Text(TranscriptView.Text(sessionId, lines), "text/plain", System.Text.Encoding.UTF8)
                : Results.Ok(new { sessionId, redaction = TranscriptView.Redaction, lines });
        });
    }
}
