using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>
/// Reading a call's transcript over HTTP on the real host as it runs when hosted: behind the dev
/// key, redacted, never cached, and absent wherever the dev routes or the setting are.
/// </summary>
public sealed class TranscriptEndpointTests : IDisposable
{
    private const string Key = "test-dev-key-0123456789abcdef";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-transcript-{Guid.NewGuid():N}.db");
    private readonly List<WebApplicationFactory<Program>> _hosts = [];

    public void Dispose()
    {
        _hosts.ForEach(host => host.Dispose());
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
    [InlineData("/dev/transcripts", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/calls/00000000000000000000000000000000/transcript", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/calls/00000000000000000000000000000000/transcript?format=text", HttpStatusCode.Unauthorized)]
    [InlineData("/demo/transcripts", HttpStatusCode.Redirect)]
    [InlineData("/demo/transcripts/00000000000000000000000000000000", HttpStatusCode.Redirect)]
    public async Task No_transcript_route_answers_without_the_key(string path, HttpStatusCode refusal)
    {
        var host = Host();
        using var client = Client(host, withKey: false);
        var wrong = new HttpRequestMessage(HttpMethod.Get, path);
        wrong.Headers.Add("x-dev-key", Key + "x");

        Assert.Equal(refusal, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(refusal, (await client.SendAsync(wrong)).StatusCode);
    }

    [Fact]
    public async Task A_calls_transcript_is_read_redacted_as_json_and_as_text_and_is_not_cached()
    {
        var host = Host();
        using var client = Client(host);
        var sessionId = await NewCallAsync(client);
        var transcript = host.Services.GetRequiredService<CallTranscript>();
        transcript.AgentSaid(sessionId, "Please read the code.");
        transcript.CallerSaid(sessionId, null, "it is 4 2 7 1 9 3", linkSent: false);
        transcript.Note(sessionId, "submit_verification_code: verified");

        var json = await client.GetAsync($"/dev/calls/{sessionId}/transcript");
        var body = await json.Content.ReadFromJsonAsync<JsonElement>();
        var text = await client.GetAsync($"/dev/calls/{sessionId}/transcript?format=text");
        var plain = await text.Content.ReadAsStringAsync();

        Assert.Equal("no-store", json.Headers.CacheControl?.ToString());
        Assert.Equal("no-store", text.Headers.CacheControl?.ToString());
        Assert.Equal(sessionId, body.GetProperty("sessionId").GetString());
        Assert.Contains("redact", body.GetProperty("redaction").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ["agent|Please read the code.", "caller|it is [redacted]", "service|submit_verification_code: verified"],
            body.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("speaker").GetString() + "|" + line.GetProperty("text").GetString()));
        Assert.Equal("text/plain", text.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Caller", plain);
        Assert.Contains("it is [redacted]", plain);
        Assert.DoesNotContain("4 2 7", plain);

        var calls = await client.GetFromJsonAsync<JsonElement>("/dev/transcripts");
        var listed = Assert.Single(calls.GetProperty("calls").EnumerateArray());
        Assert.Equal(sessionId, listed.GetProperty("sessionId").GetString());
        Assert.Equal(3, listed.GetProperty("lines").GetInt32());
        Assert.False(listed.GetProperty("ended").GetBoolean());
        Assert.EndsWith("_" + sessionId[^6..] + ".txt", listed.GetProperty("file").GetString());
        Assert.DoesNotContain(sessionId, plain);
    }

    [Fact]
    public async Task The_page_lists_the_calls_and_shows_one_with_what_was_said_as_text_not_markup()
    {
        var host = Host();
        using var client = Client(host);
        var sessionId = await NewCallAsync(client);
        host.Services.GetRequiredService<CallTranscript>().AgentSaid(sessionId, "Tom & Jerry said <b>hello</b>");

        var reference = Reference(host, sessionId);
        var list = await client.GetAsync("/demo/transcripts");
        var page = await client.GetAsync($"/demo/transcripts/{reference}");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Contains($"/demo/transcripts/{reference}", await list.Content.ReadAsStringAsync());
        Assert.Contains("Tom &amp; Jerry said &lt;b&gt;hello&lt;/b&gt;", html);
        Assert.DoesNotContain("<b>hello</b>", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("script-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());
        Assert.Equal("no-store", list.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Opened_by_setting_a_finished_calls_transcript_is_read_without_the_key_and_never_names_its_session()
    {
        var host = Host(openTranscripts: true);
        using var owner = Client(host);
        using var anyone = Client(host, withKey: false);
        var sessionId = await NewCallAsync(owner);
        var transcript = host.Services.GetRequiredService<CallTranscript>();
        transcript.AgentSaid(sessionId, "Please read the code.");
        transcript.CallerSaid(sessionId, null, "it is 4 2 7 1 9 3", linkSent: false);
        transcript.CallEnded(sessionId, "hang-up due");
        var reference = Reference(host, sessionId);

        var list = await anyone.GetStringAsync("/demo/transcripts");
        var page = await anyone.GetAsync($"/demo/transcripts/{reference}");
        var html = await page.Content.ReadAsStringAsync();
        var text = await anyone.GetAsync($"/demo/transcripts/{reference}?format=text");
        var plain = await text.Content.ReadAsStringAsync();

        Assert.Contains($"/demo/transcripts/{reference}", list);
        Assert.Contains("it is [redacted]", html);
        Assert.Contains("it is [redacted]", plain);
        Assert.Equal("text/plain", text.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", page.Headers.CacheControl?.ToString());
        Assert.Equal("no-store", text.Headers.CacheControl?.ToString());
        Assert.All([list, html, plain], body => Assert.DoesNotContain(sessionId, body));
        Assert.All([list, html], body => Assert.DoesNotContain("/dev/", body));
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync($"/demo/transcripts/{sessionId}")).StatusCode);
    }

    /// <summary>A line is sometimes withheld only once the next thing happens, so a call still going is not shown to everyone.</summary>
    [Fact]
    public async Task Opened_by_setting_a_call_still_going_is_shown_only_with_the_key()
    {
        var host = Host(openTranscripts: true);
        using var owner = Client(host);
        using var anyone = Client(host, withKey: false);
        var sessionId = await NewCallAsync(owner);
        host.Services.GetRequiredService<CallTranscript>().AgentSaid(sessionId, "Please read the code.");
        var path = $"/demo/transcripts/{Reference(host, sessionId)}";

        Assert.DoesNotContain(path, await anyone.GetStringAsync("/demo/transcripts"));
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync(path)).StatusCode);
        Assert.Contains(path, await owner.GetStringAsync("/demo/transcripts"));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData("/demo", HttpStatusCode.Redirect)]
    [InlineData("/demo/console.js", HttpStatusCode.Redirect)]
    [InlineData("/demo/inbox", HttpStatusCode.Redirect)]
    [InlineData("/demo/inbox/AB1234/messages", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/transcripts", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/tickets", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/accounts", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/calls/00000000000000000000000000000000", HttpStatusCode.Unauthorized)]
    [InlineData("/dev/calls/00000000000000000000000000000000/transcript", HttpStatusCode.Unauthorized)]
    public async Task Opening_the_transcripts_opens_nothing_else(string path, HttpStatusCode refusal)
    {
        using var anyone = Client(Host(openTranscripts: true), withKey: false);

        Assert.Equal(refusal, (await anyone.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anyone.GetAsync("/demo/transcripts")).StatusCode);
    }

    [Fact]
    public async Task A_call_that_does_not_exist_has_no_transcript()
    {
        using var client = Client(Host());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/dev/calls/00000000000000000000000000000000/transcript")).StatusCode);
    }

    [Fact]
    public async Task With_the_setting_off_nothing_is_kept_and_the_routes_are_absent()
    {
        var host = Host(transcript: false);
        using var client = Client(host);
        var sessionId = await NewCallAsync(client);

        Assert.Null(host.Services.GetService<CallTranscript>());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/dev/transcripts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/dev/calls/{sessionId}/transcript")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/demo/transcripts")).StatusCode);
    }

    [Fact]
    public void Without_the_dev_routes_nothing_is_kept()
    {
        var host = Host(devRoutes: false);

        Assert.Null(host.Services.GetService<CallTranscript>());
    }

    /// <summary>What a page calls a call: its start and the end of its id, as its file is named.</summary>
    private static string Reference(WebApplicationFactory<Program> host, string sessionId) =>
        Path.GetFileNameWithoutExtension(host.Services.GetRequiredService<CallTranscript>().Recent().Single(call => call.SessionId == sessionId).File);

    private static async Task<string> NewCallAsync(HttpClient client)
    {
        var call = await client.PostAsync("/dev/calls", null);
        return (await call.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!;
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, bool withKey = true)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        if (withKey)
        {
            client.DefaultRequestHeaders.Add("x-dev-key", Key);
        }

        return client;
    }

    private WebApplicationFactory<Program> Host(bool transcript = true, bool devRoutes = true, bool openTranscripts = false)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Production");
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Mocks:DevEndpoints", devRoutes ? "true" : "false");
            host.UseSetting("Mocks:DevKey", Key);
            host.UseSetting("Voice:Transcript", transcript ? "true" : "false");
            host.UseSetting("Mocks:OpenTranscripts", openTranscripts ? "true" : "false");
            host.UseSetting("Store:Path", _dbPath);
        });
        _hosts.Add(factory);
        return factory;
    }
}
