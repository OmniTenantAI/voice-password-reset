using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Services;

namespace VoiceReset.Api.Recovery;

/// <summary>
/// The policy enforcement point. Every step of a recovery goes through here, and each method
/// checks the session's stored state before it does anything: a tool call made out of order
/// changes nothing. The model proposes; this class decides.
///
/// Guarantees:
/// - A session is bound to one call. No method takes an account or session id from the model
///   after <see cref="StartRecoveryAsync"/>; the caller of this class supplies the session id
///   from the connection it is serving.
/// - "Reset confirmed" is only ever reached from the reset service's own status with a receipt.
/// - A terminal state is persisted before its ticket is written, so a crash between the two
///   leaves a session the reconciler finishes, never a ticket that disagrees with the state.
/// - Log lines carry the session id and status only: no identifier, code, token or password.
/// </summary>
public sealed class RecoveryOrchestrator(
    ISessionStore store,
    IIdentityIssuer issuer,
    IResetService reset,
    ITicketService tickets,
    ICallControl calls,
    IOptions<RecoveryOptions> options,
    TimeProvider time,
    ILogger<RecoveryOrchestrator> log)
{
    public static readonly IReadOnlySet<string> EscalationReasons =
        new HashSet<string>(StringComparer.Ordinal) { "human_requested", "browser_inaccessible", "caller_needs_help" };

    private readonly RecoveryOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public async Task<RecoverySession> BeginCallAsync(string callKey, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return await store.GetOrCreateForCallAsync(
            callKey,
            () => new RecoverySession
            {
                Id = Guid.NewGuid().ToString("N"),
                CallKey = callKey,
                CreatedAt = now,
                LastSeenAt = now,
            },
            ct);
    }

    public Task AttachCallAsync(string sessionId, string callConnectionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            session.CallConnectionId = callConnectionId;
            session.LastSeenAt = time.GetUtcNow();
            await store.SaveAsync(session, ct);
            return ToolOutcome.ResetPending;
        }, ct);

    /// <summary>Marks the call as still served by a live process.</summary>
    public Task HeartbeatAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            session.LastSeenAt = time.GetUtcNow();
            await store.SaveAsync(session, ct);
            return ToolOutcome.ResetPending;
        }, ct);

    public async Task<RecoveryState?> GetStateAsync(string sessionId, CancellationToken ct) =>
        (await store.GetAsync(sessionId, ct))?.State;

    public Task<ToolOutcome> StartRecoveryAsync(string sessionId, string? spokenIdentifier, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            // Re-identifying is allowed only before verification; afterwards the binding is frozen.
            if (session.State is not (RecoveryState.CollectingIdentifier or RecoveryState.CodeSent))
            {
                return ToolOutcome.NotAvailable(session.State);
            }

            var identifier = SpokenInput.NormalizeIdentifier(spokenIdentifier);
            return identifier is null
                ? ToolOutcome.NeedIdentifier
                : await IssueChallengeAsync(session, identifier, ct);
        }, ct);

    public Task<ToolOutcome> ResendCodeAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            return session is { State: RecoveryState.CodeSent, AccountIdentifier: { } identifier }
                ? await IssueChallengeAsync(session, identifier, ct)
                : ToolOutcome.NotAvailable(session.State);
        }, ct);

    public Task<ToolOutcome> SubmitCodeAsync(string sessionId, string? spokenCode, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            if (session.State != RecoveryState.CodeSent)
            {
                return ToolOutcome.NotAvailable(session.State);
            }

            // Only a complete code is a submission. Fragments never reach the issuer.
            var code = SpokenInput.ExtractDigits(spokenCode);
            if (code.Length != _options.CodeLength)
            {
                return ToolOutcome.NeedFullCode(_options.CodeLength);
            }

            var started = time.GetTimestamp();

            // The same code heard twice in one challenge carries the same key, so a repeated
            // utterance or a duplicated tool call is the same submission, not a second attempt.
            var key = $"{session.Id}:code:{session.ChallengesIssued}:{Fingerprint(session.Id, code)}";

            VerifyResult result;
            if (session.Decoy)
            {
                result = SubmitToDecoy(session, key);
            }
            else
            {
                var attempt = await CallAsync(c => issuer.SubmitCodeAsync(session.IssuerRecoveryId!, code, key, c), ct);
                if (!attempt.Succeeded)
                {
                    await PadAsync(started, _options.MinVerifyResponse, ct);
                    return ToolOutcome.ServiceUnavailable;
                }

                result = attempt.Value!;
            }

            await PadAsync(started, _options.MinVerifyResponse, ct);

            switch (result.Kind)
            {
                case VerifyKind.Verified:
                    session.State = RecoveryState.Verified;
                    await store.SaveAsync(session, ct);
                    log.LogInformation("Session {SessionId}: verified", session.Id);
                    return ToolOutcome.Verified;

                case VerifyKind.Wrong:
                    await store.SaveAsync(session, ct);
                    return ToolOutcome.WrongCode(result.AttemptsRemaining);

                case VerifyKind.Expired:
                    return ToolOutcome.CodeExpired;

                case VerifyKind.Exhausted:
                    return await CloseAsync(session, RecoveryState.VerificationExhausted, TicketOutcome.Escalated, "verification_exhausted", ct);

                default:
                    return await CloseAsync(session, RecoveryState.VerificationExhausted, TicketOutcome.Escalated, "verification_throttled", ct);
            }
        }, ct);

    public Task<ToolOutcome> RequestResetLinkAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            if (session.State == RecoveryState.LinkSent)
            {
                // A repeated request does not ask the issuer for a second link.
                return ToolOutcome.LinkSent;
            }

            if (session.State != RecoveryState.Verified)
            {
                return ToolOutcome.NotAvailable(session.State);
            }

            var attempt = await CallAsync(c => issuer.RequestResetLinkAsync(session.IssuerRecoveryId!, $"{session.Id}:link", c), ct);
            if (!attempt.Succeeded)
            {
                return ToolOutcome.ServiceUnavailable;
            }

            if (attempt.Value!.Kind != LinkKind.Sent)
            {
                return await CloseAsync(session, RecoveryState.Escalated, TicketOutcome.Escalated, "link_refused", ct);
            }

            session.State = RecoveryState.LinkSent;
            session.LinkSentAt = time.GetUtcNow();
            await store.SaveAsync(session, ct);
            log.LogInformation("Session {SessionId}: reset link requested", session.Id);
            return ToolOutcome.LinkSent;
        }, ct);

    public Task<ToolOutcome> CheckResetStatusAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, session => EvaluateResetAsync(session, ct), ct);

    public Task<ToolOutcome> EscalateAsync(string sessionId, string? reason, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            // The reason is one of a fixed set; anything else the model sends is not stored.
            var safeReason = reason is not null && EscalationReasons.Contains(reason) ? reason : "caller_needs_help";
            await CancelAtIssuerAsync(session, ct);
            return await CloseAsync(session, RecoveryState.Escalated, TicketOutcome.Escalated, safeReason, ct);
        }, ct);

    public Task<ToolOutcome> CancelAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            var cancelled = await CancelAtIssuerAsync(session, ct);
            if (!cancelled && session.State == RecoveryState.LinkSent)
            {
                // A live link may still be used. Saying "cancelled" would be a guess.
                return ToolOutcome.CancelUnconfirmed;
            }

            return await CloseAsync(session, RecoveryState.Cancelled, TicketOutcome.Cancelled, "caller_cancelled", ct);
        }, ct);

    /// <summary>The call is over, whoever ended it. Safe to receive more than once.</summary>
    public Task CallEndedAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            await EndCallCoreAsync(session, ct);
            return ToolOutcome.ResetPending;
        }, ct);

    /// <summary>
    /// Brings one unfinished session to the truth: finishes a missing ticket, closes a call a
    /// dead process left behind, and follows a link's fate after the caller has gone.
    /// </summary>
    public Task ReconcileAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                if (!session.TicketSettled)
                {
                    await TryRecordTicketAsync(session, ct);
                }

                return ToolOutcome.ResetPending;
            }

            if (session.CallActive)
            {
                if (time.GetUtcNow() - session.LastSeenAt < _options.OrphanAfter)
                {
                    return ToolOutcome.ResetPending;
                }

                log.LogWarning("Session {SessionId}: call has no live process; closing it", session.Id);
                if (session.CallConnectionId is { } connectionId)
                {
                    await CallAsync(async c =>
                    {
                        await calls.HangUpAsync(connectionId, c);
                        return true;
                    }, ct);
                }

                await EndCallCoreAsync(session, ct);
            }

            if (!session.State.IsTerminal())
            {
                if (session.State == RecoveryState.LinkSent)
                {
                    await EvaluateResetAsync(session, ct);
                }
                else
                {
                    await EndCallCoreAsync(session, ct);
                }
            }

            return ToolOutcome.ResetPending;
        }, ct);

    private async Task<ToolOutcome> IssueChallengeAsync(RecoverySession session, string identifier, CancellationToken ct)
    {
        if (session.ChallengesIssued >= _options.MaxChallengesPerCall)
        {
            await CancelAtIssuerAsync(session, ct);
            return await CloseAsync(session, RecoveryState.Escalated, TicketOutcome.Escalated, "challenge_limit", ct);
        }

        var started = time.GetTimestamp();
        var ordinal = session.ChallengesIssued + 1;
        var key = $"{session.Id}:start:{ordinal}:{Fingerprint(session.Id, identifier)}";
        var attempt = await CallAsync(c => issuer.StartRecoveryAsync(identifier, key, c), ct);

        // Known, unknown and throttled accounts take the same time and get the same answer.
        await PadAsync(started, _options.MinStartResponse, ct);
        if (!attempt.Succeeded)
        {
            return ToolOutcome.ServiceUnavailable;
        }

        var result = attempt.Value!;
        session.Decoy = result.Kind != StartRecoveryKind.CodeSent || result.RecoveryId is null;
        session.IssuerRecoveryId = session.Decoy ? null : result.RecoveryId;
        session.DecoySubmissionKeys.Clear();
        session.AccountIdentifier = identifier;
        session.ChallengesIssued = ordinal;
        session.CodeSentAt = time.GetUtcNow();
        session.State = RecoveryState.CodeSent;
        await store.SaveAsync(session, ct);
        log.LogInformation("Session {SessionId}: challenge {Ordinal} issued", session.Id, ordinal);
        return ToolOutcome.CodeSent(_options.CodeLength);
    }

    private VerifyResult SubmitToDecoy(RecoverySession session, string key)
    {
        // Mirrors the issuer's observable rules so a decoy cannot be told from a real recovery.
        if (session.CodeSentAt is { } sentAt && time.GetUtcNow() - sentAt > _options.CodeLifetime)
        {
            return new VerifyResult(VerifyKind.Expired);
        }

        if (!session.DecoySubmissionKeys.Contains(key))
        {
            session.DecoySubmissionKeys.Add(key);
        }

        var remaining = _options.DecoyMaxWrong - session.DecoySubmissionKeys.Count;
        return remaining <= 0
            ? new VerifyResult(VerifyKind.Exhausted)
            : new VerifyResult(VerifyKind.Wrong, remaining);
    }

    private async Task<ToolOutcome> EvaluateResetAsync(RecoverySession session, CancellationToken ct)
    {
        if (session.State.IsTerminal())
        {
            return ToolOutcome.Closed(session);
        }

        if (session.State != RecoveryState.LinkSent)
        {
            return ToolOutcome.NotAvailable(session.State);
        }

        var now = time.GetUtcNow();
        var deadline = session.LinkSentAt!.Value + _options.LinkLifetime + _options.LinkGrace;
        var giveUpAt = deadline + _options.UnconfirmedAfter;

        var attempt = await CallAsync(c => reset.GetStatusAsync(session.IssuerRecoveryId!, c), ct);
        if (!attempt.Succeeded || attempt.Value!.Kind == ResetStatusKind.NotFound)
        {
            // No answer is not an answer. Keep asking until it is clear nobody will say.
            return now < giveUpAt
                ? ToolOutcome.StatusUnknown
                : await CloseAsync(session, RecoveryState.Unconfirmed, TicketOutcome.Unconfirmed, "reset_status_unavailable", ct);
        }

        var status = attempt.Value!;
        switch (status.Kind)
        {
            case ResetStatusKind.Completed when status.ReceiptId is not null && status.Unlock != UnlockState.Pending:
                session.ReceiptId = status.ReceiptId;
                session.Unlocked = status.Unlock == UnlockState.Completed;
                return await CloseAsync(
                    session,
                    RecoveryState.ResetConfirmed,
                    TicketOutcome.Resolved,
                    session.CallActive ? "reset_confirmed" : "reset_confirmed_after_disconnect",
                    ct);

            case ResetStatusKind.Completed:
                // Completed without a receipt, or with the unlock still owed, is not yet success.
                return now < giveUpAt
                    ? ToolOutcome.UnlockPending
                    : await CloseAsync(session, RecoveryState.Unconfirmed, TicketOutcome.Unconfirmed, "receipt_or_unlock_missing", ct);

            case ResetStatusKind.Expired:
                return await CloseExpiredAsync(session, ct);

            default:
                if (now >= deadline)
                {
                    await CancelAtIssuerAsync(session, ct);
                    return await CloseExpiredAsync(session, ct);
                }

                if (status.LastViolation is { } violation && violation.OccurrenceId != session.LastViolationSeen)
                {
                    session.LastViolationSeen = violation.OccurrenceId;
                    await store.SaveAsync(session, ct);
                    return ToolOutcome.PolicyRejected(violation.Description);
                }

                return ToolOutcome.ResetPending;
        }
    }

    private Task<ToolOutcome> CloseExpiredAsync(RecoverySession session, CancellationToken ct) =>
        CloseAsync(
            session,
            RecoveryState.LinkExpired,
            session.CallActive ? TicketOutcome.Expired : TicketOutcome.Abandoned,
            session.CallActive ? "link_expired" : "link_expired_after_disconnect",
            ct);

    private async Task EndCallCoreAsync(RecoverySession session, CancellationToken ct)
    {
        session.CallActive = false;
        if (session.State.IsTerminal() || session.State == RecoveryState.LinkSent)
        {
            // After a link is out, the caller may still finish in the browser: the reconciler follows it.
            await store.SaveAsync(session, ct);
            return;
        }

        if (session.ChallengesIssued == 0)
        {
            // Nothing was started for any account, so there is nothing to record.
            session.State = RecoveryState.Abandoned;
            session.CloseReason = "no_recovery_started";
            session.TicketSettled = true;
            await store.SaveAsync(session, ct);
            return;
        }

        await CancelAtIssuerAsync(session, ct);
        await CloseAsync(session, RecoveryState.Abandoned, TicketOutcome.Abandoned, "call_ended_before_reset", ct);
    }

    private async Task<ToolOutcome> CloseAsync(
        RecoverySession session, RecoveryState terminal, TicketOutcome outcome, string reason, CancellationToken ct)
    {
        session.State = terminal;
        session.Outcome = outcome;
        session.CloseReason = reason;
        session.TicketSettled = false;
        await store.SaveAsync(session, ct);
        log.LogInformation("Session {SessionId}: closed as {State} ({Reason})", session.Id, terminal, reason);

        await TryRecordTicketAsync(session, ct);
        return ToolOutcome.Closed(session);
    }

    private async Task TryRecordTicketAsync(RecoverySession session, CancellationToken ct)
    {
        var request = new TicketRequest(session.Id, session.IssuerRecoveryId, session.Outcome!.Value, session.CloseReason!, session.ReceiptId);

        // The session id is the key: however often this runs, the session has one ticket.
        var attempt = await CallAsync(c => tickets.RecordAsync(request, session.Id, c), ct);
        if (!attempt.Succeeded)
        {
            log.LogWarning("Session {SessionId}: ticket not recorded yet; the reconciler will retry", session.Id);
            return;
        }

        session.TicketReference = attempt.Value;
        session.TicketSettled = true;
        await store.SaveAsync(session, ct);
    }

    /// <summary>Best effort. Returns true when there was nothing to cancel or the issuer confirmed it.</summary>
    private async Task<bool> CancelAtIssuerAsync(RecoverySession session, CancellationToken ct)
    {
        if (session.IssuerRecoveryId is not { } recoveryId)
        {
            return true;
        }

        var attempt = await CallAsync(async c =>
        {
            await issuer.CancelAsync(recoveryId, c);
            return true;
        }, ct);
        return attempt.Succeeded;
    }

    private async Task<ToolOutcome> WithSessionAsync(string sessionId, Func<RecoverySession, Task<ToolOutcome>> action, CancellationToken ct)
    {
        // One operation at a time per session in this process; the store's version check covers
        // another process. Every external call is idempotent by key, so a retry after a conflict
        // repeats no effect.
        var gate = _locks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var session = await store.GetAsync(sessionId, ct)
                    ?? throw new InvalidOperationException("Unknown recovery session.");
                try
                {
                    return await action(session);
                }
                catch (SessionConflictException) when (attempt < 2)
                {
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ServiceAttempt<T>> CallAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= _options.ServiceRetries; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.ServiceTimeout);
            try
            {
                return new ServiceAttempt<T>(true, await operation(timeout.Token));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The exception type is enough to diagnose; messages may echo request content.
                log.LogWarning("Mock service call failed ({Error}), attempt {Attempt}", ex.GetType().Name, attempt + 1);
            }
        }

        return new ServiceAttempt<T>(false, default);
    }

    private async Task PadAsync(long startedTimestamp, TimeSpan floor, CancellationToken ct)
    {
        var remaining = floor - time.GetElapsedTime(startedTimestamp);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, time, ct);
        }
    }

    private static string Fingerprint(string sessionId, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sessionId}|{value}")))[..16];

    private readonly record struct ServiceAttempt<T>(bool Succeeded, T? Value);
}
