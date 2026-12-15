using System.Text.Json;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Web;

namespace VoiceReset.Api.Voice;

public sealed record ToolDefinition(string Name, string Description, object Parameters);

/// <summary>
/// The whole surface the model can reach. No tool takes a session id, and only the first takes
/// an account: the session comes from the connection being served, never from an argument.
/// A tool call is a proposal; <see cref="RecoveryOrchestrator"/> decides whether it happens.
/// </summary>
public sealed class ToolDispatcher(RecoveryOrchestrator orchestrator, ToolTrace? trace = null)
{
    public const string EndCall = "end_call";

    private static readonly object NoParameters = new { type = "object", properties = new { }, required = Array.Empty<string>() };

    public static readonly IReadOnlyList<ToolDefinition> Tools =
    [
        new("start_recovery",
            "Start account recovery once the caller has said their account identifier and confirmed you heard it correctly.",
            new
            {
                type = "object",
                properties = new
                {
                    account_identifier = new { type = "string", description = "The identifier exactly as the caller said it, character by character." },
                    caller_confirmed = new { type = "boolean", description = "True only if, in this call, you read this identifier back aloud one character at a time and the caller then said it was right. Otherwise false: nothing is started and you will be told to read it back." },
                },
                required = new[] { "account_identifier", "caller_confirmed" },
            }),
        new("submit_verification_code",
            "Submit the verification code the caller read out. Call it only when you have every digit from one complete reading; never combine it with digits from an earlier, partial reading. Never say any digit of the code aloud, before or after you call it.",
            new
            {
                type = "object",
                properties = new { code = new { type = "string", description = "All digits of the code, in order, from the caller's latest complete reading only." } },
                required = new[] { "code" },
            }),
        new("resend_code", "Send a new verification code to the same inbox after the caller agrees.", NoParameters),
        new("request_reset_link", "After verification, send the secure reset link to the caller's registered inbox.", NoParameters),
        new("check_reset_status", "Ask the reset system whether the caller has completed the reset in the browser.", NoParameters),
        new("escalate",
            "Open a support ticket for human follow-up. No person joins this call.",
            new
            {
                type = "object",
                properties = new
                {
                    reason = new { type = "string", @enum = RecoveryOrchestrator.EscalationReasons.ToArray() },
                },
                required = new[] { "reason" },
            }),
        new("cancel_recovery", "Stop the recovery because the caller asked to stop.", NoParameters),
        new(EndCall, "Hang up after you have said goodbye.", NoParameters),
    ];

    public async Task<ToolOutcome> InvokeAsync(string sessionId, string name, JsonElement arguments, CancellationToken ct)
    {
        var outcome = await DispatchAsync(sessionId, name, arguments, ct);
        trace?.Record(sessionId, SafeName(name), outcome.Status);
        return outcome;
    }

    /// <summary>The name if it is one of the tools, else "unknown": what a model or a caller put there is never kept or logged.</summary>
    public static string SafeName(string name) => Tools.Any(tool => tool.Name == name) ? name : "unknown";

    private Task<ToolOutcome> DispatchAsync(string sessionId, string name, JsonElement arguments, CancellationToken ct) => name switch
    {
        // A model that says it has not confirmed the identifier is sent back to read it out. One that
        // leaves the answer out is taken at its word, as before: the read-back is a courtesy to the
        // caller, not a control, since an identifier proves nothing about who is calling.
        "start_recovery" when Unconfirmed(arguments) => Task.FromResult(ToolOutcome.ConfirmIdentifier),
        "start_recovery" => orchestrator.StartRecoveryAsync(sessionId, Text(arguments, "account_identifier"), ct),
        "submit_verification_code" => orchestrator.SubmitCodeAsync(sessionId, Text(arguments, "code"), ct),
        "resend_code" => orchestrator.ResendCodeAsync(sessionId, ct),
        "request_reset_link" => orchestrator.RequestResetLinkAsync(sessionId, ct),
        "check_reset_status" => orchestrator.CheckResetStatusAsync(sessionId, ct),
        "escalate" => orchestrator.EscalateAsync(sessionId, Text(arguments, "reason"), ct),
        "cancel_recovery" => orchestrator.CancelAsync(sessionId, ct),
        EndCall => Task.FromResult(new ToolOutcome("ending", "The call is ending.", EndCall: true)),
        _ => Task.FromResult(new ToolOutcome("unknown_tool", "There is no such tool. Nothing changed.")),
    };

    private static bool Unconfirmed(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("caller_confirmed", out var confirmed)
        && confirmed.ValueKind == JsonValueKind.False;

    private static string? Text(JsonElement arguments, string property) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString()
            : null;
}
