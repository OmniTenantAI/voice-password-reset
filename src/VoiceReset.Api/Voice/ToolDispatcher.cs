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
            "Start account recovery as soon as the caller has said their whole account identifier. If you are unsure of any character, ask them to say it again instead of calling this. Never say any character of the identifier aloud, before or after you call it.",
            new
            {
                type = "object",
                properties = new
                {
                    account_identifier = new { type = "string", description = "Only the identifier's own letters and digits, in order, from the caller's latest complete saying of it. When a caller gives a letter with a word, send the letter and leave the word out: 'C as in Charlie' is C." },
                },
                required = new[] { "account_identifier" },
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

    /// <summary>The named argument as text, or null when it is missing or neither text nor a number.</summary>
    public static string? Text(JsonElement arguments, string property) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString()
            : null;
}
