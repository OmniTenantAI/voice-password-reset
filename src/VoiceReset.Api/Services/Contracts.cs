namespace VoiceReset.Api.Services;

// These interfaces are this service's view of the interviewer's mock enterprise systems.
// They are written from the challenge brief, not from the mock contract, which has not been
// supplied yet. When it arrives, the HTTP adapters implement these and nothing above them changes.
//
// Every mutating call takes an idempotency key: the caller may retry with the same key after a
// timeout and must get the first call's result, not a second effect.

public enum StartRecoveryKind { CodeSent, UnknownAccount, Throttled }

public sealed record StartRecoveryResult(StartRecoveryKind Kind, string? RecoveryId);

public enum VerifyKind { Verified, Wrong, Exhausted, Expired, Throttled }

public sealed record VerifyResult(VerifyKind Kind, int? AttemptsRemaining = null);

public enum LinkKind { Sent, NotVerified, Throttled }

public sealed record LinkResult(LinkKind Kind);

/// <summary>
/// The issuer owns codes, attempt counters, throttling and expiry, across calls and restarts.
/// This service never sees a code's expected value or a link token.
/// </summary>
public interface IIdentityIssuer
{
    Task<StartRecoveryResult> StartRecoveryAsync(string accountIdentifier, string idempotencyKey, CancellationToken ct);

    Task<VerifyResult> SubmitCodeAsync(string recoveryId, string code, string idempotencyKey, CancellationToken ct);

    Task<LinkResult> RequestResetLinkAsync(string recoveryId, string idempotencyKey, CancellationToken ct);

    Task CancelAsync(string recoveryId, CancellationToken ct);
}

public enum UnlockState { NotRequired, Completed, Pending }

public enum ResetStatusKind { Pending, Completed, Expired, NotFound }

/// <summary>A policy rejection that is safe to describe to the caller. Never carries the password.</summary>
public sealed record PolicyViolation(string Code, string Description, string OccurrenceId);

public sealed record ResetStatus(
    ResetStatusKind Kind,
    string? ReceiptId = null,
    UnlockState Unlock = UnlockState.NotRequired,
    PolicyViolation? LastViolation = null);

public enum ResetSubmitKind { Completed, PolicyViolation, InvalidOrExpiredLink }

public sealed record ResetSubmitResult(ResetSubmitKind Kind, PolicyViolation? Violation = null);

/// <summary>
/// The reset backend enforces password policy and is the only authority on whether a reset
/// completed. <see cref="CompleteAsync"/> is called by the browser form's endpoint only;
/// <see cref="GetStatusAsync"/> is the only thing the voice side ever reads.
/// </summary>
public interface IResetService
{
    Task<ResetSubmitResult> CompleteAsync(string linkToken, string newPassword, string idempotencyKey, CancellationToken ct);

    Task<ResetStatus> GetStatusAsync(string recoveryId, CancellationToken ct);
}

public enum TicketOutcome { Resolved, Escalated, Cancelled, Abandoned, Expired, Unconfirmed }

public sealed record TicketRequest(string SessionId, string? RecoveryId, TicketOutcome Outcome, string Reason, string? ReceiptId);

public interface ITicketService
{
    /// <summary>Records one ticket per idempotency key and returns its reference.</summary>
    Task<string> RecordAsync(TicketRequest ticket, string idempotencyKey, CancellationToken ct);
}

/// <summary>Ends a live call. The telephony layer implements it; the recovery core only asks.</summary>
public interface ICallControl
{
    Task HangUpAsync(string callConnectionId, CancellationToken ct);
}
