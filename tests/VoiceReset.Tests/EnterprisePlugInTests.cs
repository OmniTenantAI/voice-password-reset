using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Http;
using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Tests;

/// <summary>
/// The real host with the enterprise services plugged in by configuration alone: the same state
/// machine and the same form, talking to three remote services through the HTTP adapters.
/// </summary>
public sealed partial class EnterprisePlugInTests : IDisposable
{
    private const string DevKey = "test-dev-key-0123456789abcdef";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-plug-{Guid.NewGuid():N}.db");
    private readonly FakeEnterprise _remote = new();
    private readonly LogCapture _logs = new();
    private readonly List<IDisposable> _hosts = [];

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            host.Dispose();
        }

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
    public async Task A_whole_recovery_runs_through_the_adapters_to_a_receipt_and_one_ticket()
    {
        var host = Host(AllThree());
        using var browser = host.CreateClient();
        var orchestrator = host.Services.GetRequiredService<RecoveryOrchestrator>();
        const string rejected = "sh0rt-Zq";
        const string accepted = "Zq7-unmistakable-passphrase";

        var session = await orchestrator.BeginCallAsync("call-" + Guid.NewGuid().ToString("N"), default);
        var sent = await orchestrator.StartRecoveryAsync(session.Id, "CD5678", default);
        var code = CodePattern().Match(_remote.Enterprise.ReadInbox("CD5678").Last().Body).Groups[1].Value;
        var verified = await orchestrator.SubmitCodeAsync(session.Id, code, default);
        var link = await orchestrator.RequestResetLinkAsync(session.Id, default);
        var token = _remote.Enterprise.ReadInbox("CD5678").Last().Body.Split("token=")[1];

        var waiting = await orchestrator.CheckResetStatusAsync(session.Id, default);
        var rejectedPage = await PostFormAsync(browser, token, rejected);
        var afterRejection = await orchestrator.CheckResetStatusAsync(session.Id, default);
        var acceptedPage = await PostFormAsync(browser, token, accepted);
        var done = await orchestrator.CheckResetStatusAsync(session.Id, default);

        Assert.Equal(
            ["code_sent", "verified", "link_sent", "reset_pending", "policy_rejected", "reset_confirmed"],
            new[] { sent.Status, verified.Status, link.Status, waiting.Status, afterRejection.Status, done.Status });
        Assert.Contains("That password was not accepted", rejectedPage);
        Assert.Contains("Return to your call", acceptedPage);
        Assert.Contains("the account is unlocked", done.Guidance);

        // One truthful ticket, recorded at the remote ticket service with the remote receipt.
        var ticket = Assert.Single(_remote.Tickets.Tickets);
        Assert.Equal(TicketOutcome.Resolved, ticket.Ticket.Outcome);
        Assert.StartsWith("rcpt-", ticket.Ticket.ReceiptId);
        Assert.Contains(ticket.Reference, done.Guidance);

        // Each service saw only its own credential, and every mutating call carried a key.
        Assert.All(_remote.Requests.Where(r => r.Url.Host == "identity.test"), r => Assert.Equal(FakeEnterprise.IdentityKey, r.Headers["x-api-key"]));
        Assert.All(_remote.Requests.Where(r => r.Url.Host == "reset-backend.test"), r => Assert.Equal(FakeEnterprise.ResetKey, r.Headers["Authorization"]));
        Assert.All(_remote.Requests.Where(r => r.Url.Host == "tickets.test"), r => Assert.Equal(FakeEnterprise.TicketsKey, r.Headers["x-api-key"]));
        Assert.All(_remote.Requests.Where(r => r.Url.Host != "reset-backend.test"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
        Assert.All(_remote.Requests.Where(r => r.Method == HttpMethod.Post), r => Assert.True(r.Headers.ContainsKey("Idempotency-Key")));

        // The password went to the reset backend and nowhere else; no URL carried it, the token or the code.
        Assert.All(_remote.Requests.Where(r => r.Body.Contains(accepted) || r.Body.Contains(rejected)), r => Assert.Equal("/resets/complete", r.Url.AbsolutePath));
        Assert.DoesNotContain(_remote.Requests, r => r.Url.AbsoluteUri.Contains(token) || r.Url.AbsoluteUri.Contains(code) || r.Url.AbsoluteUri.Contains(accepted));

        // Nothing secret was logged, with every logger turned all the way up.
        Assert.NotEmpty(_logs.Lines);
        foreach (var secret in new[] { accepted, rejected, token, FakeEnterprise.IdentityKey, FakeEnterprise.ResetKey, FakeEnterprise.TicketsKey })
        {
            Assert.DoesNotContain(_logs.Lines, line => line.Contains(secret));
        }
    }

    [Fact]
    public async Task An_unknown_account_gets_the_same_answer_through_the_adapters_and_no_ticket_names_it()
    {
        var host = Host(AllThree());
        var orchestrator = host.Services.GetRequiredService<RecoveryOrchestrator>();

        var session = await orchestrator.BeginCallAsync("call-" + Guid.NewGuid().ToString("N"), default);
        var sent = await orchestrator.StartRecoveryAsync(session.Id, "ZZ9999", default);
        var wrong = await orchestrator.SubmitCodeAsync(session.Id, "123456", default);

        Assert.Equal("code_sent", sent.Status);
        Assert.Equal("wrong_code", wrong.Status);
        Assert.Empty(_remote.Enterprise.ReadInbox("ZZ9999"));
        Assert.DoesNotContain(_remote.Requests, r => r.Url.AbsolutePath.EndsWith("/verify", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_remote_service_that_stops_answering_is_never_reported_as_success()
    {
        var host = Host(AllThree());
        var orchestrator = host.Services.GetRequiredService<RecoveryOrchestrator>();
        var session = await orchestrator.BeginCallAsync("call-" + Guid.NewGuid().ToString("N"), default);
        await orchestrator.StartRecoveryAsync(session.Id, "AB1234", default);
        var code = CodePattern().Match(_remote.Enterprise.ReadInbox("AB1234").Last().Body).Groups[1].Value;
        await orchestrator.SubmitCodeAsync(session.Id, code, default);
        await orchestrator.RequestResetLinkAsync(session.Id, default);

        _remote.Enterprise.Fault = _ => throw new HttpRequestException("down");
        var status = await orchestrator.CheckResetStatusAsync(session.Id, default);

        Assert.Equal("status_unknown", status.Status);
        Assert.Empty(_remote.Tickets.Tickets);
    }

    [Fact]
    public async Task With_real_services_the_dev_routes_and_demo_pages_do_not_exist_and_no_inbox_is_held()
    {
        var settings = AllThree();
        settings["Mocks:Enabled"] = "true";
        settings["Mocks:DevEndpoints"] = "true";
        settings["Mocks:DevKey"] = DevKey;
        var host = Host(settings, "Production");
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });

        foreach (var path in new[] { "/dev/accounts", "/dev/inbox/AB1234", "/dev/tickets", "/demo", "/demo/inbox", "/demo/unlock" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("x-dev-key", DevKey);
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request)).StatusCode);
        }

        Assert.Null(host.Services.GetService<MockEnterprise>());
        Assert.Null(host.Services.GetService<MockTicketService>());
        Assert.IsType<HttpIdentityIssuer>(host.Services.GetRequiredService<IIdentityIssuer>());
        Assert.IsType<HttpResetService>(host.Services.GetRequiredService<IResetService>());
        Assert.IsType<HttpTicketService>(host.Services.GetRequiredService<ITicketService>());
        var health = await client.GetStringAsync("/healthz");
        Assert.Contains("\"standInServices\":false", health);
        Assert.Contains("\"services\":{\"recovery\":\"http\",\"tickets\":\"http\"}", health);
    }

    [Fact]
    public async Task The_ticket_service_alone_can_be_real_while_recovery_stays_a_stand_in()
    {
        var host = Host(new()
        {
            ["Mocks:Enabled"] = "true",
            ["Mocks:DevEndpoints"] = "true",
            ["Enterprise:Tickets:BaseUrl"] = FakeEnterprise.TicketsUrl,
            ["Enterprise:Tickets:AuthHeader"] = "x-api-key",
            ["Enterprise:Tickets:AuthValue"] = FakeEnterprise.TicketsKey,
        });
        using var client = host.CreateClient();
        var orchestrator = host.Services.GetRequiredService<RecoveryOrchestrator>();

        var session = await orchestrator.BeginCallAsync("call-" + Guid.NewGuid().ToString("N"), default);
        var escalated = await orchestrator.EscalateAsync(session.Id, "browser_inaccessible", default);

        Assert.Equal("escalated", escalated.Status);
        Assert.Equal(TicketOutcome.Escalated, Assert.Single(_remote.Tickets.Tickets).Ticket.Outcome);
        Assert.Contains("\"services\":{\"recovery\":\"stand-in\",\"tickets\":\"http\"}", await client.GetStringAsync("/healthz"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/dev/accounts")).StatusCode);
    }

    [Fact]
    public async Task The_form_reads_the_token_from_the_parameter_the_issuer_uses()
    {
        var settings = AllThree();
        settings["Enterprise:LinkTokenParameter"] = "rt";
        var host = Host(settings);
        using var client = host.CreateClient();

        var named = await client.GetStringAsync("/reset?rt=abc123");
        var defaultName = await client.GetStringAsync("/reset?token=abc123");

        Assert.Contains("name=\"token\" value=\"abc123\"", named);
        Assert.Contains(".get('rt')", named);
        Assert.Contains("name=\"token\" value=\"\"", defaultName);
    }

    [Theory]
    [InlineData("nothing", "Mocks:Enabled=true")]
    [InlineData("identity-only", "go together")]
    [InlineData("no-tickets", "No service is configured for Tickets")]
    [InlineData("plain-http", "Enterprise:Reset:BaseUrl must be https")]
    [InlineData("credentials-in-url", "Enterprise:Identity:BaseUrl must not carry credentials")]
    [InlineData("query-in-url", "Enterprise:Tickets:BaseUrl must not carry credentials")]
    [InlineData("not-a-url", "Enterprise:Tickets:BaseUrl is not an absolute http or https URL")]
    [InlineData("bad-parameter", "Enterprise:LinkTokenParameter")]
    public void The_host_refuses_to_start_on_a_configuration_it_cannot_run_safely(string @case, string expected)
    {
        var settings = AllThree();
        switch (@case)
        {
            case "nothing":
                settings = [];
                break;
            case "identity-only":
                settings.Remove("Enterprise:Reset:BaseUrl");
                break;
            case "no-tickets":
                settings.Remove("Enterprise:Tickets:BaseUrl");
                break;
            case "plain-http":
                settings["Enterprise:Reset:BaseUrl"] = "http://reset-backend.test";
                break;
            case "credentials-in-url":
                settings["Enterprise:Identity:BaseUrl"] = "https://svc:url-secret-55@identity.test/api";
                break;
            case "query-in-url":
                settings["Enterprise:Tickets:BaseUrl"] = "https://tickets.test/v1?key=url-secret-55";
                break;
            case "not-a-url":
                settings["Enterprise:Tickets:BaseUrl"] = "tickets";
                break;
            case "bad-parameter":
                settings["Enterprise:LinkTokenParameter"] = "t');alert(1)//";
                break;
        }

        var host = Host(settings);

        var failure = Assert.ThrowsAny<Exception>(() => host.CreateClient()).ToString();

        Assert.Contains(expected, failure);
        Assert.DoesNotContain("url-secret-55", failure);
    }

    [Fact]
    public async Task Plain_http_is_allowed_to_this_machine_and_elsewhere_only_when_asked_for()
    {
        var loopback = AllThree();
        loopback["Enterprise:Reset:BaseUrl"] = "http://localhost:5999";
        var isolated = AllThree();
        isolated["Enterprise:Reset:BaseUrl"] = "http://reset-backend.test";
        isolated["Enterprise:AllowInsecureHttp"] = "true";

        using var first = Host(loopback).CreateClient();
        using var second = Host(isolated).CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/healthz")).StatusCode);
    }

    private static Dictionary<string, string?> AllThree() => new()
    {
        ["Enterprise:Identity:BaseUrl"] = FakeEnterprise.IdentityUrl,
        ["Enterprise:Identity:AuthHeader"] = "x-api-key",
        ["Enterprise:Identity:AuthValue"] = FakeEnterprise.IdentityKey,
        ["Enterprise:Reset:BaseUrl"] = FakeEnterprise.ResetUrl,
        ["Enterprise:Reset:AuthValue"] = FakeEnterprise.ResetKey,
        ["Enterprise:Tickets:BaseUrl"] = FakeEnterprise.TicketsUrl,
        ["Enterprise:Tickets:AuthHeader"] = "x-api-key",
        ["Enterprise:Tickets:AuthValue"] = FakeEnterprise.TicketsKey,
    };

    private WebApplicationFactory<Program> Host(Dictionary<string, string?> settings, string environment = "Development")
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(environment);
            host.UseSetting("Mocks:Enabled", "false");
            host.UseSetting("Store:Path", _dbPath);
            host.UseSetting("Recovery:MinStartResponse", "00:00:00");
            host.UseSetting("Recovery:MinVerifyResponse", "00:00:00");
            host.UseSetting("Logging:LogLevel:Default", "Trace");
            host.UseSetting("Logging:LogLevel:Microsoft", "Trace");
            host.UseSetting("Logging:LogLevel:System", "Trace");
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }

            host.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));

            // The three remote services answer in place of the network.
            host.ConfigureTestServices(services =>
                services.AddHttpClient(EnterpriseModule.ClientName).ConfigurePrimaryHttpMessageHandler(() => _remote));
        });
        _hosts.Add(factory);
        return factory;
    }

    private static async Task<string> PostFormAsync(HttpClient browser, string token, string password)
    {
        var response = await browser.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["submissionId"] = Guid.NewGuid().ToString("N"),
            ["newPassword"] = password,
            ["confirmPassword"] = password,
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [GeneratedRegex(@"code is (\d{6})")]
    private static partial Regex CodePattern();
}
