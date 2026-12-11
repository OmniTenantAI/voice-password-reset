using System.Text.Json;

namespace VoiceReset.Api.Services.Http;

/// <summary>
/// The JSON this service exchanges with the enterprise services: every request body it sends and
/// every reply it accepts. PROVISIONAL: written from the challenge brief, not from the mock
/// contract, which has not been supplied. Fitting the adapters to the contract means editing this
/// file and the route templates in configuration; the interfaces and everything above them stay.
///
/// Rules that hold whatever the contract says:
/// - A reply that is not recognised throws; it is never read as a result.
/// - A result that grants something (code sent, verified, link sent, completed, a ticket
///   reference) is believed only on a 2xx status.
/// - Property names and status words are matched without regard to case, underscores or hyphens.
/// </summary>
public static class Wire
{
    private const string GenericViolation = "It does not meet the password policy.";

    // ---- requests ---------------------------------------------------------------------------

    public static object StartRecovery(string accountIdentifier) => new { accountIdentifier };

    public static object SubmitCode(string code) => new { code };

    public static object CompleteReset(string linkToken, string newPassword) => new { token = linkToken, newPassword };

    public static object Ticket(TicketRequest ticket) => new
    {
        sessionId = ticket.SessionId,
        recoveryId = ticket.RecoveryId,
        outcome = ticket.Outcome.ToString().ToLowerInvariant(),
        reason = ticket.Reason,
        receiptId = ticket.ReceiptId,
    };

    // ---- replies ----------------------------------------------------------------------------

    public static StartRecoveryResult ReadStart(Reply reply) => Status(reply) switch
    {
        "codesent" or "sent" or "started" when reply.IsSuccess && Text(reply.Body, "recoveryId", "id") is { Length: > 0 } id
            => new StartRecoveryResult(StartRecoveryKind.CodeSent, id),
        "unknownaccount" or "unknown" or "notfound" => new StartRecoveryResult(StartRecoveryKind.UnknownAccount, null),
        "throttled" or "ratelimited" => new StartRecoveryResult(StartRecoveryKind.Throttled, null),
        _ => throw new EnterpriseContractException("start recovery", reply.Status),
    };

    public static VerifyResult ReadVerify(Reply reply) => Status(reply) switch
    {
        "verified" when reply.IsSuccess => new VerifyResult(VerifyKind.Verified),
        "wrong" or "incorrect" or "invalidcode" => new VerifyResult(VerifyKind.Wrong, Number(reply.Body, "attemptsRemaining", "remainingAttempts")),
        "exhausted" or "attemptsexhausted" or "locked" => new VerifyResult(VerifyKind.Exhausted),
        "expired" or "codeexpired" => new VerifyResult(VerifyKind.Expired),
        "throttled" or "ratelimited" => new VerifyResult(VerifyKind.Throttled),
        _ => throw new EnterpriseContractException("submit code", reply.Status),
    };

    public static LinkResult ReadLink(Reply reply) => Status(reply) switch
    {
        "sent" or "linksent" when reply.IsSuccess => new LinkResult(LinkKind.Sent),
        "notverified" or "unverified" => new LinkResult(LinkKind.NotVerified),
        "throttled" or "ratelimited" => new LinkResult(LinkKind.Throttled),
        _ => throw new EnterpriseContractException("request reset link", reply.Status),
    };

    /// <summary>Only a 2xx confirms a cancellation.</summary>
    public static bool ReadCancel(Reply reply) =>
        reply.IsSuccess ? true : throw new EnterpriseContractException("cancel recovery", reply.Status);

    /// <summary>
    /// <paramref name="submittedPassword"/> is used only to make sure the backend's description of
    /// a rejection does not carry it back.
    /// </summary>
    public static ResetSubmitResult ReadComplete(Reply reply, string submittedPassword)
    {
        var status = Status(reply);
        if (status is "completed" or "resetcompleted" && reply.IsSuccess)
        {
            return new ResetSubmitResult(ResetSubmitKind.Completed);
        }

        if (status is "policyviolation" or "policyrejected" or "rejected")
        {
            // A rejection that gives no readable reason is still a rejection the caller may retry.
            return new ResetSubmitResult(
                ResetSubmitKind.PolicyViolation,
                Violation(reply.Body, submittedPassword) ?? new PolicyViolation("policy_violation", GenericViolation, "policy_violation"));
        }

        // A bare 404 is not taken for a spent link: a wrong route answers the same way.
        if (status is "invalidorexpiredlink" or "invalidorexpired" or "invalid" or "expired" or "used" or "notfound")
        {
            return new ResetSubmitResult(ResetSubmitKind.InvalidOrExpiredLink);
        }

        throw new EnterpriseContractException("complete reset", reply.Status);
    }

    public static ResetStatus ReadStatus(Reply reply)
    {
        var status = Status(reply);
        if (status is "notfound" || (status.Length == 0 && reply.Status == 404))
        {
            return new ResetStatus(ResetStatusKind.NotFound);
        }

        return status switch
        {
            "completed" when reply.IsSuccess => new ResetStatus(
                ResetStatusKind.Completed,
                Clean(Text(reply.Body, "receiptId", "receipt"), 128) is { Length: > 0 } receipt ? receipt : null,
                Unlock(reply.Body)),
            "pending" or "inprogress" when reply.IsSuccess => new ResetStatus(ResetStatusKind.Pending, LastViolation: Violation(reply.Body, null)),
            "expired" or "cancelled" or "canceled" => new ResetStatus(ResetStatusKind.Expired),
            _ => throw new EnterpriseContractException("reset status", reply.Status),
        };
    }

    public static string ReadTicket(Reply reply) =>
        reply.IsSuccess && Clean(Text(reply.Body, "reference", "ticketReference", "ticketId", "id"), 128) is { Length: > 0 } reference
            ? reference
            : throw new EnterpriseContractException("record ticket", reply.Status);

    // ---- reading ----------------------------------------------------------------------------

    private static string Status(Reply reply) =>
        reply.Status == 429 ? "throttled" : Token(Text(reply.Body, "status", "result", "outcome", "state"));

    // An unlock the reply does not mention is not owed. One it mentions in a way this cannot
    // read is treated as pending, so the agent never announces an unlock it cannot see.
    private static UnlockState Unlock(JsonElement body)
    {
        if (!Find(body, out var value, "unlock", "unlockStatus", "unlockState") || value.ValueKind == JsonValueKind.Null)
        {
            return UnlockState.NotRequired;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (Find(value, out var required, "required") && required.ValueKind == JsonValueKind.False)
            {
                return UnlockState.NotRequired;
            }

            if (Find(value, out var completed, "completed") && completed.ValueKind == JsonValueKind.True)
            {
                return UnlockState.Completed;
            }

            return UnlockWord(Text(value, "status", "state"));
        }

        return UnlockWord(value.ValueKind == JsonValueKind.String ? value.GetString() : null);
    }

    private static UnlockState UnlockWord(string? word) => Token(word) switch
    {
        "notrequired" or "none" or "notneeded" => UnlockState.NotRequired,
        "completed" or "unlocked" or "done" => UnlockState.Completed,
        _ => UnlockState.Pending,
    };

    // Only a code and a bounded description are taken from a rejection. A description that
    // repeats the submitted password is replaced: it would otherwise reach the voice agent.
    // The agent announces a rejection once per occurrence id; without one, once per code.
    private static PolicyViolation? Violation(JsonElement body, string? submittedPassword)
    {
        if (!Find(body, out var violation, "violation", "policyViolation", "lastViolation") || violation.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var code = new string([.. (Text(violation, "code", "violationCode") ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.').Take(64)]);
        if (code.Length == 0)
        {
            return null;
        }

        var description = Clean(Text(violation, "description", "message"), 200);
        if (submittedPassword is { Length: > 0 })
        {
            if (code.Contains(submittedPassword, StringComparison.OrdinalIgnoreCase))
            {
                code = "policy_violation";
            }

            if (description.Contains(submittedPassword, StringComparison.OrdinalIgnoreCase))
            {
                description = "";
            }
        }

        if (description.Length == 0)
        {
            description = GenericViolation;
        }

        return new PolicyViolation(code, description, Clean(Text(violation, "occurrenceId", "id", "occurredAt"), 64) is { Length: > 0 } id ? id : code);
    }

    private static bool Find(JsonElement body, out JsonElement value, params string[] names)
    {
        if (body.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                var wanted = Token(name);
                foreach (var property in body.EnumerateObject())
                {
                    if (Token(property.Name) == wanted)
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }
        }

        value = default;
        return false;
    }

    private static string? Text(JsonElement body, params string[] names) =>
        Find(body, out var value, names)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static int? Number(JsonElement body, params string[] names) =>
        Find(body, out var value, names) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string Token(string? value) =>
        value is null ? "" : new string([.. value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private static string Clean(string? value, int maxLength)
    {
        var text = new string([.. (value ?? "").Where(c => !char.IsControl(c))]).Trim();
        return text.Length <= maxLength ? text : text[..maxLength];
    }
}
