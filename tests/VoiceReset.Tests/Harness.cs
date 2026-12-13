using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Tests;

/// <summary>
/// The recovery core on a real SQLite file, with the stand-in enterprise services playing the
/// part of systems that live outside the process and outlive it.
/// </summary>
internal sealed partial class Harness : IDisposable
{
    public const string Account = "AB1234";
    public const string LockedAccount = "CD5678";
    public const string GoodPassword = "correct-horse-battery-9";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"voicereset-test-{Guid.NewGuid():N}.db");

    public Harness(string[]? accounts = null)
    {
        var mocks = new MockOptions { ResetBaseUrl = "https://reset.test/reset" };
        mocks.Accounts = accounts ?? mocks.Accounts;
        Enterprise = new MockEnterprise(Options.Create(mocks), Time);
        (Orchestrator, Store) = StartProcess();
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    public MockEnterprise Enterprise { get; }

    public MockTicketService Tickets { get; } = new();

    public RecordingCallControl Calls { get; } = new();

    /// <summary>Stand in for a service that misbehaves. Set, then call <see cref="Restart"/>.</summary>
    public IIdentityIssuer? Issuer { get; set; }

    public IResetService? ResetService { get; set; }

    public ITicketService? TicketService { get; set; }

    public string DatabasePath => _dbPath;

    public RecoveryOptions Recovery { get; } = new()
    {
        MinStartResponse = TimeSpan.Zero,
        MinVerifyResponse = TimeSpan.Zero,
        ServiceTimeout = TimeSpan.FromSeconds(2),
        ServiceRetries = 1,
    };

    public RecoveryOrchestrator Orchestrator { get; private set; }

    public ISessionStore Store { get; private set; }

    /// <summary>A fresh process on the same database: what a restart leaves behind.</summary>
    public void Restart() => (Orchestrator, Store) = StartProcess();

    public Reconciler NewReconciler() =>
        new(Store, Orchestrator, Options.Create(Recovery), Time, NullLogger<Reconciler>.Instance);

    public async Task<string> NewCallAsync()
    {
        var session = await Orchestrator.BeginCallAsync("call-" + Guid.NewGuid().ToString("N"), default);
        await Orchestrator.AttachCallAsync(session.Id, "conn-" + session.Id, default);
        return session.Id;
    }

    public async Task<RecoverySession> SessionAsync(string sessionId) => (await Store.GetAsync(sessionId, default))!;

    public string CodeFor(string account) =>
        CodePattern().Match(Enterprise.ReadInbox(account).Last(m => m.Subject.Contains("code")).Body).Groups[1].Value;

    public string LinkTokenFor(string account) =>
        Enterprise.ReadInbox(account).Last(m => m.Subject.Contains("link")).Body.Split("token=")[1];

    /// <summary>A code of the right length that is not the real one.</summary>
    public string WrongCodeFor(string account, int variant = 1)
    {
        var real = int.Parse(CodeFor(account));
        return ((real + variant) % 1_000_000).ToString("D6");
    }

    public async Task<string> VerifiedCallAsync(string account = Account)
    {
        var id = await NewCallAsync();
        await Orchestrator.StartRecoveryAsync(id, account, default);
        await Orchestrator.SubmitCodeAsync(id, CodeFor(account), default);
        return id;
    }

    public async Task<string> CallAwaitingResetAsync(string account = Account)
    {
        var id = await VerifiedCallAsync(account);
        await Orchestrator.RequestResetLinkAsync(id, default);
        return id;
    }

    public Task<ResetSubmitResult> SubmitFormAsync(string account, string password = GoodPassword) =>
        Enterprise.CompleteAsync(LinkTokenFor(account), password, "form:" + Guid.NewGuid().ToString("N"), default);

    public void Dispose()
    {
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

    private (RecoveryOrchestrator, ISessionStore) StartProcess()
    {
        var store = new SqliteSessionStore(Options.Create(new StoreOptions { Path = _dbPath }));
        var orchestrator = new RecoveryOrchestrator(
            store, Issuer ?? Enterprise, ResetService ?? Enterprise, TicketService ?? Tickets, Calls, Options.Create(Recovery), Time, NullLogger<RecoveryOrchestrator>.Instance);
        return (orchestrator, store);
    }

    [GeneratedRegex(@"code is (\d{6})")]
    private static partial Regex CodePattern();
}

internal sealed class RecordingCallControl : ICallControl
{
    public List<string> HungUp { get; } = [];

    public Task HangUpAsync(string callConnectionId, CancellationToken ct)
    {
        lock (HungUp)
        {
            HungUp.Add(callConnectionId);
        }

        return Task.CompletedTask;
    }
}
