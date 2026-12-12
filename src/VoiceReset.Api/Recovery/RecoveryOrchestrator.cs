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
            if (identifier is null)
            {
                return ToolOutcome.NeedIdentifier;
            }

            // The same start arriving again is one request delivered twice: it gets the same
            // answer and does not spend one of the call's codes. A new code is resend_code's job.
            if (session is { State: RecoveryState.CodeSent, CodeSentAt: { } sentAt }
                && string.Equals(session.AccountIdentifier, identifier, StringComparison.Ordinal)
                && time.GetUtcNow() - sentAt < _options.DuplicateStartWindow)
            {
                return ToolOutcome.CodeSent(_options.CodeLength);
            }

            return await IssueChallengeAsync(session, identifier, ct);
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
                result = await SubmitToDecoyAsync(session, key, ct);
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

            if (session.LinkRequestedAt is null)
            {
                // Recorded before asking: if the answer is lost, a link may still have gone out.
                session.LinkRequestedAt = time.GetUtcNow();
                await store.SaveAsync(session, ct);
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
            var fate = await StopLinkAsync(session, ct);
            if (fate == LinkFate.Completed)
            {
                // The caller already reset the password. That, not the escalation, is what happened.
                return await EvaluateResetAsync(session, ct);
            }

            // A person follows up either way; the ticket says when the reset's state is not known.
            return await CloseAsync(
                session,
                RecoveryState.Escalated,
                TicketOutcome.Escalated,
                fate == LinkFate.Unknown ? safeReason + "_reset_unconfirmed" : safeReason,
                ct);
        }, ct);

    public Task<ToolOutcome> CancelAsync(string sessionId, CancellationToken ct) =>
        WithSessionAsync(sessionId, async session =>
        {
            if (session.State.IsTerminal())
            {
                return ToolOutcome.Closed(session);
            }

            switch (await StopLinkAsync(session, ct))
            {
                case LinkFate.Completed:
                    // The reset already happened. Recording a cancellation would be false.
                    return await EvaluateResetAsync(session, ct);

                case LinkFate.Unknown:
                    // A link may still be used, or may already have been. The session stays open
                    // and the reconciler records what the reset backend says.
                    await store.SaveAsync(session, ct);
                    return ToolOutcome.CancelUnconfirmed;

                default:
                    return await CloseAsync(session, RecoveryState.Cancelled, TicketOutcome.Cancelled, "caller_cancelled", ct);
            }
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
        if (!session.StartAttempted)
        {
            // Recorded before asking: a start whose answer is lost may still have sent a code.
            session.StartAttempted = true;
            await store.SaveAsync(session, ct);
        }

        var attempt = await CallAsync(c => issuer.StartRecoveryAsync(identifier, key, c), ct);
        if (attempt.Succeeded)
        {
            // The recovery this one replaces must not stay usable, whichever account it was for.
            if (session.IssuerRecoveryId is { } previous && previous != attempt.Value!.RecoveryId)
            {
                await CallAsync(async c =>
                {
                    await issuer.CancelAsync(previous, c);
                    return true;
                }, ct);
            }

            // An identifier the issuer does not know follows the issuer's own rule that a new
            // challenge supersedes the last one, across calls.
            await store.ClaimChallengeAsync(identifier, session.Id, ordinal, ct);
        }

        // Known, unknown and throttled accounts take the same time and get the same answer.
        await PadAsync(started, _options.MinStartResponse, ct);
        if (!attempt.Succeeded)
        {
            return ToolOutcome.ServiceUnavailable;
        }

        var result = attempt.Value!;
        // A "code sent" answer without a handle cannot be followed, so it is treated as no recovery.
        session.Decoy = result.Kind != StartRecoveryKind.CodeSent || string.IsNullOrWhiteSpace(result.RecoveryId);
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

    private async Task<VerifyResult> SubmitToDecoyAsync(RecoverySession session, string key, CancellationToken ct)
    {
        // Mirrors the issuer's observable rules so a decoy cannot be told from a real recovery:
        // a later challenge for the same identifier, from any call, ends this one.
        if (!await store.HoldsChallengeAsync(session.AccountIdentifier!, session.Id, session.ChallengesIssued, ct))
        {
            return new VerifyResult(VerifyKind.Exhausted);
        }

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

        // This service's deadline is not the issuer's. Past it, the link is stopped at the issuer
        // and the status read once more, so a reset that landed just before the stop is seen.
        // Null until the stop has been tried; then whether the issuer confirmed it.
        bool? stopped = null;
        while (true)
        {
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
                case ResetStatusKind.Completed when !string.IsNullOrWhiteSpace(status.ReceiptId) && status.Unlock != UnlockState.Pending:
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
                        if (stopped is null)
                        {
                            stopped = await CancelAtIssuerAsync(session, ct);
                            continue;
                        }

                        if (stopped == true)
                        {
                            return await CloseExpiredAsync(session, ct);
                        }

                        // Not confirmed stopped, so the caller may still use the link: "the password
                        // was not changed" would be a guess.
                        return now < giveUpAt
                            ? ToolOutcome.StatusUnknown
                            : await CloseAsync(session, RecoveryState.Unconfirmed, TicketOutcome.Unconfirmed, "link_not_confirmed_stopped", ct);
                    }

                    if (status.LastViolation is { } violation && violation.OccurrenceId != session.LastViolationSeen)
                    {
                        session.LastViolationSeen = violation.OccurrenceId;
                        await store.SaveAsync(session, ct);
                        return ToolOutcome.PolicyRejected(violation.Code);
                    }

                    return ToolOutcome.ResetPending;
            }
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
        FollowLink(session);
        if (session.State.IsTerminal() || session.State == RecoveryState.LinkSent)
        {
            // After a link is out, the caller may still finish in the browser: the reconciler follows it.
            await store.SaveAsync(session, ct);
            return;
        }

        if (session.ChallengesIssued == 0 && !session.StartAttempted)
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
        if (!attempt.Succeeded || string.IsNullOrWhiteSpace(attempt.Value))
        {
            // A blank reference is no evidence that a ticket exists.
            log.LogWarning("Session {SessionId}: ticket not recorded yet; the reconciler will retry", session.Id);
            return;
        }

        session.TicketReference = attempt.Value;
        session.TicketSettled = true;
        await store.SaveAsync(session, ct);
    }

    private enum LinkFate { Unused, Completed, Unknown }

    /// <summary>
    /// Before a session is closed as anything but a reset: stops the recovery at the issuer, then
    /// asks the reset backend what became of a link that may be out. Cancel first, status second,
    /// so a reset that lands in between is seen. <see cref="LinkFate.Unused"/> means the link is
    /// dead and was never used; only then is "the password was not changed" true.
    /// </summary>
    private async Task<LinkFate> StopLinkAsync(RecoverySession session, CancellationToken ct)
    {
        var cancelled = await CancelAtIssuerAsync(session, ct);
        if (session.State != RecoveryState.LinkSent
            && !(session.State == RecoveryState.Verified && session.LinkRequestedAt is not null))
        {
            return LinkFate.Unused;
        }

        FollowLink(session);
        var attempt = await CallAsync(c => reset.GetStatusAsync(session.IssuerRecoveryId!, c), ct);
        if (attempt.Succeeded && attempt.Value!.Kind == ResetStatusKind.Completed)
        {
            return LinkFate.Completed;
        }

        return cancelled && attempt.Succeeded ? LinkFate.Unused : LinkFate.Unknown;
    }

    /// <summary>A link that was asked for is treated as sent, even when the issuer's answer never arrived.</summary>
    private static void FollowLink(RecoverySession session)
    {
        if (session.State == RecoveryState.Verified && session.LinkRequestedAt is { } requestedAt)
        {
            session.State = RecoveryState.LinkSent;
            session.LinkSentAt = requestedAt;
        }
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

    private const int ConflictRetries = 6;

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
                catch (SessionConflictException) when (attempt < ConflictRetries)
                {
                    // Another process saved first. Let it finish, then read the session again.
                    await Task.Delay(Random.Shared.Next(5, 30), ct);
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
                // WaitAsync, because a backend that ignores the token must not hold the session.
                return new ServiceAttempt<T>(true, await operation(timeout.Token).WaitAsync(timeout.Token));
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
