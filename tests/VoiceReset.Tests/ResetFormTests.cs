using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Tests;

/// <summary>The browser form over HTTP, on the real host with the stand-in services.</summary>
public sealed partial class ResetFormTests : IDisposable
{
    private const string Account = "AB1234";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-form-{Guid.NewGuid():N}.db");
    private readonly CapturingLoggerProvider _logs = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ResetFormTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Development");
            host.UseSetting("Mocks:Enabled", "true");
            host.UseSetting("Store:Path", _dbPath);
            host.UseSetting("Recovery:MinStartResponse", "00:00:00");
            host.UseSetting("Recovery:MinVerifyResponse", "00:00:00");

            // Everything the host is able to log is captured, with configuration turned up as far
            // as an operator could turn it, so the test does not pass on quiet defaults.
            host.UseSetting("Logging:LogLevel:Default", "Trace");
            host.UseSetting("Logging:LogLevel:Microsoft", "Trace");
            host.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Trace");
            host.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        });
        _client = _factory.CreateClient();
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
    public async Task The_page_is_never_cached_sends_no_referer_and_runs_no_foreign_script()
    {
        var response = await _client.GetAsync("/reset?token=abc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("form-action 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("name=\"token\" value=\"abc\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_token_is_html_encoded_into_the_page()
    {
        var page = await _client.GetStringAsync("/reset?token=" + Uri.EscapeDataString("\"><script>alert(1)</script>"));

        Assert.DoesNotContain("<script>alert(1)</script>", page);
    }

    [Fact]
    public async Task Submitting_completes_the_reset_at_the_backend_without_the_page_claiming_the_outcome()
    {
        var (recoveryId, token) = await IssueLinkAsync();
        const string password = "Tr0ub4dor-and-3-more";

        var page = await PostAsync(token, password);

        Assert.Contains("Return to your call", page);
        Assert.DoesNotContain(password, page);
        var status = await Reset.GetStatusAsync(recoveryId, default);
        Assert.Equal(ResetStatusKind.Completed, status.Kind);
        Assert.NotNull(status.ReceiptId);
    }

    [Fact]
    public async Task Neither_the_password_nor_the_link_token_reaches_any_log()
    {
        var (_, token) = await IssueLinkAsync();
        const string rejected = "sh0rt-Zq";
        const string accepted = "Zq7-unmistakable-passphrase";

        await _client.GetStringAsync("/reset?token=" + Uri.EscapeDataString(token));
        await PostAsync(token, rejected);
        await PostAsync(token, accepted);

        Assert.NotEmpty(_logs.Lines); // the capture is live
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(rejected) || line.Contains(accepted));
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(token));
    }

    [Fact]
    public async Task A_policy_rejection_shows_the_safe_reason_and_keeps_the_link_usable()
    {
        var (recoveryId, token) = await IssueLinkAsync();

        var page = await PostAsync(token, "short1");

        Assert.Contains("at least 12 characters", page);
        Assert.DoesNotContain("short1", page);
        Assert.Contains($"name=\"token\" value=\"{token}\"", page);
        Assert.Equal(ResetStatusKind.Pending, (await Reset.GetStatusAsync(recoveryId, default)).Kind);
    }

    [Fact]
    public async Task Mismatched_entries_never_reach_the_reset_backend()
    {
        var (recoveryId, token) = await IssueLinkAsync();

        var page = await PostAsync(token, "Tr0ub4dor-and-3-more", confirmation: "something-else-1234");

        Assert.Contains("do not match", page);
        var status = await Reset.GetStatusAsync(recoveryId, default);
        Assert.Equal(ResetStatusKind.Pending, status.Kind);
        Assert.Null(status.LastViolation);
    }

    [Fact]
    public async Task A_bad_or_spent_link_gets_one_generic_answer()
    {
        var (_, token) = await IssueLinkAsync();
        await PostAsync(token, "Tr0ub4dor-and-3-more");

        var spent = await PostAsync(token, "Another-passw0rd-entirely");
        var invented = await PostAsync("not-a-real-token", "Another-passw0rd-entirely");

        Assert.Contains("not valid or has expired", spent);
        Assert.Contains("not valid or has expired", invented);
    }

    [Fact]
    public async Task A_double_submission_of_the_same_form_is_one_reset()
    {
        var (_, token) = await IssueLinkAsync();
        var submissionId = SubmissionIdPattern().Match(await _client.GetStringAsync("/reset?token=" + token)).Groups[1].Value;

        var first = await PostAsync(token, "Tr0ub4dor-and-3-more", submissionId: submissionId);
        var second = await PostAsync(token, "Tr0ub4dor-and-3-more", submissionId: submissionId);

        Assert.Contains("was submitted", first);
        Assert.Contains("was submitted", second);
    }

    [Fact]
    public async Task Health_reports_the_build_commit()
    {
        var health = await _client.GetStringAsync("/healthz");

        Assert.Contains("\"status\":\"ok\"", health);
        Assert.Contains("\"commit\":", health);
    }

    private IResetService Reset => _factory.Services.GetRequiredService<IResetService>();

    private async Task<(string RecoveryId, string Token)> IssueLinkAsync()
    {
        var enterprise = _factory.Services.GetRequiredService<MockEnterprise>();
        var started = await enterprise.StartRecoveryAsync(Account, Guid.NewGuid().ToString(), default);
        var code = CodePattern().Match(enterprise.ReadInbox(Account).Last().Body).Groups[1].Value;
        await enterprise.SubmitCodeAsync(started.RecoveryId!, code, Guid.NewGuid().ToString(), default);
        await enterprise.RequestResetLinkAsync(started.RecoveryId!, Guid.NewGuid().ToString(), default);
        return (started.RecoveryId!, enterprise.ReadInbox(Account).Last().Body.Split("token=")[1]);
    }

    private async Task<string> PostAsync(string token, string password, string? confirmation = null, string? submissionId = null)
    {
        var response = await _client.PostAsync("/reset", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["submissionId"] = submissionId ?? Guid.NewGuid().ToString("N"),
            ["newPassword"] = password,
            ["confirmPassword"] = confirmation ?? password,
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [GeneratedRegex(@"code is (\d{6})")]
    private static partial Regex CodePattern();

    [GeneratedRegex("name=\"submissionId\" value=\"([0-9A-F]{32})\"")]
    private static partial Regex SubmissionIdPattern();

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capture(categoryName, Lines);

        public void Dispose()
        {
        }

        private sealed class Capture(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                // Scopes carry request details too, so they count as log output.
                lines.Enqueue($"{category} scope {state}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{category} {formatter(state, exception)} {exception}");
        }
    }
}
