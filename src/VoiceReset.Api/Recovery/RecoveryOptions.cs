namespace VoiceReset.Api.Recovery;

public sealed class RecoveryOptions
{
    public const string Section = "Recovery";

    /// <summary>Digits in a verification code. A shorter or longer capture is never sent to the issuer.</summary>
    public int CodeLength { get; set; } = 6;

    /// <summary>Used only so a decoy session expires its "code" like a real one. The issuer owns real expiry.</summary>
    public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Completed wrong submissions that close a decoy session, matching the issuer's rule.</summary>
    public int DecoyMaxWrong { get; set; } = 2;

    /// <summary>Codes one call may ask for: the first, plus resends or a corrected identifier.</summary>
    public int MaxChallengesPerCall { get; set; } = 3;

    /// <summary>A start for the account whose code was sent this recently is the same request delivered again, not a new one.</summary>
    public TimeSpan DuplicateStartWindow { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan LinkLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Slack after the link's lifetime before this service treats it as expired.</summary>
    public TimeSpan LinkGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long past the link deadline an unanswerable status is retried before the session closes as unconfirmed.</summary>
    public TimeSpan UnconfirmedAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Deadline for one call to a mock service.</summary>
    public TimeSpan ServiceTimeout { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Extra tries after a timeout or transport failure, always with the same idempotency key.</summary>
    public int ServiceRetries { get; set; } = 1;

    /// <summary>Floor on how long starting a recovery takes, so known and unknown accounts answer alike.</summary>
    public TimeSpan MinStartResponse { get; set; } = TimeSpan.FromMilliseconds(600);

    /// <summary>Floor on how long a code submission takes, for the same reason.</summary>
    public TimeSpan MinVerifyResponse { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>An active call whose audio process has not been seen for this long is treated as orphaned.</summary>
    public TimeSpan OrphanAfter { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(10);
}
