namespace VoiceReset.Api.Voice;

public sealed class VoiceOptions
{
    public const string Section = "Voice";

    /// <summary>This service's public origin, e.g. https://example.azurecontainerapps.io. ACS calls back to it.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>ACS resource endpoint. Used with the service's managed identity.</summary>
    public string? AcsEndpoint { get; set; }

    /// <summary>ACS connection string. For local runs only; prefer <see cref="AcsEndpoint"/>.</summary>
    public string? AcsConnectionString { get; set; }

    /// <summary>
    /// The ACS resource's immutable id, which is the audience of the tokens ACS signs its callbacks
    /// and audio WebSocket with. When set, both are refused without a valid token.
    /// </summary>
    public string? AcsResourceId { get; set; }

    /// <summary>
    /// Shared secret the Event Grid subscription sends as the "x-webhook-secret" delivery header.
    /// When set, incoming-call events without it are refused.
    /// </summary>
    public string? EventGridSecret { get; set; }

    /// <summary>Azure AI Foundry resource endpoint for Voice Live, e.g. https://name.services.ai.azure.com.</summary>
    public string? VoiceLiveEndpoint { get; set; }

    public string VoiceLiveModel { get; set; } = "gpt-realtime";

    public string VoiceLiveApiVersion { get; set; } = "2026-07-15";

    /// <summary>Voice Live key. For local runs only; without it the service's managed identity is used.</summary>
    public string? VoiceLiveApiKey { get; set; }

    public string VoiceName { get; set; } = "en-US-Ava:DragonHDLatestNeural";

    /// <summary>Seconds of caller silence before the agent re-prompts, outside the browser step.</summary>
    public int SilencePromptSeconds { get; set; } = 12;

    /// <summary>Unanswered re-prompts before the agent says goodbye and hangs up.</summary>
    public int MaxSilencePrompts { get; set; } = 3;

    /// <summary>Seconds between status checks while the caller is in the browser.</summary>
    public int ResetPollSeconds { get; set; } = 5;

    /// <summary>Seconds without a key press after which a partly keyed code is discarded.</summary>
    public int KeypadIdleSeconds { get; set; } = 5;

    /// <summary>How long a closed call may stay quiet without a goodbye before the agent is told to end it.</summary>
    public int ClosingAnswerSeconds { get; set; } = 8;

    /// <summary>
    /// Longest one try at connecting a new call to the voice service may take. The caller hears
    /// nothing until it opens; a failed or overdue try is made once more, then the call is ended.
    /// </summary>
    public int ConnectSeconds { get; set; } = 5;

    /// <summary>Longest a call may last. At the limit the agent says so and the call is ended.</summary>
    public int MaxCallSeconds { get; set; } = 1500;

    /// <summary>
    /// Keep a redacted transcript of each call, in memory, for the dev call view. It has an effect
    /// only where the dev routes exist; elsewhere nothing is kept and no transcription is asked for.
    /// </summary>
    public bool Transcript { get; set; } = true;

    /// <summary>
    /// Where each call's redacted transcript is written as a text file when the call ends. Relative to
    /// the content root. Empty writes none. It has an effect only where a transcript is kept.
    /// </summary>
    public string? TranscriptFolder { get; set; }

    /// <summary>What the speech service transcribes the caller with. Asked for only when a transcript is kept.</summary>
    public string TranscriptionModel { get; set; } = "azure-speech";

    /// <summary>The caller's locale for that model. Empty leaves the language to the service.</summary>
    public string? TranscriptionLanguage { get; set; } = "en-US";

    /// <summary>Calls served at once by this instance. Further calls are declined rather than degrading the rest.</summary>
    public int MaxConcurrentCalls { get; set; } = 20;

    public bool TelephonyConfigured =>
        !string.IsNullOrWhiteSpace(PublicBaseUrl)
        && (!string.IsNullOrWhiteSpace(AcsEndpoint) || !string.IsNullOrWhiteSpace(AcsConnectionString))
        && !string.IsNullOrWhiteSpace(VoiceLiveEndpoint);
}
