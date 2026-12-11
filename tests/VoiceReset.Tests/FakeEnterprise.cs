using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Tests;

internal sealed record RecordedRequest(HttpMethod Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// The enterprise services as three remote hosts, speaking the provisional wire format over the
/// stand-ins' rules. Each host wants its own credential and refuses a mutating call that has no
/// idempotency key. Every request is recorded as it arrived.
/// </summary>
internal sealed class FakeEnterprise : HttpMessageHandler
{
    public const string IdentityUrl = "https://identity.test/api";
    public const string ResetUrl = "https://reset-backend.test";
    public const string TicketsUrl = "https://tickets.test/v1";
    public const string IdentityKey = "identity-credential-7f3a";
    public const string ResetKey = "Bearer reset-credential-91bc";
    public const string TicketsKey = "tickets-credential-c2d4";

    private readonly ConcurrentQueue<RecordedRequest> _requests = new();

    public MockEnterprise Enterprise { get; } = new(
        Options.Create(new MockOptions { ResetBaseUrl = "https://voice.example.test/reset" }), TimeProvider.System);

    public MockTicketService Tickets { get; } = new();

    public IReadOnlyList<RecordedRequest> Requests => [.. _requests];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        _requests.Enqueue(new RecordedRequest(request.Method, request.RequestUri!, headers, body));

        var (credentialHeader, credential) = request.RequestUri!.Host switch
        {
            "identity.test" => ("x-api-key", IdentityKey),
            "reset-backend.test" => ("Authorization", ResetKey),
            _ => ("x-api-key", TicketsKey),
        };
        if (!headers.TryGetValue(credentialHeader, out var sent) || sent != credential)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        headers.TryGetValue("Idempotency-Key", out var key);
        if (request.Method == HttpMethod.Post && key is null && !request.RequestUri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        var json = body.Length > 0 ? JsonSerializer.Deserialize<JsonElement>(body) : default;
        var path = request.RequestUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();

        return (request.RequestUri.Host, request.Method.Method, path) switch
        {
            ("identity.test", "POST", ["api", "recoveries"]) => Start(await Enterprise.StartRecoveryAsync(json.GetProperty("accountIdentifier").GetString()!, key!, ct)),
            ("identity.test", "POST", ["api", "recoveries", var id, "verify"]) => Verify(await Enterprise.SubmitCodeAsync(id, json.GetProperty("code").GetString()!, key!, ct)),
            ("identity.test", "POST", ["api", "recoveries", var id, "reset-link"]) => Link(await Enterprise.RequestResetLinkAsync(id, key!, ct)),
            ("identity.test", "POST", ["api", "recoveries", var id, "cancel"]) => await CancelAsync(id, ct),
            ("reset-backend.test", "POST", ["resets", "complete"]) => Complete(await Enterprise.CompleteAsync(
                json.GetProperty("token").GetString()!, json.GetProperty("newPassword").GetString()!, key!, ct)),
            ("reset-backend.test", "GET", ["resets", var id]) => Status(await Enterprise.GetStatusAsync(id, ct)),
            ("tickets.test", "POST", ["v1", "tickets"]) => await TicketAsync(json, key!, ct),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Start(StartRecoveryResult result) => result.Kind switch
    {
        StartRecoveryKind.CodeSent => Json(HttpStatusCode.OK, new { status = "code_sent", recoveryId = result.RecoveryId }),
        StartRecoveryKind.UnknownAccount => Json(HttpStatusCode.OK, new { status = "unknown_account" }),
        _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
    };

    private static HttpResponseMessage Verify(VerifyResult result) => result.Kind switch
    {
        VerifyKind.Verified => Json(HttpStatusCode.OK, new { status = "verified" }),
        VerifyKind.Wrong => Json(HttpStatusCode.OK, new { status = "wrong", attemptsRemaining = result.AttemptsRemaining }),
        VerifyKind.Exhausted => Json(HttpStatusCode.OK, new { status = "exhausted" }),
        VerifyKind.Expired => Json(HttpStatusCode.OK, new { status = "expired" }),
        _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
    };

    private static HttpResponseMessage Link(LinkResult result) => result.Kind switch
    {
        LinkKind.Sent => Json(HttpStatusCode.Accepted, new { status = "sent" }),
        LinkKind.NotVerified => Json(HttpStatusCode.Conflict, new { status = "not_verified" }),
        _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
    };

    private async Task<HttpResponseMessage> CancelAsync(string recoveryId, CancellationToken ct)
    {
        await Enterprise.CancelAsync(recoveryId, ct);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private static HttpResponseMessage Complete(ResetSubmitResult result) => result.Kind switch
    {
        ResetSubmitKind.Completed => Json(HttpStatusCode.OK, new { status = "completed" }),
        ResetSubmitKind.PolicyViolation => Json(HttpStatusCode.UnprocessableEntity, new { status = "policy_violation", violation = Violation(result.Violation!) }),
        _ => Json(HttpStatusCode.Gone, new { status = "invalid_or_expired_link" }),
    };

    private static HttpResponseMessage Status(ResetStatus status) => status.Kind switch
    {
        ResetStatusKind.Completed => Json(HttpStatusCode.OK, new
        {
            status = "completed",
            receiptId = status.ReceiptId,
            unlock = status.Unlock switch { UnlockState.Completed => "completed", UnlockState.Pending => "pending", _ => "not_required" },
        }),
        ResetStatusKind.Pending => Json(HttpStatusCode.OK, new { status = "pending", lastViolation = status.LastViolation is { } v ? Violation(v) : null }),
        ResetStatusKind.Expired => Json(HttpStatusCode.OK, new { status = "expired" }),
        _ => Json(HttpStatusCode.NotFound, new { status = "not_found" }),
    };

    private async Task<HttpResponseMessage> TicketAsync(JsonElement json, string key, CancellationToken ct)
    {
        var request = new TicketRequest(
            json.GetProperty("sessionId").GetString()!,
            json.GetProperty("recoveryId").GetString(),
            Enum.Parse<TicketOutcome>(json.GetProperty("outcome").GetString()!, ignoreCase: true),
            json.GetProperty("reason").GetString()!,
            json.GetProperty("receiptId").GetString());
        return Json(HttpStatusCode.Created, new { reference = await Tickets.RecordAsync(request, key, ct) });
    }

    private static object Violation(PolicyViolation violation) =>
        new { code = violation.Code, description = violation.Description, occurrenceId = violation.OccurrenceId };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}

/// <summary>A handler that answers from a script and records what it was sent.</summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _replies = new();

    public List<RecordedRequest> Requests { get; } = [];

    public ScriptedHandler Reply(HttpStatusCode status, string? json = null, string contentType = "application/json")
    {
        _replies.Enqueue(() => json is null
            ? new HttpResponseMessage(status)
            : new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, contentType) });
        return this;
    }

    public ScriptedHandler Reply(Func<HttpResponseMessage> reply)
    {
        _replies.Enqueue(reply);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(new RecordedRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
        return _replies.Dequeue()();
    }
}

/// <summary>Everything a host logs, scopes included, at whatever level it was asked for.</summary>
internal sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Capture(categoryName, Lines);

    public void Dispose()
    {
    }

    private sealed class Capture(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            lines.Enqueue($"{category} scope {state}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{category} {formatter(state, exception)} {exception}");
    }
}
