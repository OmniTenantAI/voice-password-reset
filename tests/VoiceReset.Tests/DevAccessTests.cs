using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace VoiceReset.Tests;

/// <summary>
/// The key in front of the /dev routes and the demo pages, over HTTP on the real host as it runs
/// when hosted: outside Development, with a key configured.
/// </summary>
public sealed partial class DevAccessTests : IDisposable
{
    private const string Key = "test-dev-key-0123456789abcdef";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-key-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public DevAccessTests()
    {
        _factory = Host("Production", Key);
    }

    public void Dispose()
    {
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
    [InlineData("GET", "/dev/accounts")]
    [InlineData("GET", "/dev/inbox/AB1234")]
    [InlineData("GET", "/dev/tickets")]
    [InlineData("GET", "/dev/tools")]
    [InlineData("POST", "/dev/calls")]
    [InlineData("GET", "/dev/calls/00000000000000000000000000000000")]
    [InlineData("POST", "/dev/calls/00000000000000000000000000000000/hangup")]
    [InlineData("GET", "/dev/calls/00000000000000000000000000000000/audio")]
    [InlineData("POST", "/dev/calls/00000000000000000000000000000000/tools/resend_code")]
    public async Task Every_dev_route_is_refused_without_the_key(string method, string path)
    {
        using var client = Client();

        var bare = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        var wrong = new HttpRequestMessage(new HttpMethod(method), path);
        wrong.Headers.Add("x-dev-key", Key + "x");

        Assert.Equal(HttpStatusCode.Unauthorized, bare.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);
    }

    [Fact]
    public async Task The_key_in_a_header_opens_the_dev_routes()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Add("x-dev-key", Key);

        var accounts = await client.GetFromJsonAsync<JsonElement>("/dev/accounts");
        var call = await client.PostAsync("/dev/calls", null);

        Assert.Equal(2, accounts.GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
    }

    [Fact]
    public async Task The_audio_route_does_not_exist_where_the_voice_service_is_not_configured()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Add("x-dev-key", Key);
        var sessionId = (await (await client.PostAsync("/dev/calls", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/dev/calls/{sessionId}/audio")).StatusCode);
    }

    [Theory]
    [InlineData("/demo")]
    [InlineData("/demo/console.js")]
    [InlineData("/demo/inbox")]
    [InlineData("/demo/inbox.js")]
    public async Task A_demo_page_sends_a_browser_without_the_cookie_to_the_unlock_page(string path)
    {
        using var client = Client();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/demo/unlock", response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("/demo/inbox/accounts")]
    [InlineData("/demo/inbox/AB1234/messages")]
    public async Task The_inbox_data_is_refused_without_the_key_and_served_with_it(string path)
    {
        using var client = Client();
        var keyed = new HttpRequestMessage(HttpMethod.Get, path);
        keyed.Headers.Add("x-dev-key", Key);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(keyed)).StatusCode);
    }

    [Theory]
    [InlineData("/demo/inbox")]
    [InlineData("/demo/inbox.js")]
    [InlineData("/demo/inbox/accounts")]
    [InlineData("/demo/inbox/AB1234/messages")]
    public async Task An_open_inbox_is_served_without_the_key(string path)
    {
        using var factory = Host("Production", Key, openInbox: true);
        using var client = Client(factory);

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
    }

    [Theory]
    [InlineData("GET", "/dev/accounts", HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/dev/inbox/AB1234", HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/dev/tickets", HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/dev/tools", HttpStatusCode.Unauthorized)]
    [InlineData("POST", "/dev/calls", HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/dev/calls/00000000000000000000000000000000", HttpStatusCode.Unauthorized)]
    [InlineData("POST", "/dev/calls/00000000000000000000000000000000/hangup", HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/dev/calls/00000000000000000000000000000000/audio", HttpStatusCode.Unauthorized)]
    [InlineData("POST", "/dev/calls/00000000000000000000000000000000/tools/resend_code", HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/demo", HttpStatusCode.Redirect)]
    [InlineData("GET", "/demo/console.js", HttpStatusCode.Redirect)]
    public async Task An_open_inbox_opens_nothing_else(string method, string path, HttpStatusCode expected)
    {
        using var factory = Host("Production", Key, openInbox: true);
        using var client = Client(factory);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task An_open_inbox_shows_what_the_issuer_sent_and_takes_no_writes()
    {
        using var factory = Host("Production", Key, openInbox: true);
        using var caller = Client(factory);
        using var agent = Client(factory);
        agent.DefaultRequestHeaders.Add("x-dev-key", Key);
        var sessionId = (await (await agent.PostAsync("/dev/calls", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();
        await agent.PostAsJsonAsync($"/dev/calls/{sessionId}/tools/start_recovery", new { account_identifier = "AB1234" });

        var accounts = await caller.GetFromJsonAsync<JsonElement>("/demo/inbox/accounts");
        var messages = await caller.GetFromJsonAsync<JsonElement>("/demo/inbox/AB1234/messages");
        var unknown = await caller.GetFromJsonAsync<JsonElement>("/demo/inbox/ZZ9999/messages");

        Assert.Equal(2, accounts.GetArrayLength());
        Assert.Matches(@"\b\d{6}\b", Assert.Single(messages.EnumerateArray()).GetProperty("body").GetString()!);
        Assert.Equal(0, unknown.GetArrayLength());
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
        {
            var write = await caller.SendAsync(new HttpRequestMessage(method, "/demo/inbox/AB1234/messages"));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, write.StatusCode);
        }
    }

    [Fact]
    public async Task The_inbox_says_which_messages_still_work_and_which_call_each_came_from()
    {
        using var factory = Host("Production", Key, openInbox: true);
        using var caller = Client(factory);
        using var agent = Client(factory);
        agent.DefaultRequestHeaders.Add("x-dev-key", Key);

        var first = (await (await agent.PostAsync("/dev/calls", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();
        await agent.PostAsJsonAsync($"/dev/calls/{first}/tools/start_recovery", new { account_identifier = "AB1234" });
        var code = Assert.Single((await caller.GetFromJsonAsync<JsonElement>("/demo/inbox/AB1234/messages")).EnumerateArray());
        Assert.True(code.GetProperty("live").GetBoolean());
        Assert.Equal(1, code.GetProperty("call").GetInt32());

        // The caller hangs up: that code is dead, and the page can set it aside.
        await agent.PostAsync($"/dev/calls/{first}/hangup", null);
        code = Assert.Single((await caller.GetFromJsonAsync<JsonElement>("/demo/inbox/AB1234/messages")).EnumerateArray());
        Assert.False(code.GetProperty("live").GetBoolean());
        Assert.True(code.GetProperty("ended").GetBoolean());

        // A second call for the same account: only its code works, and it is numbered as a new call.
        var second = (await (await agent.PostAsync("/dev/calls", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString();
        await agent.PostAsJsonAsync($"/dev/calls/{second}/tools/start_recovery", new { account_identifier = "AB1234" });
        var messages = (await caller.GetFromJsonAsync<JsonElement>("/demo/inbox/AB1234/messages")).EnumerateArray().ToList();
        Assert.Equal([(1, false), (2, true)], messages.Select(m => (m.GetProperty("call").GetInt32(), m.GetProperty("live").GetBoolean())));

        // The first call's ticket carries when it was recorded: before the second call began.
        var ticket = Assert.Single((await agent.GetFromJsonAsync<JsonElement>("/dev/tickets")).EnumerateArray());
        Assert.True(ticket.GetProperty("at").GetDateTimeOffset() <= messages[1].GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public async Task The_unlock_page_posts_only_to_itself_and_runs_no_script()
    {
        using var client = Client();

        var response = await client.GetAsync("/demo/unlock");
        var html = await response.Content.ReadAsStringAsync();
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("form-action 'self'", csp);
        Assert.DoesNotContain("script-src", csp);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("action=\"/demo/unlock\"", html);
        Assert.DoesNotContain("not accepted", html);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/demo/console.css")).StatusCode);
    }

    [Fact]
    public async Task The_right_key_sets_a_cookie_that_opens_the_pages_and_the_dev_routes()
    {
        using var client = Client(cookies: true);

        var unlocked = await client.PostAsync("/demo/unlock", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = Key }));
        var cookie = unlocked.Headers.GetValues("Set-Cookie").Single();

        Assert.Equal(HttpStatusCode.Redirect, unlocked.StatusCode);
        Assert.Equal("/demo", unlocked.Headers.Location!.OriginalString);
        Assert.StartsWith("voicereset_dev=", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Key, cookie);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/demo")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/demo/inbox")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dev/inbox/AB1234")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/demo/unlock")).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("test-dev-key-0123456789abcdeX")]
    [InlineData("test-dev-key")]
    public async Task A_wrong_key_sets_no_cookie_and_says_so(string presented)
    {
        using var client = Client(cookies: true);

        var refused = await client.PostAsync("/demo/unlock", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = presented }));

        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal("/demo/unlock?refused", refused.Headers.Location!.OriginalString);
        Assert.False(refused.Headers.Contains("Set-Cookie"));
        Assert.Contains("That key was not accepted.", await client.GetStringAsync("/demo/unlock?refused"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/dev/inbox/AB1234")).StatusCode);
    }

    [Fact]
    public async Task A_cookie_that_is_not_the_one_issued_opens_nothing()
    {
        using var client = Client();
        var request = new HttpRequestMessage(HttpMethod.Get, "/dev/accounts");
        request.Headers.Add("Cookie", "voicereset_dev=" + Key);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task The_reset_form_and_health_need_no_key()
    {
        using var client = Client();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/reset?token=not-a-real-token")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Redirect, (await client.GetAsync("/reset?token=not-a-real-token")).StatusCode);
    }

    [Fact]
    public async Task Every_route_the_inbox_script_reads_is_one_the_host_maps()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Add("x-dev-key", Key);
        var script = await client.GetStringAsync("/demo/inbox.js");
        var paths = ApiPathPattern().Matches(script).Select(match => match.Groups[1].Value).Distinct().ToList();

        Assert.True(paths.Count >= 4, "The pattern no longer finds the script's routes.");
        Assert.DoesNotContain("innerHTML", script);
        foreach (var template in paths)
        {
            var response = await client.GetAsync(TemplateHolePattern().Replace(template, "AB1234"));
            Assert.True(response.IsSuccessStatusCode, $"{template} answered {(int)response.StatusCode}");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short-key")]
    public void The_host_refuses_to_start_with_open_dev_routes_outside_development(string? key)
    {
        using var factory = Host("Production", key);

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Mocks:DevKey", failure.ToString());
    }

    [Fact]
    public async Task In_development_without_a_key_the_routes_are_open()
    {
        using var factory = Host("Development", null);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dev/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/demo")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/demo/unlock")).StatusCode);
    }

    private HttpClient Client(bool cookies = false) => Client(_factory, cookies);

    private static HttpClient Client(WebApplicationFactory<Program> factory, bool cookies = false) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = cookies,
            BaseAddress = new Uri("https://localhost"),
        });

    private WebApplicationFactory<Program> Host(string environment, string? key, bool openInbox = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(environment);
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Mocks:DevEndpoints", "true");
            host.UseSetting("Mocks:DevKey", key);
            host.UseSetting("Mocks:OpenInbox", openInbox ? "true" : "false");
            host.UseSetting("Store:Path", _dbPath);
        });

    // A route as the script writes it: a quoted or template string that starts with /dev/,
    // /demo/inbox/ or /healthz.
    [GeneratedRegex(@"['`](/(?:dev/[^'`\s]*|demo/inbox/[^'`\s]*|healthz))['`]")]
    private static partial Regex ApiPathPattern();

    [GeneratedRegex(@"\$\{[^}]+\}")]
    private static partial Regex TemplateHolePattern();
}
