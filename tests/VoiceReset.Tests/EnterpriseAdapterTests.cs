using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Http;

namespace VoiceReset.Tests;

/// <summary>
/// The HTTP adapters at the wire: the URL, headers and body each one sends, and what it makes of
/// each reply. The format asserted here is this service's provisional one; the rules about what
/// is never believed hold whatever format replaces it.
/// </summary>
public sealed class EnterpriseAdapterTests
{
    private const string Credential = "credential-5e1f09";
    private readonly ScriptedHandler _wire = new();

    [Fact]
    public async Task Start_recovery_posts_the_identifier_with_the_credential_and_the_idempotency_key()
    {
        _wire.Reply(HttpStatusCode.OK, """{"status":"code_sent","recoveryId":"rec-1"}""");

        var result = await Issuer().StartRecoveryAsync("AB1234", "session-1:start:1", default);

        var sent = Assert.Single(_wire.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://identity.test/api/recoveries", sent.Url.AbsoluteUri);
        Assert.Equal(Credential, sent.Headers["x-api-key"]);
        Assert.Equal("session-1:start:1", sent.Headers["Idempotency-Key"]);
        Assert.Equal("""{"accountIdentifier":"AB1234"}""", sent.Body);
        Assert.Equal(new StartRecoveryResult(StartRecoveryKind.CodeSent, "rec-1"), result);
    }

    [Fact]
    public async Task The_recovery_handle_is_escaped_into_the_path_and_the_code_goes_in_the_body()
    {
        _wire.Reply(HttpStatusCode.OK, """{"status":"wrong","attemptsRemaining":1}""");

        var result = await Issuer().SubmitCodeAsync("rec/1 ?x=2", "123456", "k", default);

        var sent = Assert.Single(_wire.Requests);
        Assert.Equal("https://identity.test/api/recoveries/rec%2F1%20%3Fx%3D2/verify", sent.Url.AbsoluteUri);
        Assert.Equal("""{"code":"123456"}""", sent.Body);
        Assert.DoesNotContain("123456", sent.Url.AbsoluteUri);
        Assert.Equal(new VerifyResult(VerifyKind.Wrong, 1), result);
    }

    [Theory]
    [InlineData(200, """{"status":"verified"}""", VerifyKind.Verified)]
    [InlineData(200, """{"Result":"VERIFIED"}""", VerifyKind.Verified)]
    [InlineData(409, """{"status":"attempts_exhausted"}""", VerifyKind.Exhausted)]
    [InlineData(410, """{"status":"code-expired"}""", VerifyKind.Expired)]
    [InlineData(429, null, VerifyKind.Throttled)]
    public async Task A_verification_reply_is_read_by_its_status_word(int status, string? json, VerifyKind expected)
    {
        _wire.Reply((HttpStatusCode)status, json);

        Assert.Equal(expected, (await Issuer().SubmitCodeAsync("rec-1", "123456", "k", default)).Kind);
    }

    [Theory]
    [InlineData(200, "{}")]
    [InlineData(200, """{"status":"mystery"}""")]
    [InlineData(200, "<html>ok</html>")]
    [InlineData(200, """["verified"]""")]
    [InlineData(204, null)]
    [InlineData(302, null)]
    [InlineData(401, null)]
    [InlineData(404, null)]
    public async Task A_reply_that_is_not_recognised_is_refused_not_guessed(int status, string? json)
    {
        _wire.Reply((HttpStatusCode)status, json).Reply((HttpStatusCode)status, json).Reply((HttpStatusCode)status, json);

        var start = await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().StartRecoveryAsync("AB1234", "k", default));
        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().SubmitCodeAsync("rec-1", "123456", "k", default));
        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().RequestResetLinkAsync("rec-1", "k", default));

        Assert.Equal(status, start.HttpStatus);
        Assert.Equal($"Unexpected reply to start recovery (HTTP {status}).", start.Message);
    }

    [Theory]
    [InlineData(400, """{"status":"code_sent","recoveryId":"rec-1"}""")]
    [InlineData(403, """{"status":"verified"}""")]
    [InlineData(404, """{"status":"sent"}""")]
    public async Task A_result_that_grants_something_is_believed_only_on_success(int status, string json)
    {
        _wire.Reply((HttpStatusCode)status, json).Reply((HttpStatusCode)status, json).Reply((HttpStatusCode)status, json);

        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().StartRecoveryAsync("AB1234", "k", default));
        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().SubmitCodeAsync("rec-1", "123456", "k", default));
        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().RequestResetLinkAsync("rec-1", "k", default));
    }

    [Fact]
    public async Task A_code_sent_reply_without_a_recovery_handle_is_refused()
    {
        _wire.Reply(HttpStatusCode.OK, """{"status":"code_sent"}""");

        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().StartRecoveryAsync("AB1234", "k", default));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(408)]
    public async Task An_unavailable_service_throws_so_the_caller_retries_with_the_same_key(int status)
    {
        _wire.Reply((HttpStatusCode)status, """{"status":"verified"}""");

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => Issuer().SubmitCodeAsync("rec-1", "123456", "k", default));

        Assert.Equal((HttpStatusCode)status, failure.StatusCode);
    }

    [Fact]
    public async Task Cancelling_is_confirmed_only_by_success()
    {
        _wire.Reply(HttpStatusCode.NoContent).Reply(HttpStatusCode.Conflict, """{"status":"cancelled"}""");

        await Issuer().CancelAsync("rec-1", default);
        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().CancelAsync("rec-1", default));

        Assert.Equal("https://identity.test/api/recoveries/rec-1/cancel", _wire.Requests[0].Url.AbsoluteUri);
    }

    [Fact]
    public async Task The_password_and_the_link_token_travel_in_the_body_and_never_in_the_url()
    {
        _wire.Reply(HttpStatusCode.OK, """{"status":"completed"}""");

        var result = await Reset().CompleteAsync("link-token-8842", "Zq7-unmistakable-passphrase", "form:abc", default);

        var sent = Assert.Single(_wire.Requests);
        Assert.Equal("https://reset-backend.test/resets/complete", sent.Url.AbsoluteUri);
        Assert.Equal("form:abc", sent.Headers["Idempotency-Key"]);
        Assert.Equal("link-token-8842", JsonSerializer.Deserialize<JsonElement>(sent.Body).GetProperty("token").GetString());
        Assert.Equal("Zq7-unmistakable-passphrase", JsonSerializer.Deserialize<JsonElement>(sent.Body).GetProperty("newPassword").GetString());
        Assert.DoesNotContain(sent.Headers, header => header.Value.Contains("link-token-8842") || header.Value.Contains("Zq7-unmistakable"));
        Assert.Equal(ResetSubmitKind.Completed, result.Kind);
    }

    [Fact]
    public async Task A_policy_rejection_carries_only_a_code_and_a_bounded_description()
    {
        var longText = new string('x', 500);
        _wire.Reply(HttpStatusCode.UnprocessableEntity,
            """{"status":"policy_violation","violation":{"code":"too short!<script>","description":"LONG","occurrenceId":"occ-1","submitted":"hunter2"}}"""
                .Replace("LONG", longText));

        var result = await Reset().CompleteAsync("t", "hunter2-hunter2", "k", default);

        Assert.Equal(ResetSubmitKind.PolicyViolation, result.Kind);
        Assert.Equal("tooshortscript", result.Violation!.Code);
        Assert.Equal(200, result.Violation.Description.Length);
        Assert.Equal("occ-1", result.Violation.OccurrenceId);
    }

    [Fact]
    public async Task A_rejection_that_repeats_the_password_does_not_carry_it_onward()
    {
        const string password = "Zq7-unmistakable-passphrase";
        _wire.Reply(HttpStatusCode.UnprocessableEntity,
            """{"status":"policy_violation","violation":{"code":"reused","description":"'SECRET' was used before."}}"""
                .Replace("SECRET", password));

        var result = await Reset().CompleteAsync("t", password, "k", default);

        Assert.Equal(ResetSubmitKind.PolicyViolation, result.Kind);
        Assert.DoesNotContain(password, result.Violation!.Description);
        Assert.Equal("It does not meet the password policy.", result.Violation.Description);
    }

    [Fact]
    public async Task A_rejection_with_no_readable_reason_is_still_a_rejection()
    {
        _wire.Reply(HttpStatusCode.UnprocessableEntity, """{"status":"policy_violation"}""");

        var result = await Reset().CompleteAsync("t", "whatever-123456", "k", default);

        Assert.Equal(ResetSubmitKind.PolicyViolation, result.Kind);
        Assert.Equal("It does not meet the password policy.", result.Violation!.Description);
    }

    [Fact]
    public async Task A_bare_not_found_is_not_taken_for_a_spent_link()
    {
        _wire.Reply(HttpStatusCode.NotFound).Reply(HttpStatusCode.Gone, """{"status":"invalid_or_expired_link"}""");

        await Assert.ThrowsAsync<EnterpriseContractException>(() => Reset().CompleteAsync("t", "whatever-123456", "k", default));
        Assert.Equal(ResetSubmitKind.InvalidOrExpiredLink, (await Reset().CompleteAsync("t", "whatever-123456", "k", default)).Kind);
    }

    [Theory]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1"}""", UnlockState.NotRequired)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":"not_required"}""", UnlockState.NotRequired)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":"completed"}""", UnlockState.Completed)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":{"required":true,"completed":true}}""", UnlockState.Completed)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":{"required":false}}""", UnlockState.NotRequired)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":"in_progress"}""", UnlockState.Pending)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":{"state":"queued"}}""", UnlockState.Pending)]
    [InlineData("""{"status":"completed","receiptId":"rcpt-1","unlock":true}""", UnlockState.Pending)]
    public async Task A_completed_status_carries_its_receipt_and_an_unlock_it_cannot_read_stays_pending(string json, UnlockState unlock)
    {
        _wire.Reply(HttpStatusCode.OK, json);

        var status = await Reset().GetStatusAsync("rec-1", default);

        var sent = Assert.Single(_wire.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("https://reset-backend.test/resets/rec-1", sent.Url.AbsoluteUri);
        Assert.False(sent.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal(new ResetStatus(ResetStatusKind.Completed, "rcpt-1", unlock), status);
    }

    [Fact]
    public async Task A_completed_status_is_believed_only_on_success_and_a_missing_receipt_stays_missing()
    {
        _wire.Reply(HttpStatusCode.NotFound, """{"status":"completed","receiptId":"rcpt-1"}""")
            .Reply(HttpStatusCode.OK, """{"status":"completed"}""");

        await Assert.ThrowsAsync<EnterpriseContractException>(() => Reset().GetStatusAsync("rec-1", default));
        var withoutReceipt = await Reset().GetStatusAsync("rec-1", default);

        Assert.Equal(ResetStatusKind.Completed, withoutReceipt.Kind);
        Assert.Null(withoutReceipt.ReceiptId);
    }

    [Fact]
    public async Task A_pending_status_carries_the_last_rejection_and_other_states_are_read()
    {
        _wire.Reply(HttpStatusCode.OK, """{"status":"pending","lastViolation":{"code":"too_short","description":"It must be longer.","occurrenceId":"occ-9"}}""")
            .Reply(HttpStatusCode.OK, """{"status":"pending","lastViolation":null}""")
            .Reply(HttpStatusCode.OK, """{"status":"expired"}""")
            .Reply(HttpStatusCode.NotFound);

        var rejected = await Reset().GetStatusAsync("rec-1", default);
        var pending = await Reset().GetStatusAsync("rec-1", default);
        var expired = await Reset().GetStatusAsync("rec-1", default);
        var missing = await Reset().GetStatusAsync("rec-1", default);

        Assert.Equal(new PolicyViolation("too_short", "It must be longer.", "occ-9"), rejected.LastViolation);
        Assert.Equal(new ResetStatus(ResetStatusKind.Pending), pending);
        Assert.Equal(ResetStatusKind.Expired, expired.Kind);
        Assert.Equal(ResetStatusKind.NotFound, missing.Kind);
    }

    [Fact]
    public async Task A_ticket_is_posted_once_per_key_and_its_reference_returned()
    {
        _wire.Reply(HttpStatusCode.Created, """{"reference":"INC-0042"}""");
        var ticket = new TicketRequest("session-1", "rec-1", TicketOutcome.Resolved, "reset confirmed", "rcpt-1");

        var reference = await Tickets().RecordAsync(ticket, "session-1", default);

        var sent = Assert.Single(_wire.Requests);
        Assert.Equal("https://tickets.test/v1/tickets", sent.Url.AbsoluteUri);
        Assert.Equal("session-1", sent.Headers["Idempotency-Key"]);
        Assert.Equal(
            """{"sessionId":"session-1","recoveryId":"rec-1","outcome":"resolved","reason":"reset confirmed","receiptId":"rcpt-1"}""",
            sent.Body);
        Assert.Equal("INC-0042", reference);
    }

    [Theory]
    [InlineData(200, "{}")]
    [InlineData(201, """{"reference":""}""")]
    [InlineData(400, """{"reference":"INC-0042"}""")]
    public async Task A_ticket_reference_is_never_made_up(int status, string json)
    {
        _wire.Reply((HttpStatusCode)status, json);
        var ticket = new TicketRequest("session-1", null, TicketOutcome.Escalated, "browser_inaccessible", null);

        await Assert.ThrowsAsync<EnterpriseContractException>(() => Tickets().RecordAsync(ticket, "session-1", default));
    }

    [Fact]
    public async Task Without_a_credential_no_credential_header_is_sent_and_routes_and_the_key_header_follow_configuration()
    {
        _wire.Reply(HttpStatusCode.OK, """{"status":"sent"}""");
        var client = new EnterpriseClient(
            new HttpClient(_wire),
            new EndpointOptions { BaseUrl = "https://identity.test/api/" },
            "X-Request-Id",
            NullLogger<EnterpriseClient>.Instance);
        var issuer = new HttpIdentityIssuer(client, new RouteOptions { RequestResetLink = "/v2/links/{recoveryId}" });

        await issuer.RequestResetLinkAsync("rec-1", "session-1:link", default);

        var sent = Assert.Single(_wire.Requests);
        Assert.Equal("https://identity.test/api/v2/links/rec-1", sent.Url.AbsoluteUri);
        Assert.Equal("session-1:link", sent.Headers["X-Request-Id"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.False(sent.Headers.ContainsKey("x-api-key"));
    }

    [Fact]
    public async Task A_reply_longer_than_the_cap_is_not_read()
    {
        var padding = new string(' ', 70_000);
        _wire.Reply(HttpStatusCode.OK, $$"""{"status":"verified","padding":"{{padding}}"}""");

        await Assert.ThrowsAsync<EnterpriseContractException>(() => Issuer().SubmitCodeAsync("rec-1", "123456", "k", default));
    }

    private HttpIdentityIssuer Issuer() => new(Client("https://identity.test/api", "x-api-key"), new RouteOptions());

    private HttpResetService Reset() => new(Client("https://reset-backend.test/", "Authorization"), new RouteOptions());

    private HttpTicketService Tickets() => new(Client("https://tickets.test/v1", "x-api-key"), new RouteOptions());

    private EnterpriseClient Client(string baseUrl, string authHeader) => new(
        new HttpClient(_wire, disposeHandler: false),
        new EndpointOptions { BaseUrl = baseUrl, AuthHeader = authHeader, AuthValue = Credential },
        "Idempotency-Key",
        NullLogger<EnterpriseClient>.Instance);
}
