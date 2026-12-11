using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace VoiceReset.Tests;

/// <summary>
/// The demo console and the /dev routes it calls, over HTTP on the real host with the stand-in
/// services. The page's own script is not executed here: these tests pin what it is served with
/// and every answer it reads.
/// </summary>
public sealed partial class DemoConsoleTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-demo-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public DemoConsoleTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Mocks:DevEndpoints", "true");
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

    [Fact]
    public async Task The_page_is_served_under_a_policy_that_runs_only_its_own_script()
    {
        var response = await _client.GetAsync("/demo");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("script-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("unsafe", csp);

        // The policy would block these silently, leaving a page that loads and does nothing.
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotMatch(InlineScriptPattern(), html);
        Assert.DoesNotMatch(InlineHandlerOrStylePattern(), html);
    }

    [Theory]
    [InlineData("/demo/console.css", "text/css")]
    [InlineData("/demo/console.js", "text/javascript")]
    public async Task The_page_assets_are_served(string path, string mediaType)
    {
        var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.NotEmpty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_root_leads_to_the_console()
    {
        var response = await _client.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/demo", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task The_console_has_no_password_field_and_writes_no_markup_from_data()
    {
        var page = await _client.GetStringAsync("/demo");
        var script = await _client.GetStringAsync("/demo/console.js");

        Assert.DoesNotMatch(PasswordFieldPattern(), page + script);
        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
        Assert.DoesNotContain("document.write", script);
    }

    [Fact]
    public async Task Every_route_the_script_calls_is_one_the_host_maps()
    {
        var script = await _client.GetStringAsync("/demo/console.js");
        var paths = ApiPathPattern().Matches(script).Select(match => match.Groups[1].Value).Distinct().ToList();
        var sessionId = (await StartCallAsync()).GetProperty("sessionId").GetString()!;

        Assert.True(paths.Count >= 6, "The pattern no longer finds the script's routes.");
        foreach (var template in paths)
        {
            var path = TemplateHolePattern().Replace(template, hole => hole.Value.Contains("sessionId") ? sessionId
                : hole.Value.Contains("name") ? "check_reset_status"
                : "AB1234");
            var response = path.EndsWith("/hangup") || path.Contains("/tools/") || path == "/dev/calls"
                ? await _client.PostAsync(path, null)
                : await _client.GetAsync(path);

            Assert.True(response.IsSuccessStatusCode, $"{template} answered {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task The_tool_list_is_the_one_the_model_is_given()
    {
        var tools = await GetAsync("/dev/tools");

        Assert.Equal(
            new[] { "start_recovery", "submit_verification_code", "resend_code", "request_reset_link", "check_reset_status", "escalate", "cancel_recovery", "end_call" },
            tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).ToArray());
        var escalate = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "escalate");
        Assert.NotEmpty(escalate.GetProperty("parameters").GetProperty("properties").GetProperty("reason").GetProperty("enum").EnumerateArray());
    }

    [Fact]
    public async Task A_whole_journey_shows_in_the_views_the_console_reads()
    {
        const string account = "CD5678";
        Assert.True(await IsLockedAsync(account));

        var call = await StartCallAsync();
        var sessionId = call.GetProperty("sessionId").GetString()!;
        Assert.Contains("never say a password", call.GetProperty("greeting").GetString());
        Assert.True(call.GetProperty("startedAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.Equal("code_sent", await ToolAsync(sessionId, "start_recovery", new { account_identifier = account }));
        var view = await GetAsync($"/dev/calls/{sessionId}");
        Assert.Equal("CodeSent", view.GetProperty("state").GetString());
        Assert.Equal(account, view.GetProperty("accountIdentifier").GetString());
        Assert.False(view.GetProperty("decoy").GetBoolean());
        Assert.Equal(1, view.GetProperty("challengesIssued").GetInt32());
        Assert.Equal(3, view.GetProperty("maxChallenges").GetInt32());
        Assert.True(view.GetProperty("codeExpiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("linkExpiresAt").ValueKind);

        var code = CodePattern().Match(await LastInboxBodyAsync(account)).Groups[1].Value;
        Assert.Equal("verified", await ToolAsync(sessionId, "submit_verification_code", new { code }));
        Assert.Equal("link_sent", await ToolAsync(sessionId, "request_reset_link"));
        view = await GetAsync($"/dev/calls/{sessionId}");
        Assert.True(view.GetProperty("linkExpiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(9));

        var link = await LastInboxBodyAsync(account);
        await _client.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = link.Split("token=")[1],
            ["submissionId"] = Guid.NewGuid().ToString("N"),
            ["newPassword"] = "Console-test-passphrase-9",
            ["confirmPassword"] = "Console-test-passphrase-9",
        }));

        Assert.Equal("reset_confirmed", await ToolAsync(sessionId, "check_reset_status"));
        view = await GetAsync($"/dev/calls/{sessionId}");
        Assert.Equal("ResetConfirmed", view.GetProperty("state").GetString());
        Assert.Equal("Resolved", view.GetProperty("outcome").GetString());
        Assert.True(view.GetProperty("unlocked").GetBoolean());
        Assert.StartsWith("rcpt-", view.GetProperty("receiptId").GetString());
        Assert.False(await IsLockedAsync(account));

        var ticket = (await GetAsync("/dev/tickets")).EnumerateArray().Single(t => t.GetProperty("sessionId").GetString() == sessionId);
        Assert.Equal(view.GetProperty("ticketReference").GetString(), ticket.GetProperty("reference").GetString());
        Assert.Equal("Resolved", ticket.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Only_the_dev_view_tells_an_unknown_account_from_a_real_one()
    {
        var real = (await StartCallAsync()).GetProperty("sessionId").GetString()!;
        var unknown = (await StartCallAsync()).GetProperty("sessionId").GetString()!;

        var realAnswer = await ToolResultAsync(real, "start_recovery", new { account_identifier = "AB1234" });
        var unknownAnswer = await ToolResultAsync(unknown, "start_recovery", new { account_identifier = "ZZ9999" });

        Assert.Equal(realAnswer.GetRawText(), unknownAnswer.GetRawText());
        Assert.False((await GetAsync($"/dev/calls/{real}")).GetProperty("decoy").GetBoolean());
        Assert.True((await GetAsync($"/dev/calls/{unknown}")).GetProperty("decoy").GetBoolean());
        Assert.Empty((await GetAsync("/dev/inbox/ZZ9999")).EnumerateArray());
    }

    [Fact]
    public async Task The_dev_view_lists_a_calls_tool_calls_by_name_and_status_and_never_their_arguments()
    {
        var sessionId = (await StartCallAsync()).GetProperty("sessionId").GetString()!;

        await ToolAsync(sessionId, "request_reset_link");
        await ToolAsync(sessionId, "start_recovery", new { account_identifier = "AB1234" });
        await ToolAsync(sessionId, "submit_verification_code", new { code = "42" });
        await ToolAsync(sessionId, "no_such_tool_6f1c", new { code = "135790" });

        var view = await GetAsync($"/dev/calls/{sessionId}");
        var tools = view.GetProperty("tools").EnumerateArray()
            .Select(entry => entry.GetProperty("tool").GetString() + ":" + entry.GetProperty("status").GetString())
            .ToArray();

        Assert.Equal(
            ["request_reset_link:not_available", "start_recovery:code_sent", "submit_verification_code:need_full_code", "unknown:unknown_tool"],
            tools);
        Assert.DoesNotContain("135790", view.GetRawText());
        Assert.DoesNotContain("6f1c", view.GetRawText());
    }

    [Fact]
    public async Task A_call_that_does_not_exist_and_a_malformed_body_are_refused()
    {
        var sessionId = (await StartCallAsync()).GetProperty("sessionId").GetString()!;

        var missing = await _client.PostAsync("/dev/calls/00000000000000000000000000000000/tools/resend_code", null);
        var malformed = await _client.PostAsync(
            $"/dev/calls/{sessionId}/tools/start_recovery", new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    private async Task<JsonElement> GetAsync(string path) =>
        await _client.GetFromJsonAsync<JsonElement>(path);

    private async Task<JsonElement> StartCallAsync()
    {
        var response = await _client.PostAsync("/dev/calls", null);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<JsonElement> ToolResultAsync(string sessionId, string name, object? arguments = null)
    {
        var response = arguments is null
            ? await _client.PostAsync($"/dev/calls/{sessionId}/tools/{name}", null)
            : await _client.PostAsJsonAsync($"/dev/calls/{sessionId}/tools/{name}", arguments);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string?> ToolAsync(string sessionId, string name, object? arguments = null) =>
        (await ToolResultAsync(sessionId, name, arguments)).GetProperty("status").GetString();

    private async Task<string> LastInboxBodyAsync(string account) =>
        (await GetAsync($"/dev/inbox/{account}")).EnumerateArray().Last().GetProperty("body").GetString()!;

    private async Task<bool> IsLockedAsync(string account) =>
        (await GetAsync("/dev/accounts")).EnumerateArray()
            .Single(candidate => candidate.GetProperty("identifier").GetString() == account)
            .GetProperty("locked").GetBoolean();

    [GeneratedRegex(@"code is (\d{6})")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"type\s*=\s*['""]?password|\.type\s*=\s*['""]password", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordFieldPattern();

    [GeneratedRegex(@"<script(?![^>]*\bsrc=)", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScriptPattern();

    [GeneratedRegex(@"<[^>]+\s(on[a-z]+|style)\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineHandlerOrStylePattern();

    // A route as the script writes it: a quoted or template string that starts with /dev/ or /healthz.
    [GeneratedRegex(@"['`](/(?:dev/[^'`\s]*|healthz))['`]")]
    private static partial Regex ApiPathPattern();

    [GeneratedRegex(@"\$\{[^}]+\}")]
    private static partial Regex TemplateHolePattern();
}
