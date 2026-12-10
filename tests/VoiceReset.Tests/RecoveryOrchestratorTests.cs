using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;

namespace VoiceReset.Tests;

public sealed class RecoveryOrchestratorTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    // ---- the journey -----------------------------------------------------------------------

    [Fact]
    public async Task Normal_journey_confirms_only_from_the_receipt_and_records_one_resolved_ticket()
    {
        var id = await _h.NewCallAsync();

        Assert.Equal("code_sent", (await _h.Orchestrator.StartRecoveryAsync(id, "a b one two three four", default)).Status);
        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
        Assert.Equal("link_sent", (await _h.Orchestrator.RequestResetLinkAsync(id, default)).Status);

        // Nothing has been typed in the browser yet: the agent must not be told it worked.
        Assert.Equal("reset_pending", (await _h.Orchestrator.CheckResetStatusAsync(id, default)).Status);
        Assert.Empty(_h.Tickets.Tickets);

        Assert.Equal(ResetSubmitKind.Completed, (await _h.SubmitFormAsync(Harness.Account)).Kind);

        var done = await _h.Orchestrator.CheckResetStatusAsync(id, default);
        Assert.Equal("reset_confirmed", done.Status);
        Assert.True(done.EndCall);

        var ticket = Assert.Single(_h.Tickets.Tickets);
        Assert.Equal(TicketOutcome.Resolved, ticket.Ticket.Outcome);
        Assert.StartsWith("rcpt-", ticket.Ticket.ReceiptId);
        Assert.Contains(ticket.Reference, done.Guidance);
    }

    [Fact]
    public async Task A_locked_account_is_reported_unlocked_only_when_the_receipt_says_so()
    {
        var id = await _h.CallAwaitingResetAsync(Harness.LockedAccount);
        await _h.SubmitFormAsync(Harness.LockedAccount);

        var done = await _h.Orchestrator.CheckResetStatusAsync(id, default);

        Assert.Equal("reset_confirmed", done.Status);
        Assert.Contains("unlocked", done.Guidance);
        Assert.True((await _h.SessionAsync(id)).Unlocked);
    }

    // ---- the backend, not the model, enforces the order -------------------------------------

    [Fact]
    public async Task Tool_calls_out_of_order_change_nothing()
    {
        var id = await _h.NewCallAsync();

        Assert.Equal("not_available", (await _h.Orchestrator.RequestResetLinkAsync(id, default)).Status);
        Assert.Equal("not_available", (await _h.Orchestrator.SubmitCodeAsync(id, "123456", default)).Status);
        Assert.Equal("not_available", (await _h.Orchestrator.CheckResetStatusAsync(id, default)).Status);
        Assert.Equal("not_available", (await _h.Orchestrator.ResendCodeAsync(id, default)).Status);

        Assert.Equal(RecoveryState.CollectingIdentifier, (await _h.SessionAsync(id)).State);
        Assert.Equal(0, _h.Enterprise.IssuerSubmissions);
        Assert.Empty(_h.Enterprise.ReadInbox(Harness.Account));
    }

    [Fact]
    public async Task A_link_cannot_be_requested_before_the_issuer_has_verified_the_code()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);

        Assert.Equal("not_available", (await _h.Orchestrator.RequestResetLinkAsync(id, default)).Status);
        Assert.DoesNotContain(_h.Enterprise.ReadInbox(Harness.Account), m => m.Subject.Contains("link"));
    }

    [Fact]
    public async Task One_calls_verification_does_nothing_for_another_call()
    {
        await _h.VerifiedCallAsync(Harness.Account);
        var other = await _h.NewCallAsync();

        Assert.Equal("not_available", (await _h.Orchestrator.RequestResetLinkAsync(other, default)).Status);
        Assert.Equal(RecoveryState.CollectingIdentifier, (await _h.SessionAsync(other)).State);
    }

    [Fact]
    public async Task The_account_cannot_be_swapped_after_verification()
    {
        var id = await _h.VerifiedCallAsync(Harness.Account);

        Assert.Equal("not_available", (await _h.Orchestrator.StartRecoveryAsync(id, Harness.LockedAccount, default)).Status);
        Assert.Equal(Harness.Account, (await _h.SessionAsync(id)).AccountIdentifier);
    }

    [Fact]
    public async Task A_closed_session_answers_every_tool_with_its_final_outcome()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.EscalateAsync(id, "human_requested", default);

        foreach (var outcome in new[]
        {
            await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default),
            await _h.Orchestrator.SubmitCodeAsync(id, "123456", default),
            await _h.Orchestrator.RequestResetLinkAsync(id, default),
            await _h.Orchestrator.CheckResetStatusAsync(id, default),
            await _h.Orchestrator.CancelAsync(id, default),
        })
        {
            Assert.Equal("escalated", outcome.Status);
        }

        Assert.Single(_h.Tickets.Tickets);
        Assert.Empty(_h.Enterprise.ReadInbox(Harness.Account));
    }

    // ---- unknown accounts ------------------------------------------------------------------

    [Fact]
    public async Task An_unknown_account_is_indistinguishable_from_a_known_one()
    {
        var known = await _h.NewCallAsync();
        var unknown = await _h.NewCallAsync();

        var knownStart = await _h.Orchestrator.StartRecoveryAsync(known, Harness.Account, default);
        var unknownStart = await _h.Orchestrator.StartRecoveryAsync(unknown, "ZZ9999", default);
        Assert.Equal(knownStart, unknownStart);

        var knownWrong = await _h.Orchestrator.SubmitCodeAsync(known, _h.WrongCodeFor(Harness.Account, 1), default);
        var unknownWrong = await _h.Orchestrator.SubmitCodeAsync(unknown, "111111", default);
        Assert.Equal(knownWrong, unknownWrong);

        var knownOut = await _h.Orchestrator.SubmitCodeAsync(known, _h.WrongCodeFor(Harness.Account, 2), default);
        var unknownOut = await _h.Orchestrator.SubmitCodeAsync(unknown, "222222", default);
        Assert.Equal("verification_exhausted", knownOut.Status);
        Assert.Equal(knownOut.Status, unknownOut.Status);
        Assert.Equal(knownOut.EndCall, unknownOut.EndCall);
    }

    [Fact]
    public async Task An_unknown_accounts_code_expires_like_a_real_one()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, "ZZ9999", default);
        _h.Time.Advance(TimeSpan.FromSeconds(121));

        Assert.Equal("code_expired", (await _h.Orchestrator.SubmitCodeAsync(id, "111111", default)).Status);
    }

    // ---- code capture and attempts ---------------------------------------------------------

    [Theory]
    [InlineData("four two")]
    [InlineData("1 2 3 4 5")]
    [InlineData("um, hold on")]
    [InlineData("1234567")]
    public async Task An_incomplete_code_is_never_sent_to_the_issuer(string heard)
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);

        Assert.Equal("need_full_code", (await _h.Orchestrator.SubmitCodeAsync(id, heard, default)).Status);
        Assert.Equal(0, _h.Enterprise.IssuerSubmissions);
    }

    [Fact]
    public async Task The_same_wrong_code_heard_twice_is_one_attempt()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        var wrong = _h.WrongCodeFor(Harness.Account);

        Assert.Equal("wrong_code", (await _h.Orchestrator.SubmitCodeAsync(id, wrong, default)).Status);
        Assert.Equal("wrong_code", (await _h.Orchestrator.SubmitCodeAsync(id, wrong, default)).Status);
        Assert.Equal(1, _h.Enterprise.IssuerSubmissions);

        // The second attempt is still there to be used.
        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
    }

    [Fact]
    public async Task Two_completed_wrong_codes_exhaust_the_recovery_and_escalate_honestly()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);

        var first = await _h.Orchestrator.SubmitCodeAsync(id, _h.WrongCodeFor(Harness.Account, 1), default);
        var second = await _h.Orchestrator.SubmitCodeAsync(id, _h.WrongCodeFor(Harness.Account, 2), default);

        Assert.Equal("wrong_code", first.Status);
        Assert.Contains("One more try", first.Guidance);
        Assert.Equal("verification_exhausted", second.Status);
        Assert.Contains("nobody is on the line", second.Guidance);

        var ticket = Assert.Single(_h.Tickets.Tickets);
        Assert.Equal(TicketOutcome.Escalated, ticket.Ticket.Outcome);
        Assert.Equal("verification_exhausted", ticket.Ticket.Reason);

        // The right code is too late.
        Assert.Equal("verification_exhausted", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
    }

    [Fact]
    public async Task A_duplicated_submission_event_is_not_a_second_attempt()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        var code = _h.CodeFor(Harness.Account);

        var outcomes = await Task.WhenAll(
            _h.Orchestrator.SubmitCodeAsync(id, code, default),
            _h.Orchestrator.SubmitCodeAsync(id, code, default));

        // The second arrives after verification, so it is refused as out of order rather than resubmitted.
        Assert.Contains(outcomes, o => o.Status == "verified");
        Assert.Equal(1, _h.Enterprise.IssuerSubmissions);
        Assert.Equal(RecoveryState.Verified, (await _h.SessionAsync(id)).State);
    }

    [Fact]
    public async Task A_lost_response_from_the_issuer_is_retried_as_the_same_submission()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        var failures = 1;
        _h.Enterprise.Fault = operation => operation == "verify" && failures-- > 0
            ? () => throw new TimeoutException()
            : null;

        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
        Assert.Equal(1, _h.Enterprise.IssuerSubmissions);
    }

    [Fact]
    public async Task An_unreachable_issuer_changes_nothing_and_says_so()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        _h.Enterprise.Fault = operation => operation == "verify" ? throw new HttpRequestException() : null;

        Assert.Equal("service_unavailable", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
        Assert.Equal(RecoveryState.CodeSent, (await _h.SessionAsync(id)).State);

        _h.Enterprise.Fault = null;
        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
    }

    [Fact]
    public async Task An_expired_code_can_be_replaced_by_a_new_one()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        var old = _h.CodeFor(Harness.Account);
        _h.Time.Advance(TimeSpan.FromSeconds(121));

        Assert.Equal("code_expired", (await _h.Orchestrator.SubmitCodeAsync(id, old, default)).Status);
        Assert.Equal("code_sent", (await _h.Orchestrator.ResendCodeAsync(id, default)).Status);
        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(id, _h.CodeFor(Harness.Account), default)).Status);
    }

    [Fact]
    public async Task A_call_cannot_ask_for_codes_without_limit()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        await _h.Orchestrator.ResendCodeAsync(id, default);
        await _h.Orchestrator.ResendCodeAsync(id, default);

        Assert.Equal("escalated", (await _h.Orchestrator.ResendCodeAsync(id, default)).Status);
        Assert.Equal("challenge_limit", Assert.Single(_h.Tickets.Tickets).Ticket.Reason);
    }

    // ---- the browser step ------------------------------------------------------------------

    [Fact]
    public async Task A_policy_rejection_is_relayed_once_with_only_the_safe_description()
    {
        var id = await _h.CallAwaitingResetAsync();
        const string tooShort = "short1";
        Assert.Equal(ResetSubmitKind.PolicyViolation, (await _h.SubmitFormAsync(Harness.Account, tooShort)).Kind);

        var rejected = await _h.Orchestrator.CheckResetStatusAsync(id, default);
        Assert.Equal("policy_rejected", rejected.Status);
        Assert.Contains("at least 12 characters", rejected.Guidance);
        Assert.DoesNotContain(tooShort, rejected.Guidance);

        // Said once, not on every poll; and the link still works.
        Assert.Equal("reset_pending", (await _h.Orchestrator.CheckResetStatusAsync(id, default)).Status);
        await _h.SubmitFormAsync(Harness.Account);
        Assert.Equal("reset_confirmed", (await _h.Orchestrator.CheckResetStatusAsync(id, default)).Status);
    }

    [Fact]
    public async Task A_repeated_link_request_does_not_send_a_second_link()
    {
        var id = await _h.CallAwaitingResetAsync();

        Assert.Equal("link_sent", (await _h.Orchestrator.RequestResetLinkAsync(id, default)).Status);
        Assert.Single(_h.Enterprise.ReadInbox(Harness.Account), m => m.Subject.Contains("link"));
    }

    [Fact]
    public async Task An_expired_link_is_reported_as_no_change_and_ticketed_as_expired()
    {
        var id = await _h.CallAwaitingResetAsync();
        _h.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(31));

        var outcome = await _h.Orchestrator.CheckResetStatusAsync(id, default);

        Assert.Equal("link_expired", outcome.Status);
        Assert.Contains("not changed", outcome.Guidance);
        Assert.Equal(TicketOutcome.Expired, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
        Assert.Equal(ResetSubmitKind.InvalidOrExpiredLink, (await _h.SubmitFormAsync(Harness.Account)).Kind);
    }

    // ---- ambiguous completion --------------------------------------------------------------

    [Fact]
    public async Task An_unanswered_status_check_is_unknown_not_success_or_failure()
    {
        var id = await _h.CallAwaitingResetAsync();
        await _h.SubmitFormAsync(Harness.Account);
        _h.Enterprise.Fault = operation => operation == "status" ? throw new TimeoutException() : null;

        var unknown = await _h.Orchestrator.CheckResetStatusAsync(id, default);
        Assert.Equal("status_unknown", unknown.Status);
        Assert.False(unknown.EndCall);
        Assert.Equal(RecoveryState.LinkSent, (await _h.SessionAsync(id)).State);
        Assert.Empty(_h.Tickets.Tickets);

        // Once the reset system answers, the truth is read from it.
        _h.Enterprise.Fault = null;
        Assert.Equal("reset_confirmed", (await _h.Orchestrator.CheckResetStatusAsync(id, default)).Status);
    }

    [Fact]
    public async Task A_status_that_never_answers_ends_as_unconfirmed_never_resolved()
    {
        var id = await _h.CallAwaitingResetAsync();
        await _h.SubmitFormAsync(Harness.Account);
        _h.Enterprise.Fault = operation => operation == "status" ? throw new TimeoutException() : null;
        _h.Time.Advance(TimeSpan.FromMinutes(16));

        var outcome = await _h.Orchestrator.CheckResetStatusAsync(id, default);

        Assert.Equal("unconfirmed", outcome.Status);
        Assert.Contains("do not know", outcome.Guidance);
        Assert.Equal(TicketOutcome.Unconfirmed, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    // ---- escalation and cancellation -------------------------------------------------------

    [Fact]
    public async Task Asking_for_a_human_opens_a_ticket_and_never_claims_a_person()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);

        var outcome = await _h.Orchestrator.EscalateAsync(id, "human_requested", default);

        Assert.Equal("escalated", outcome.Status);
        Assert.Contains("Nobody is on the line", outcome.Guidance);
        var ticket = Assert.Single(_h.Tickets.Tickets);
        Assert.Equal((TicketOutcome.Escalated, "human_requested"), (ticket.Ticket.Outcome, ticket.Ticket.Reason));

        // The issuer's recovery was cancelled too: its code no longer verifies anything.
        Assert.Equal(VerifyKind.Exhausted, (await _h.Enterprise.SubmitCodeAsync(ticket.Ticket.RecoveryId!, _h.CodeFor(Harness.Account), "k", default)).Kind);
    }

    [Fact]
    public async Task A_reason_made_up_by_the_model_is_not_stored()
    {
        var id = await _h.NewCallAsync();

        await _h.Orchestrator.EscalateAsync(id, "caller says their password is hunter2", default);

        Assert.Equal("caller_needs_help", Assert.Single(_h.Tickets.Tickets).Ticket.Reason);
    }

    [Fact]
    public async Task Cancelling_stops_the_recovery_and_kills_the_link()
    {
        var id = await _h.CallAwaitingResetAsync();

        var outcome = await _h.Orchestrator.CancelAsync(id, default);

        Assert.Equal("cancelled", outcome.Status);
        Assert.Equal(TicketOutcome.Cancelled, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
        Assert.Equal(ResetSubmitKind.InvalidOrExpiredLink, (await _h.SubmitFormAsync(Harness.Account)).Kind);
    }

    [Fact]
    public async Task A_cancellation_the_issuer_did_not_confirm_is_not_called_cancelled()
    {
        var id = await _h.CallAwaitingResetAsync();
        _h.Enterprise.Fault = operation => operation == "cancel" ? throw new TimeoutException() : null;

        var outcome = await _h.Orchestrator.CancelAsync(id, default);

        Assert.Equal("cancel_unconfirmed", outcome.Status);
        Assert.Equal(RecoveryState.LinkSent, (await _h.SessionAsync(id)).State);
        Assert.Empty(_h.Tickets.Tickets);
    }

    // ---- dropped calls ---------------------------------------------------------------------

    [Fact]
    public async Task Hanging_up_before_identifying_records_nothing()
    {
        var id = await _h.NewCallAsync();

        await _h.Orchestrator.CallEndedAsync(id, default);

        var session = await _h.SessionAsync(id);
        Assert.Equal(RecoveryState.Abandoned, session.State);
        Assert.False(session.IsOpen);
        Assert.Empty(_h.Tickets.Tickets);
    }

    [Fact]
    public async Task Hanging_up_mid_verification_is_ticketed_as_abandoned_and_cancels_the_recovery()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);
        var code = _h.CodeFor(Harness.Account);

        await _h.Orchestrator.CallEndedAsync(id, default);
        await _h.Orchestrator.CallEndedAsync(id, default); // the disconnect event, delivered twice

        var ticket = Assert.Single(_h.Tickets.Tickets);
        Assert.Equal(TicketOutcome.Abandoned, ticket.Ticket.Outcome);
        Assert.Equal(VerifyKind.Exhausted, (await _h.Enterprise.SubmitCodeAsync(ticket.Ticket.RecoveryId!, code, "k", default)).Kind);
    }

    [Fact]
    public async Task A_reset_finished_after_the_caller_hung_up_is_reconciled_to_resolved()
    {
        var id = await _h.CallAwaitingResetAsync();
        await _h.Orchestrator.CallEndedAsync(id, default);
        Assert.Empty(_h.Tickets.Tickets); // the link is still live: no outcome yet

        await _h.SubmitFormAsync(Harness.Account);
        await _h.NewReconciler().RunOnceAsync(default);

        var ticket = Assert.Single(_h.Tickets.Tickets);
        Assert.Equal(TicketOutcome.Resolved, ticket.Ticket.Outcome);
        Assert.Equal("reset_confirmed_after_disconnect", ticket.Ticket.Reason);
    }

    [Fact]
    public async Task A_link_left_unused_after_the_caller_hung_up_is_reconciled_to_abandoned()
    {
        var id = await _h.CallAwaitingResetAsync();
        await _h.Orchestrator.CallEndedAsync(id, default);

        await _h.NewReconciler().RunOnceAsync(default);
        Assert.Empty(_h.Tickets.Tickets);

        _h.Time.Advance(TimeSpan.FromMinutes(11));
        await _h.NewReconciler().RunOnceAsync(default);

        Assert.Equal(RecoveryState.LinkExpired, (await _h.SessionAsync(id)).State);
        Assert.Equal(TicketOutcome.Abandoned, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    // ---- restarts --------------------------------------------------------------------------

    [Fact]
    public async Task After_a_restart_an_orphaned_call_is_hung_up_and_its_reset_reconciled_from_the_receipt()
    {
        var id = await _h.CallAwaitingResetAsync();
        var connection = (await _h.SessionAsync(id)).CallConnectionId!;

        // The process dies with the call up. The caller finishes in the browser meanwhile.
        _h.Restart();
        await _h.SubmitFormAsync(Harness.Account);

        // A call another live process could still be serving is left alone...
        await _h.NewReconciler().RunOnceAsync(default);
        Assert.Empty(_h.Calls.HungUp);

        // ...until nothing has touched it for long enough.
        _h.Time.Advance(TimeSpan.FromSeconds(61));
        await _h.NewReconciler().RunOnceAsync(default);

        Assert.Equal([connection], _h.Calls.HungUp);
        var session = await _h.SessionAsync(id);
        Assert.Equal(RecoveryState.ResetConfirmed, session.State);
        Assert.False(session.IsOpen);
        Assert.Equal(TicketOutcome.Resolved, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    [Fact]
    public async Task After_a_restart_a_call_orphaned_mid_verification_is_closed_as_abandoned()
    {
        var id = await _h.NewCallAsync();
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);

        _h.Restart();
        _h.Time.Advance(TimeSpan.FromSeconds(61));
        await _h.NewReconciler().RunOnceAsync(default);

        Assert.Equal(RecoveryState.Abandoned, (await _h.SessionAsync(id)).State);
        Assert.Equal(TicketOutcome.Abandoned, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    [Fact]
    public async Task A_restarted_process_continues_a_session_where_the_store_left_it()
    {
        var id = await _h.VerifiedCallAsync();

        _h.Restart();

        Assert.Equal("link_sent", (await _h.Orchestrator.RequestResetLinkAsync(id, default)).Status);
    }

    // ---- tickets ---------------------------------------------------------------------------

    [Fact]
    public async Task A_failed_ticket_write_is_not_quoted_to_the_caller_and_is_finished_later_exactly_once()
    {
        var id = await _h.CallAwaitingResetAsync();
        await _h.SubmitFormAsync(Harness.Account);
        _h.Tickets.Fault = () => throw new TimeoutException();

        var outcome = await _h.Orchestrator.CheckResetStatusAsync(id, default);

        // The reset is still truthfully confirmed; only the ticket is outstanding.
        Assert.Equal("reset_confirmed", outcome.Status);
        Assert.Contains("Do not quote a ticket number", outcome.Guidance);
        Assert.True((await _h.SessionAsync(id)).IsOpen);

        _h.Tickets.Fault = null;
        await _h.NewReconciler().RunOnceAsync(default);
        await _h.NewReconciler().RunOnceAsync(default);

        Assert.Single(_h.Tickets.Tickets);
        Assert.False((await _h.SessionAsync(id)).IsOpen);
    }

    [Fact]
    public async Task A_ticket_whose_response_was_lost_is_not_created_twice()
    {
        var id = await _h.NewCallAsync();
        var failures = 1;
        _h.Tickets.Fault = () => failures-- > 0 ? () => throw new TimeoutException() : null;

        var outcome = await _h.Orchestrator.EscalateAsync(id, "human_requested", default);

        var ticket = Assert.Single(_h.Tickets.Tickets);
        Assert.Contains(ticket.Reference, outcome.Guidance);
    }

    // ---- duplicate events and concurrency --------------------------------------------------

    [Fact]
    public async Task A_redelivered_incoming_call_event_maps_to_the_same_session()
    {
        var first = await _h.Orchestrator.BeginCallAsync("correlation-1", default);
        var again = await _h.Orchestrator.BeginCallAsync("correlation-1", default);

        Assert.Equal(first.Id, again.Id);
        Assert.True(await _h.Store.TryMarkEventProcessedAsync("event-1", default));
        Assert.False(await _h.Store.TryMarkEventProcessedAsync("event-1", default));
    }

    [Fact]
    public async Task Concurrent_calls_for_different_accounts_do_not_touch_each_other()
    {
        var a = await _h.NewCallAsync();
        var b = await _h.NewCallAsync();

        await Task.WhenAll(
            _h.Orchestrator.StartRecoveryAsync(a, Harness.Account, default),
            _h.Orchestrator.StartRecoveryAsync(b, Harness.LockedAccount, default));

        // Each call's code works only for its own session.
        Assert.Equal("wrong_code", (await _h.Orchestrator.SubmitCodeAsync(a, _h.CodeFor(Harness.LockedAccount), default)).Status);
        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(b, _h.CodeFor(Harness.LockedAccount), default)).Status);
        Assert.Equal("verified", (await _h.Orchestrator.SubmitCodeAsync(a, _h.CodeFor(Harness.Account), default)).Status);

        await Task.WhenAll(_h.Orchestrator.RequestResetLinkAsync(a, default), _h.Orchestrator.RequestResetLinkAsync(b, default));
        await _h.SubmitFormAsync(Harness.Account);

        Assert.Equal("reset_confirmed", (await _h.Orchestrator.CheckResetStatusAsync(a, default)).Status);
        Assert.Equal("reset_pending", (await _h.Orchestrator.CheckResetStatusAsync(b, default)).Status);
    }

    [Fact]
    public async Task A_stale_writer_cannot_overwrite_a_newer_session()
    {
        var id = await _h.NewCallAsync();
        var stale = await _h.SessionAsync(id);
        await _h.Orchestrator.StartRecoveryAsync(id, Harness.Account, default);

        stale.State = RecoveryState.Verified;

        await Assert.ThrowsAsync<SessionConflictException>(() => _h.Store.SaveAsync(stale, default));
        Assert.Equal(RecoveryState.CodeSent, (await _h.SessionAsync(id)).State);
    }
}
