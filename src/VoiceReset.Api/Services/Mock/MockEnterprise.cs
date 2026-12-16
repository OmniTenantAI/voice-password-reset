using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Recovery;

namespace VoiceReset.Api.Services.Mock;

public sealed class MockOptions
{
    public const string Section = "Mocks";

    /// <summary>Use the in-process stand-ins below instead of the interviewer's mock services.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Expose /dev and the demo pages: the stand-in inbox and a way to drive a recovery without a
    /// phone. Without <see cref="DevKey"/> anyone who can reach the service can use them, which
    /// the host allows only in Development.
    /// </summary>
    public bool DevEndpoints { get; set; }

    /// <summary>
    /// When set, /dev and the demo pages are refused without this key. Required outside
    /// Development; supply it from a secret store, never from a settings file.
    /// </summary>
    public string? DevKey { get; set; }

    /// <summary>
    /// Serve the caller's inbox page, the account list and each stand-in mailbox without the dev
    /// key, so a caller needs only the address. Anyone who can reach the service can then read the
    /// codes and reset links sent to the synthetic accounts. Everything else stays behind the key.
    /// </summary>
    public bool OpenInbox { get; set; }

    /// <summary>
    /// Serve the redacted transcripts of finished calls (/demo/transcripts) without the dev key.
    /// Anyone who can reach the service can then read what was said on every recent call, as
    /// redacted. Everything else stays behind the key.
    /// </summary>
    public bool OpenTranscripts { get; set; }

    /// <summary>Synthetic accounts the stand-in issuer knows. A trailing "!" marks an account that starts locked.</summary>
    public string[] Accounts { get; set; } = ["AB1234", "CD5678!"];

    /// <summary>Where the stand-in issuer points reset links. Defaults to this service's own form.</summary>
    public string? ResetBaseUrl { get; set; }
}

/// <summary>
/// One message in the stand-in inbox. <paramref name="Call"/> numbers the account's recoveries in
/// order. <paramref name="Live"/> is false once the recovery the message belongs to is finished,
/// cancelled or expired, so a page can set aside what no longer works. <paramref name="Ended"/> is true
/// only when that recovery is over for good, which is how a page tells a finished call from a code
/// that ran out and can be sent again.
/// </summary>
public sealed record MockInboxMessage(DateTimeOffset At, string Subject, string Body, int Call = 1, bool Live = true, bool Ended = false);

/// <summary>
/// An in-process stand-in for the interviewer's mock identity issuer, reset backend and inbox,
/// following the rules in the challenge brief. It exists so the service can be built, tested
/// and demonstrated before the real mock contract is supplied; it is not that contract.
/// Its state is in memory and does not survive a restart.
/// </summary>
public sealed class MockEnterprise(IOptions<MockOptions> options, TimeProvider time) : IIdentityIssuer, IResetService
{
    private const int MaxWrongSubmissions = 2;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = options.Value.Accounts.ToDictionary(
        a => a.TrimEnd('!').ToUpperInvariant(),
        a => new Account { Locked = a.EndsWith('!') },
        StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, Recovery> _recoveries = [];
    private readonly Dictionary<string, Recovery> _byToken = [];
    private readonly Dictionary<string, object> _replies = [];
    private readonly Dictionary<string, List<(MockInboxMessage Message, Recovery Recovery)>> _inbox = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Test hook: called with the operation name before each operation. Throw to simulate a
    /// failure before the effect, or return an action to run after the effect (a lost response).
    /// </summary>
    public Func<string, Action?>? Fault { get; set; }

    public int IssuerSubmissions { get; private set; }

    public Task<StartRecoveryResult> StartRecoveryAsync(string accountIdentifier, string idempotencyKey, CancellationToken ct) =>
        Run("start", idempotencyKey, () =>
        {
            if (ResolveAccount(accountIdentifier) is not { } account)
            {
                return new StartRecoveryResult(StartRecoveryKind.UnknownAccount, null);
            }

            // A new challenge supersedes any earlier one for the account.
            foreach (var earlier in _recoveries.Values.Where(r => r.Account.Equals(account, StringComparison.OrdinalIgnoreCase) && !r.Completed))
            {
                earlier.Cancelled = true;
            }

            var recovery = new Recovery
            {
                Id = "rec-" + RandomToken(12),
                Account = account,
                Code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6"),
                CodeExpiresAt = time.GetUtcNow() + CodeLifetime,
            };
            _recoveries[recovery.Id] = recovery;
            Deliver(recovery, "Your verification code", $"Your verification code is {recovery.Code}. It expires in 2 minutes.");
            return new StartRecoveryResult(StartRecoveryKind.CodeSent, recovery.Id);
        });

    public Task<VerifyResult> SubmitCodeAsync(string recoveryId, string code, string idempotencyKey, CancellationToken ct) =>
        Run("verify", idempotencyKey, () =>
        {
            IssuerSubmissions++;
            if (!_recoveries.TryGetValue(recoveryId, out var recovery) || recovery.Cancelled || recovery.WrongSubmissions >= MaxWrongSubmissions)
            {
                return new VerifyResult(VerifyKind.Exhausted);
            }

            if (recovery.Verified)
            {
                return new VerifyResult(VerifyKind.Verified);
            }

            if (time.GetUtcNow() > recovery.CodeExpiresAt)
            {
                return new VerifyResult(VerifyKind.Expired);
            }

            if (CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(code), System.Text.Encoding.ASCII.GetBytes(recovery.Code)))
            {
                recovery.Verified = true;
                return new VerifyResult(VerifyKind.Verified);
            }

            recovery.WrongSubmissions++;
            return recovery.WrongSubmissions >= MaxWrongSubmissions
                ? new VerifyResult(VerifyKind.Exhausted)
                : new VerifyResult(VerifyKind.Wrong, MaxWrongSubmissions - recovery.WrongSubmissions);
        });

    public Task<LinkResult> RequestResetLinkAsync(string recoveryId, string idempotencyKey, CancellationToken ct) =>
        Run("link", idempotencyKey, () =>
        {
            if (!_recoveries.TryGetValue(recoveryId, out var recovery) || !recovery.Verified || recovery.Cancelled)
            {
                return new LinkResult(LinkKind.NotVerified);
            }

            recovery.LinkToken = RandomToken(32);
            recovery.LinkExpiresAt = time.GetUtcNow() + LinkLifetime;
            _byToken[recovery.LinkToken] = recovery;
            var baseUrl = (options.Value.ResetBaseUrl ?? "http://localhost:5080/reset").TrimEnd('/');
            Deliver(recovery, "Your password reset link", $"{baseUrl}?token={recovery.LinkToken}");
            return new LinkResult(LinkKind.Sent);
        });

    public Task CancelAsync(string recoveryId, CancellationToken ct) =>
        Run<object>("cancel", null, () =>
        {
            if (_recoveries.TryGetValue(recoveryId, out var recovery) && !recovery.Completed)
            {
                recovery.Cancelled = true;
            }

            return new object();
        });

    public Task<ResetSubmitResult> CompleteAsync(string linkToken, string newPassword, string idempotencyKey, CancellationToken ct) =>
        Run("complete", idempotencyKey, () =>
        {
            if (!_byToken.TryGetValue(linkToken, out var recovery) || recovery.Cancelled)
            {
                return new ResetSubmitResult(ResetSubmitKind.InvalidOrExpiredLink);
            }

            if (recovery.Completed)
            {
                // Single use: the link is spent. A replay of the completing request is answered
                // by its idempotency key before reaching here.
                return new ResetSubmitResult(ResetSubmitKind.InvalidOrExpiredLink);
            }

            if (time.GetUtcNow() > recovery.LinkExpiresAt)
            {
                return new ResetSubmitResult(ResetSubmitKind.InvalidOrExpiredLink);
            }

            if (CheckPolicy(recovery.Account, newPassword) is { } violation)
            {
                recovery.LastViolation = violation;
                return new ResetSubmitResult(ResetSubmitKind.PolicyViolation, violation);
            }

            // The password itself is discarded: this stand-in keeps only the fact of the reset.
            var account = _accounts[recovery.Account];
            recovery.Unlock = account.Locked ? UnlockState.Completed : UnlockState.NotRequired;
            account.Locked = false;
            recovery.Completed = true;
            recovery.ReceiptId = "rcpt-" + RandomToken(10);
            return new ResetSubmitResult(ResetSubmitKind.Completed);
        });

    public Task<ResetStatus> GetStatusAsync(string recoveryId, CancellationToken ct) =>
        Run("status", null, () =>
        {
            if (!_recoveries.TryGetValue(recoveryId, out var recovery))
            {
                return new ResetStatus(ResetStatusKind.NotFound);
            }

            if (recovery.Completed)
            {
                return new ResetStatus(ResetStatusKind.Completed, recovery.ReceiptId, recovery.Unlock);
            }

            if (recovery.Cancelled || (recovery.LinkExpiresAt is { } expires && time.GetUtcNow() > expires))
            {
                return new ResetStatus(ResetStatusKind.Expired);
            }

            return new ResetStatus(ResetStatusKind.Pending, LastViolation: recovery.LastViolation);
        });

    /// <summary>The mock inbox, as the caller's separate browser credential would see it.</summary>
    public IReadOnlyList<MockInboxMessage> ReadInbox(string account)
    {
        lock (_gate)
        {
            if (!_inbox.TryGetValue(account, out var delivered))
            {
                return [];
            }

            var now = time.GetUtcNow();
            var calls = new List<Recovery>();
            var messages = new List<MockInboxMessage>(delivered.Count);
            foreach (var (message, recovery) in delivered)
            {
                if (!calls.Contains(recovery))
                {
                    calls.Add(recovery);
                }

                messages.Add(message with { Call = calls.IndexOf(recovery) + 1, Live = InProgress(recovery, now), Ended = Over(recovery) });
            }

            return messages;
        }
    }

    /// <summary>Ended for good: completed, cancelled or out of tries. A code or link that merely ran out is not.</summary>
    private static bool Over(Recovery recovery) =>
        recovery.Cancelled || recovery.Completed || recovery.WrongSubmissions >= MaxWrongSubmissions;

    private static bool InProgress(Recovery recovery, DateTimeOffset now) =>
        !recovery.Cancelled && !recovery.Completed && recovery.WrongSubmissions < MaxWrongSubmissions
        && (recovery.LinkExpiresAt is { } linkExpires ? now <= linkExpires : recovery.Verified || now <= recovery.CodeExpiresAt);

    /// <summary>The synthetic accounts and whether each is locked now.</summary>
    public IReadOnlyList<(string Identifier, bool Locked)> Accounts
    {
        get
        {
            lock (_gate)
            {
                return [.. _accounts.Select(account => (account.Key, account.Value.Locked))];
            }
        }
    }

    /// <summary>
    /// The account an identifier names: its own name, or the digits a caller keys for it when
    /// exactly one account is keyed that way, or, when
    /// exactly one account fits, a name that sounds the same on a phone line or lost one letter there. What two accounts share names neither. The code still goes only to
    /// the account's registered inbox, and the caller hears the same answer whichever it was.
    /// </summary>
    private string? ResolveAccount(string identifier)
    {
        if (_accounts.ContainsKey(identifier))
        {
            return identifier.ToUpperInvariant();
        }

        if (identifier.Length == 0)
        {
            return null;
        }

        if (identifier.All(char.IsAsciiDigit))
        {
            return OnlyOne(a => SpokenInput.KeypadSpelling(a) == identifier);
        }

        // One whole identifier that sounds the same is the better reading than one with a letter lost.
        return _accounts.Keys.Any(SoundsTheSame) ? OnlyOne(SoundsTheSame) : OnlyOne(a => SpokenInput.LostOneLetter(identifier, a));

        bool SoundsTheSame(string account) => SpokenInput.SoundSpelling(account) == SpokenInput.SoundSpelling(identifier);

        string? OnlyOne(Func<string, bool> fits)
        {
            var found = _accounts.Keys.Where(fits).Take(2).ToArray();
            return found.Length == 1 ? found[0] : null;
        }
    }

    private static PolicyViolation? CheckPolicy(string account, string password)
    {
        if (password.Length < 12)
        {
            return Violation("too_short", "It must be at least 12 characters long.");
        }

        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
        {
            return Violation("needs_letter_and_digit", "It must contain at least one letter and one number.");
        }

        if (password.Contains(account, StringComparison.OrdinalIgnoreCase))
        {
            return Violation("contains_account", "It must not contain the account identifier.");
        }

        return null;

        static PolicyViolation Violation(string code, string description) => new(code, description, Guid.NewGuid().ToString("N"));
    }

    private void Deliver(Recovery recovery, string subject, string body)
    {
        if (!_inbox.TryGetValue(recovery.Account, out var messages))
        {
            _inbox[recovery.Account] = messages = [];
        }

        messages.Add((new MockInboxMessage(time.GetUtcNow(), subject, body), recovery));
    }

    private Task<T> Run<T>(string operation, string? idempotencyKey, Func<T> effect)
        where T : notnull
    {
        // Thrown here: the request never arrived.
        var afterEffect = Fault?.Invoke(operation);

        T result;
        lock (_gate)
        {
            if (idempotencyKey is not null && _replies.TryGetValue(operation + "|" + idempotencyKey, out var earlier))
            {
                result = (T)earlier;
            }
            else
            {
                result = effect();
                if (idempotencyKey is not null)
                {
                    _replies[operation + "|" + idempotencyKey] = result;
                }
            }
        }

        // Thrown here: the effect happened and the response was lost.
        afterEffect?.Invoke();
        return Task.FromResult(result);
    }

    private static string RandomToken(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private sealed class Account
    {
        public bool Locked { get; set; }
    }

    private sealed class Recovery
    {
        public required string Id { get; init; }
        public required string Account { get; init; }
        public required string Code { get; init; }
        public DateTimeOffset CodeExpiresAt { get; init; }
        public int WrongSubmissions { get; set; }
        public bool Verified { get; set; }
        public bool Cancelled { get; set; }
        public string? LinkToken { get; set; }
        public DateTimeOffset? LinkExpiresAt { get; set; }
        public bool Completed { get; set; }
        public string? ReceiptId { get; set; }
        public UnlockState Unlock { get; set; }
        public PolicyViolation? LastViolation { get; set; }
    }
}

/// <summary>In-process stand-in for the mock ticket service: one ticket per idempotency key.</summary>
public sealed class MockTicketService(TimeProvider? time = null) : ITicketService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (string Reference, TicketRequest Ticket)> _tickets = [];
    private readonly Dictionary<string, DateTimeOffset> _recordedAt = [];

    public Func<Action?>? Fault { get; set; }

    public IReadOnlyList<(string Reference, TicketRequest Ticket)> Tickets
    {
        get
        {
            lock (_gate)
            {
                return [.. _tickets.Values];
            }
        }
    }

    /// <summary>When the ticket with this reference was first recorded, or null if there is none.</summary>
    public DateTimeOffset? RecordedAt(string reference)
    {
        lock (_gate)
        {
            return _recordedAt.TryGetValue(reference, out var at) ? at : null;
        }
    }

    public Task<string> RecordAsync(TicketRequest ticket, string idempotencyKey, CancellationToken ct)
    {
        var afterEffect = Fault?.Invoke();
        string reference;
        lock (_gate)
        {
            if (!_tickets.TryGetValue(idempotencyKey, out var existing))
            {
                existing = ($"TKT-{1000 + _tickets.Count + 1}", ticket);
                _tickets[idempotencyKey] = existing;
                _recordedAt[existing.Reference] = (time ?? TimeProvider.System).GetUtcNow();
            }

            reference = existing.Reference;
        }

        afterEffect?.Invoke();
        return Task.FromResult(reference);
    }
}
