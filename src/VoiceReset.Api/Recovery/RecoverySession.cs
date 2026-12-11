using System.Text.Json.Serialization;
using VoiceReset.Api.Services;

namespace VoiceReset.Api.Recovery;

public enum RecoveryState
{
    CollectingIdentifier,
    CodeSent,
    Verified,
    LinkSent,

    // Terminal states. Keep them after LinkSent: IsTerminal depends on the order.
    ResetConfirmed,
    VerificationExhausted,
    LinkExpired,
    Escalated,
    Cancelled,
    Abandoned,
    Unconfirmed,
}

public static class RecoveryStateExtensions
{
    public static bool IsTerminal(this RecoveryState state) => state >= RecoveryState.ResetConfirmed;
}

/// <summary>
/// One call's recovery attempt. It lives in the durable store and is the only place the
/// account binding and the current step are kept: the model never supplies either.
/// </summary>
public sealed class RecoverySession
{
    public required string Id { get; init; }

    /// <summary>The telephony platform's id for the call; a duplicate incoming-call event maps to the same session.</summary>
    public required string CallKey { get; init; }

    public string? CallConnectionId { get; set; }

    public RecoveryState State { get; set; } = RecoveryState.CollectingIdentifier;

    public string? AccountIdentifier { get; set; }

    /// <summary>The issuer's handle for the recovery. Null while the session is a decoy.</summary>
    public string? IssuerRecoveryId { get; set; }

    /// <summary>
    /// True when the issuer would not start a recovery (unknown account, throttled). The caller
    /// is walked down the same path as a real recovery and fails verification in the ordinary way.
    /// </summary>
    public bool Decoy { get; set; }

    public List<string> DecoySubmissionKeys { get; set; } = [];

    public int ChallengesIssued { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? CodeSentAt { get; set; }

    public DateTimeOffset? LinkSentAt { get; set; }

    /// <summary>
    /// When the issuer was first asked for a reset link. Set before the request, so it is known
    /// even when the answer never arrived: from then on a link may be out.
    /// </summary>
    public DateTimeOffset? LinkRequestedAt { get; set; }

    /// <summary>True once the issuer was asked to start a recovery, whether or not it answered.</summary>
    public bool StartAttempted { get; set; }

    public bool CallActive { get; set; } = true;

    /// <summary>Touched while a process is serving the call's audio. A stale value on an active call means that process died.</summary>
    public DateTimeOffset LastSeenAt { get; set; }

    public string? LastViolationSeen { get; set; }

    public string? ReceiptId { get; set; }

    public bool Unlocked { get; set; }

    public TicketOutcome? Outcome { get; set; }

    /// <summary>A fixed-vocabulary reason for the terminal state. Never free text from the caller or the model.</summary>
    public string? CloseReason { get; set; }

    /// <summary>True once the ticket is recorded, or when the session ended with nothing to record.</summary>
    public bool TicketSettled { get; set; }

    public string? TicketReference { get; set; }

    [JsonIgnore]
    public long Version { get; set; }

    /// <summary>Sessions the reconciler still has work on.</summary>
    [JsonIgnore]
    public bool IsOpen => !State.IsTerminal() || !TicketSettled;
}
