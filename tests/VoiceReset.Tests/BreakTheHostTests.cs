using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Tests;

/// <summary>
/// Attempts to break the service over HTTP, on the host as it runs when deployed: outside
/// Development, with a dev key, and with the caller's inbox open. Nothing here may answer with a
/// server error, open a gated route, echo a secret, or let one request stand for another.
/// </summary>
public sealed partial class BreakTheHostTests : IDisposable
{
    private const string Key = "break-it-key-0123456789abcdef";
    private const string Account = "AB1234";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-break-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public BreakTheHostTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Production");
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Mocks:DevEndpoints", "true");
            host.UseSetting("Mocks:DevKey", Key);
            host.UseSetting("Mocks:OpenInbox", "true");
            host.UseSetting("Store:Path", _dbPath);
            host.UseSetting("Recovery:MinStartResponse", "00:00:00");
            host.UseSetting("Recovery:MinVerifyResponse", "00:00:00");
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    // ---- the key gate ----------------------------------------------------------------------

    [Theory]
    [InlineData("/DEV/tickets")]
    [InlineData("/Dev/Tickets")]
    [InlineData("/dev/tickets/")]
    [InlineData("/dev//tickets")]
    [InlineData("/dev/./tickets")]
    [InlineData("/%64ev/tickets")]
    [InlineData("/dev%2Ftickets")]
    [InlineData("/dev/tickets;a=b")]
    [InlineData("/dev/inbox/../tickets")]
    [InlineData("/demo/inbox/../../dev/tickets")]
    [InlineData("/demo/inbox/accounts/../../../dev/tools")]
    [InlineData("/demo/inbox/AB1234/messages/../../../../dev/accounts")]
    [InlineData("/dev/tickets?x-dev-key=" + Key)]
    [InlineData("/dev/tickets?key=" + Key)]
    [InlineData("/dev/tools")]
    [InlineData("/demo")]
    [InlineData("/demo/console.js")]
    public async Task No_spelling_of_a_gated_path_opens_it_without_the_key(string path)
    {
        var response = await _client.GetAsync(path);

        Assert.False(response.IsSuccessStatusCode, $"{path} answered {(int)response.StatusCode}");
        Assert.True((int)response.StatusCode < 500, $"{path} answered {(int)response.StatusCode}");
    }

    [Theory]
    [InlineData("Cookie", "voicereset_dev=" + Key)]
    [InlineData("Cookie", "voicereset_dev=")]
    [InlineData("Cookie", "voicereset_dev=true; x-dev-key=" + Key)]
    [InlineData("Authorization", "Bearer " + Key)]
    [InlineData("x-dev-key", "BREAK-IT-KEY-0123456789ABCDEF")]
    [InlineData("x-dev-key", "break-it-key-0123")]
    [InlineData("x-dev-key", Key + Key)]
    [InlineData("x-dev-key", "*")]
    public async Task Only_the_exact_key_in_its_own_header_opens_a_gated_route(string header, string value)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/dev/tickets");
        request.Headers.TryAddWithoutValidation(header, value);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task The_right_key_is_refused_once_guessing_has_used_up_the_allowance()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var refused = await UnlockAsync("guess-number-" + attempt);
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.False(refused.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await UnlockAsync("one-guess-too-many")).StatusCode);
    }

    [Theory]
    [InlineData("key=wrong&key=" + Key)]
    [InlineData("key[]=" + Key)]
    [InlineData("key=" + Key + "%00")]
    [InlineData("key=%20" + Key)]
    public async Task The_unlock_form_takes_one_exact_key_and_nothing_like_it(string body)
    {
        var response = await _client.PostAsync("/demo/unlock", new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"));

        Assert.False(response.Headers.Contains("Set-Cookie"));
        if (response.StatusCode != HttpStatusCode.BadRequest)
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/demo/unlock?refused", response.Headers.Location?.ToString());
        }
    }

    [Fact]
    public async Task Unlocking_leads_only_to_the_console_wherever_the_request_asked_to_go()
    {
        var response = await _client.PostAsync(
            "/demo/unlock?returnUrl=https://evil.example/&next=//evil.example",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = Key, ["returnUrl"] = "https://evil.example/" }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/demo", response.Headers.Location?.ToString());
    }

    // ---- wrong shapes ----------------------------------------------------------------------

    [Theory]
    [InlineData("PUT", "/reset")]
    [InlineData("DELETE", "/reset")]
    [InlineData("PATCH", "/reset")]
    [InlineData("POST", "/healthz")]
    [InlineData("DELETE", "/demo/unlock")]
    [InlineData("PUT", "/demo/inbox/accounts")]
    [InlineData("DELETE", "/demo/inbox/AB1234/messages")]
    public async Task A_method_a_route_does_not_take_is_refused_as_such(string method, string path)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Theory]
    [InlineData("/reset")]
    [InlineData("/demo/unlock")]
    public async Task A_form_with_more_fields_than_any_form_has_is_refused_not_crashed(string path)
    {
        var body = string.Join("&", Enumerable.Repeat("a=", 1500));

        var response = await _client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/reset", "multipart/form-data")]
    [InlineData("/reset", "multipart/form-data; boundary=x")]
    [InlineData("/demo/unlock", "multipart/form-data")]
    [InlineData("/demo/unlock", "multipart/form-data; boundary=x")]
    public async Task A_multipart_body_that_is_not_one_is_refused_not_crashed(string path, string contentType)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("--x\r\nthis is not a part\r\n\r\n"));
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        var response = await _client.PostAsync(path, content);

        Assert.True((int)response.StatusCode < 500, $"answered {(int)response.StatusCode}");
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task An_empty_reset_form_gets_the_generic_answer()
    {
        var response = await _client.PostAsync("/reset", new StringContent(string.Empty, Encoding.UTF8, "application/x-www-form-urlencoded"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("not valid or has expired", await response.Content.ReadAsStringAsync());
    }

    // ---- the reset form --------------------------------------------------------------------

    [Theory]
    [InlineData("<script>alert(1)</script>Aa1")]
    [InlineData("\"><img src=x onerror=alert(1)>")]
    [InlineData("Aa1-header\r\nSet-Cookie: pwned=1")]
    [InlineData("sh0rt!")]
    [InlineData("\u043F\u0430\u0440\u043E\u043B\u044C-\u5BC6\u7801-12345a")]
    [InlineData("zero{NUL}byte-passw0rd")]
    public async Task Whatever_is_typed_as_a_password_is_never_sent_back(string typed)
    {
        var password = typed.Replace("{NUL}", "\0");
        var (_, token) = await IssueLinkAsync();

        var response = await PostFormAsync(token, password);
        var page = await response.Content.ReadAsStringAsync();

        // Bytes that are not text are turned away as a bad request before anything reads them.
        Assert.Equal(typed.Contains("{NUL}") ? HttpStatusCode.BadRequest : HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(password, page);
        Assert.DoesNotContain(WebUtility.HtmlEncode(password), page);
        Assert.DoesNotContain("pwned", string.Join(";", response.Headers.SelectMany(h => h.Value)));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task A_password_longer_than_the_form_allows_never_reaches_the_reset_backend()
    {
        var (recoveryId, token) = await IssueLinkAsync();
        var password = string.Concat(Enumerable.Repeat("Long-passw0rd-", 40));

        var page = await (await PostFormAsync(token, password)).Content.ReadAsStringAsync();

        Assert.Contains("at most 256 characters", page);
        Assert.DoesNotContain("Long-passw0rd-", page);
        var status = await Enterprise.GetStatusAsync(recoveryId, default);
        Assert.Equal(ResetStatusKind.Pending, status.Kind);
        Assert.Null(status.LastViolation);
    }

    [Fact]
    public async Task A_token_too_long_to_be_one_is_not_written_into_the_page()
    {
        var junk = new string('A', 5000);

        var page = await _client.GetStringAsync("/reset?token=" + junk);

        Assert.DoesNotContain(new string('A', 600), page);
        Assert.Contains("name=\"token\" value=\"\"", page);
    }

    [Theory]
    [InlineData("/reset?token=a&token=b")]
    [InlineData("/reset?token=%00%0d%0a")]
    [InlineData("/reset?token=%22%3E%3Cscript%3Ealert(1)%3C/script%3E")]
    [InlineData("/reset?TOKEN=x&token[]=y")]
    [InlineData("/reset?%74oken=javascript:alert(1)")]
    public async Task A_strange_link_shows_the_form_and_runs_nothing(string path)
    {
        var response = await _client.GetAsync(path);
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("<script>alert", page);
        Assert.Single(ScriptTag().Matches(page));
    }

    [Fact]
    public async Task Going_back_and_submitting_a_better_password_is_a_new_submission()
    {
        var (recoveryId, token) = await IssueLinkAsync();
        var submissionId = Guid.NewGuid().ToString("N");

        var rejected = await (await PostFormAsync(token, "sh0rt!", submissionId)).Content.ReadAsStringAsync();
        var accepted = await (await PostFormAsync(token, "a-much-better-passw0rd", submissionId)).Content.ReadAsStringAsync();

        Assert.Contains("was not accepted", rejected);
        Assert.Contains("was submitted", accepted);
        Assert.Equal(ResetStatusKind.Completed, (await Enterprise.GetStatusAsync(recoveryId, default)).Kind);
    }

    [Fact]
    public async Task A_spent_submission_id_does_not_vouch_for_a_different_link_or_password()
    {
        var (_, token) = await IssueLinkAsync();
        var submissionId = Guid.NewGuid().ToString("N");
        var done = await (await PostFormAsync(token, "a-much-better-passw0rd", submissionId)).Content.ReadAsStringAsync();

        var otherLink = await (await PostFormAsync("not-a-link-anyone-was-sent", "a-much-better-passw0rd", submissionId)).Content.ReadAsStringAsync();
        var otherPassword = await (await PostFormAsync(token, "another-passw0rd-entirely", submissionId)).Content.ReadAsStringAsync();

        Assert.Contains("was submitted", done);
        Assert.DoesNotContain("was submitted", otherLink);
        Assert.DoesNotContain("was submitted", otherPassword);
    }

    [Fact]
    public async Task The_same_form_sent_twice_is_still_one_submission()
    {
        var (_, token) = await IssueLinkAsync();
        var submissionId = Guid.NewGuid().ToString("N");

        var first = await (await PostFormAsync(token, "a-much-better-passw0rd", submissionId)).Content.ReadAsStringAsync();
        var second = await (await PostFormAsync(token, "a-much-better-passw0rd", submissionId)).Content.ReadAsStringAsync();

        Assert.Contains("was submitted", first);
        Assert.Contains("was submitted", second);
    }

    // ---- a script in place of a browser ----------------------------------------------------

    [Fact]
    public async Task A_script_that_posts_only_the_link_and_the_password_still_resets()
    {
        var (recoveryId, token) = await IssueLinkAsync();

        var response = await _client.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["newPassword"] = "a-much-better-passw0rd",
        }));

        Assert.Contains("was submitted", await response.Content.ReadAsStringAsync());
        Assert.Equal(ResetStatusKind.Completed, (await Enterprise.GetStatusAsync(recoveryId, default)).Kind);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("<script>")]
    [InlineData("00000000000000000000000000000000000000000000000000000000000000000000")]
    public async Task A_submission_id_the_page_did_not_issue_does_not_make_a_good_link_invalid(string submissionId)
    {
        var (recoveryId, token) = await IssueLinkAsync();

        var page = await (await PostFormAsync(token, "a-much-better-passw0rd", submissionId)).Content.ReadAsStringAsync();

        Assert.Contains("was submitted", page);
        Assert.DoesNotContain(submissionId, page);
        Assert.Equal(ResetStatusKind.Completed, (await Enterprise.GetStatusAsync(recoveryId, default)).Kind);
    }

    [Fact]
    public async Task Two_different_entries_are_still_refused()
    {
        var (recoveryId, token) = await IssueLinkAsync();

        var response = await _client.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["newPassword"] = "a-much-better-passw0rd",
            ["confirmPassword"] = "a-much-better-passw0rd-with-a-typo",
        }));

        Assert.Contains("do not match", await response.Content.ReadAsStringAsync());
        Assert.Equal(ResetStatusKind.Pending, (await Enterprise.GetStatusAsync(recoveryId, default)).Kind);
    }

    [Theory]
    [InlineData("/reset")]
    [InlineData("/reset?token=abc")]
    [InlineData("/healthz")]
    public async Task A_head_request_is_answered_as_a_get_would_be(string path)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/reset/?token=abc")]
    [InlineData("/RESET?token=abc")]
    [InlineData("/reset?token=abc&utm_source=mail&x=1")]
    [InlineData("/reset?x=1&token=abc")]
    public async Task The_link_still_opens_the_form_however_a_client_rewrites_it(string path)
    {
        var page = await _client.GetStringAsync(path);

        Assert.Contains("name=\"token\" value=\"abc\"", page);
    }

    [Fact]
    public async Task Five_forms_at_once_for_one_link_complete_one_reset()
    {
        var (recoveryId, token) = await IssueLinkAsync();
        using var client = _factory.CreateClient();

        var pages = await Task.WhenAll(Enumerable.Range(0, 5).Select(async i =>
            await (await client.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = token,
                ["submissionId"] = Guid.NewGuid().ToString("N"),
                ["newPassword"] = $"a-much-better-passw0rd-{i}",
                ["confirmPassword"] = $"a-much-better-passw0rd-{i}",
            }))).Content.ReadAsStringAsync()));

        Assert.Equal(1, pages.Count(page => page.Contains("was submitted")));
        Assert.Equal(4, pages.Count(page => page.Contains("not valid or has expired")));
        Assert.Equal(ResetStatusKind.Completed, (await Enterprise.GetStatusAsync(recoveryId, default)).Kind);
    }

    // ---- the open inbox and the dev routes -------------------------------------------------

    [Theory]
    [InlineData("*")]
    [InlineData("%25")]
    [InlineData("AB%25")]
    [InlineData("AB1234%27%20OR%20%271%27%3D%271")]
    [InlineData("AB1234,CD5678")]
    public async Task The_open_inbox_serves_one_named_mailbox_and_no_pattern(string account)
    {
        await IssueLinkAsync();

        var response = await _client.GetAsync($"/demo/inbox/{account}/messages");

        Assert.True((int)response.StatusCode < 500, $"answered {(int)response.StatusCode}");
        if (response.IsSuccessStatusCode)
        {
            Assert.Equal("[]", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_mailbox_name_of_any_length_is_an_empty_mailbox()
    {
        var response = await _client.GetAsync($"/demo/inbox/{new string('Z', 5000)}/messages");

        Assert.True((int)response.StatusCode < 500);
    }

    [Theory]
    [InlineData("%27%20OR%201%3D1%20--")]
    [InlineData("..%2F..%2Fetc%2Fpasswd")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("*")]
    public async Task A_call_that_was_never_started_is_not_found_whatever_its_name(string sessionId)
    {
        using var client = KeyedClient();

        var view = await client.GetAsync($"/dev/calls/{sessionId}");
        var tool = await client.PostAsync($"/dev/calls/{sessionId}/tools/cancel_recovery", null);
        var hangup = await client.PostAsync($"/dev/calls/{sessionId}/hangup", null);

        Assert.All(new[] { view, tool, hangup }, response => Assert.True(
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"answered {(int)response.StatusCode}"));
    }

    [Fact]
    public async Task Tool_arguments_of_the_wrong_shape_start_nothing_and_use_no_attempt()
    {
        using var client = KeyedClient();
        var sessionId = (await (await client.PostAsync("/dev/calls", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();
        var bodies = new[]
        {
            "[]", "\"AB1234\"", "123", "null", "true",
            """{"account_identifier":{"a":1}}""", """{"account_identifier":["A","B"]}""", """{"account_identifier":true}""",
            """{"account_identifier":null}""", """{"ACCOUNT_IDENTIFIER":"AB1234"}""", """{"accountIdentifier":"AB1234"}""",
            """{"session_id":"x","state":"ResetConfirmed"}""",
            new string('[', 200) + new string(']', 200),
        };

        foreach (var body in bodies)
        {
            var response = await client.PostAsync($"/dev/calls/{sessionId}/tools/start_recovery", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"{body[..Math.Min(40, body.Length)]} answered {(int)response.StatusCode}");
            if (response.IsSuccessStatusCode)
            {
                Assert.Equal("need_identifier", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
            }
        }

        Assert.Empty(Enterprise.ReadInbox(Account));
        var session = await _factory.Services.GetRequiredService<ISessionStore>().GetAsync(sessionId!, default);
        Assert.Equal(RecoveryState.CollectingIdentifier, session!.State);
    }

    [Theory]
    [InlineData("confirm_reset")]
    [InlineData("mark_verified")]
    [InlineData("set_state")]
    [InlineData("read_inbox")]
    [InlineData("unlock_account")]
    [InlineData("START_RECOVERY")]
    [InlineData("start_recovery%20")]
    [InlineData("%3Cscript%3E")]
    public async Task A_tool_that_is_not_on_the_list_does_nothing(string name)
    {
        using var client = KeyedClient();
        var sessionId = (await (await client.PostAsync("/dev/calls", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();

        var response = await client.PostAsync(
            $"/dev/calls/{sessionId}/tools/{name}",
            new StringContent("""{"account_identifier":"AB1234","state":"ResetConfirmed","password":"x"}""", Encoding.UTF8, "application/json"));
        var view = await client.GetFromJsonAsync<JsonElement>($"/dev/calls/{sessionId}");

        Assert.Equal("unknown_tool", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal("CollectingIdentifier", view.GetProperty("state").GetString());
        Assert.Equal("unknown", view.GetProperty("tools")[0].GetProperty("tool").GetString());
        Assert.Empty(Enterprise.ReadInbox(Account));
    }

    [Fact]
    public async Task Health_says_nothing_about_how_the_service_is_configured()
    {
        var health = await _client.GetFromJsonAsync<JsonElement>("/healthz");

        Assert.Equal(["status", "commit", "telephony", "standInServices", "services"], health.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain(Key, health.GetRawText());
        Assert.DoesNotContain(_dbPath.Replace("\\", "\\\\"), health.GetRawText());
    }

    private MockEnterprise Enterprise => _factory.Services.GetRequiredService<MockEnterprise>();

    private HttpClient KeyedClient()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("x-dev-key", Key);
        return client;
    }

    private Task<HttpResponseMessage> UnlockAsync(string key) =>
        _client.PostAsync("/demo/unlock", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = key }));

    private async Task<(string RecoveryId, string Token)> IssueLinkAsync()
    {
        var started = await Enterprise.StartRecoveryAsync(Account, Guid.NewGuid().ToString(), default);
        var code = CodePattern().Match(Enterprise.ReadInbox(Account).Last().Body).Groups[1].Value;
        await Enterprise.SubmitCodeAsync(started.RecoveryId!, code, Guid.NewGuid().ToString(), default);
        await Enterprise.RequestResetLinkAsync(started.RecoveryId!, Guid.NewGuid().ToString(), default);
        return (started.RecoveryId!, Enterprise.ReadInbox(Account).Last().Body.Split("token=")[1]);
    }

    private Task<HttpResponseMessage> PostFormAsync(string token, string password, string? submissionId = null) =>
        _client.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["submissionId"] = submissionId ?? Guid.NewGuid().ToString("N"),
            ["newPassword"] = password,
            ["confirmPassword"] = password,
        }));

    [GeneratedRegex(@"code is (\d{6})")]
    private static partial Regex CodePattern();

    [GeneratedRegex("<script", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTag();
}

/// <summary>
/// The Event Grid webhook with telephony configured against placeholder Azure values and the
/// shared secret presented. Nothing here reaches Azure: every body is one the route must turn
/// away or ignore before it would answer a call.
/// </summary>
public sealed class BreakTheWebhookTests : IDisposable
{
    private const string Secret = "break-it-webhook-secret";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-hook-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public BreakTheWebhookTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.UseSetting("Store:Path", _dbPath);
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Mocks:DevEndpoints", "false");
            host.UseSetting("Voice:PublicBaseUrl", "https://voice.example.test");
            host.UseSetting("Voice:AcsConnectionString", "endpoint=https://placeholder.communication.azure.com/;accesskey=" + Convert.ToBase64String(new byte[32]));
            host.UseSetting("Voice:AcsResourceId", "00000000-0000-0000-0000-000000000000");
            host.UseSetting("Voice:EventGridSecret", Secret);
            host.UseSetting("Voice:VoiceLiveEndpoint", "https://placeholder.services.ai.azure.com");
        });
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("x-webhook-secret", Secret);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[1,"a",null,[],{}]""")]
    [InlineData("""[{"eventType":"Microsoft.Communication.IncomingCall"}]""")]
    [InlineData("""[{"eventType":"Microsoft.Communication.IncomingCall","data":"x"}]""")]
    [InlineData("""[{"eventType":"Microsoft.Communication.IncomingCall","data":[1,2]}]""")]
    [InlineData("""[{"eventType":"Microsoft.Communication.IncomingCall","data":{}}]""")]
    [InlineData("""[{"id":7,"eventType":"Microsoft.Communication.IncomingCall","data":{"incomingCallContext":5,"correlationId":["x"]}}]""")]
    [InlineData("""[{"id":"e1","eventType":"Microsoft.Communication.IncomingCall","data":{"incomingCallContext":"ctx"}}]""")]
    [InlineData("""[{"id":"e1","eventType":"Microsoft.Communication.IncomingCall","data":{"correlationId":"c1"}}]""")]
    [InlineData("""[{"eventType":7,"data":{}}]""")]
    [InlineData("""[{"eventType":"microsoft.communication.incomingcall","data":{"incomingCallContext":"ctx","correlationId":"c1"},"id":"e1"}]""")]
    public async Task An_event_that_is_not_a_whole_incoming_call_starts_no_call(string body)
    {
        var response = await PostAsync(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await _factory.Services.GetRequiredService<ISessionStore>().ListOpenAsync(default));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("\"events\"")]
    [InlineData("123")]
    [InlineData("null")]
    [InlineData("[")]
    [InlineData("")]
    [InlineData("[{\"eventType\":\"Microsoft.EventGrid.SubscriptionValidationEvent\",\"data\":{\"validationCode\":7}}]")]
    [InlineData("[{\"eventType\":\"Microsoft.EventGrid.SubscriptionValidationEvent\",\"data\":{}}]")]
    public async Task A_body_that_is_not_a_list_of_events_is_a_bad_request(string body)
    {
        var response = await PostAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_body_nested_deeper_than_any_event_is_a_bad_request()
    {
        var response = await PostAsync(new string('[', 500) + new string(']', 500));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task The_webhook_takes_posts_only(string method)
    {
        var response = await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/api/events/incoming-call"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    private Task<HttpResponseMessage> PostAsync(string body) =>
        _client.PostAsync("/api/events/incoming-call", new StringContent(body, Encoding.UTF8, "application/json"));
}
