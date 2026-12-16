using VoiceReset.Api.Web;

namespace VoiceReset.Api.Voice;

public sealed record TranscriptLine(DateTimeOffset At, string Speaker, string Text);

public sealed record TranscriptCall(string SessionId, DateTimeOffset StartedAt, int Lines, bool Ended, string File);

/// <summary>
/// What was said on recent calls, redacted before it is kept, for the dev call view and, where a
/// folder is configured, one text file for each call that ended.
///
/// Contract:
/// - Nothing spoken is kept as it was heard: every line of speech goes through
///   <see cref="TranscriptRedactor"/> on its way in. There is no way to add one that skips it.
/// - From the moment a reset link is sent, a caller's speech is not written down at all: that is
///   when a caller has a new password in mind.
/// - The caller's line that gave an account identifier or a verification code is replaced whole,
///   whenever its words arrive.
/// - When the agent warns against saying a password, the caller's line it was answering is not
///   kept, whenever that line's words arrive.
/// - A note is this service's own words: a fixed phrase, a tool's name, a status word. Never
///   text from a caller, a model or another system.
/// - Held in memory, bounded per call and across calls, never logged, gone on restart. A file holds
///   the same redacted lines and neither names nor contains the whole session id. One that cannot
///   be written costs the file and nothing else. It
///   is registered only where the dev routes exist and Voice:Transcript is on; without it the
///   bridge asks the speech service for no transcription of the caller.
/// </summary>
public sealed class CallTranscript(TimeProvider time, string? folder = null, ILogger<CallTranscript>? log = null)
{
    public const string Agent = "agent";
    public const string Caller = "caller";
    public const string Service = "service";
    public const int MaxCalls = 50;
    public const int MaxLinesPerCall = 400;
    public const int MaxLineLength = 500;

    private readonly object _sync = new();
    private readonly Dictionary<string, List<Entry>> _calls = [];
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _ended = [];

    public void AgentSaid(string sessionId, string said)
    {
        if (TranscriptRedactor.WarnsOfASpokenPassword(said))
        {
            WithholdTheLineBeingAnswered(sessionId);
        }

        Add(sessionId, Agent, TranscriptRedactor.Redact(said), null);
    }

    /// <summary>Keeps the caller's place in the order: the words of a turn arrive after the agent has begun to answer it.</summary>
    public void CallerSpoke(string sessionId, string itemId) => Add(sessionId, Caller, null, itemId);

    public void CallerSaid(string sessionId, string? itemId, string heard, bool linkSent) =>
        Fill(sessionId, itemId, linkSent ? TranscriptRedactor.AfterLink : TranscriptRedactor.Caller(heard));

    public void CallerNotMadeOut(string sessionId, string? itemId) => Fill(sessionId, itemId, TranscriptRedactor.NotMadeOut);

    /// <summary>The caller's latest line held a value that must not be kept: it becomes <paramref name="given"/>, now or when its words arrive.</summary>
    public void CallerGave(string sessionId, string given)
    {
        lock (_sync)
        {
            if (_calls.TryGetValue(sessionId, out var entries) && entries.FindLast(entry => entry.Speaker == Caller) is { } line)
            {
                Withhold(line, given);
            }
        }
    }

    /// <summary>Notes why the call ended and writes its file, where there is a folder for them.</summary>
    public void CallEnded(string sessionId, string reason)
    {
        Note(sessionId, $"The call ended ({reason}).");
        IReadOnlyList<TranscriptLine> lines;
        lock (_sync)
        {
            _ended.Add(sessionId);
            lines = For(sessionId);
        }

        if (string.IsNullOrWhiteSpace(folder) || lines.Count == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, TranscriptView.FileName(sessionId, lines[0].At)), TranscriptView.Text(sessionId, lines));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log?.LogWarning("Session {SessionId}: transcript file not written ({Error})", sessionId, ex.GetType().Name);
        }
    }

    public void Note(string sessionId, string text) => Add(sessionId, Service, text, null);

    /// <summary>The lines of one call, oldest first. A caller turn whose words never arrived has none.</summary>
    public IReadOnlyList<TranscriptLine> For(string sessionId)
    {
        lock (_sync)
        {
            return _calls.TryGetValue(sessionId, out var entries)
                ? [.. entries.Where(entry => entry.Text is not null).Select(entry => new TranscriptLine(entry.At, entry.Speaker, entry.Text!))]
                : [];
        }
    }

    /// <summary>The calls held, newest first.</summary>
    public IReadOnlyList<TranscriptCall> Recent()
    {
        lock (_sync)
        {
            return [.. _order.Reverse().Select(id => new TranscriptCall(id, _calls[id][0].At, _calls[id].Count(entry => entry.Text is not null), _ended.Contains(id), TranscriptView.FileName(id, _calls[id][0].At)))];
        }
    }

    private void Fill(string sessionId, string? itemId, string text)
    {
        lock (_sync)
        {
            if (itemId is not null
                && _calls.TryGetValue(sessionId, out var entries)
                && entries.Find(entry => entry.ItemId == itemId && entry.Text is null) is { } place)
            {
                place.Text = place.WithheldAs ?? Bounded(text);
                return;
            }
        }

        Add(sessionId, Caller, text, itemId);
    }

    /// <summary>The caller's latest line, if nothing has been said since: kept or still to arrive.</summary>
    private void WithholdTheLineBeingAnswered(string sessionId)
    {
        lock (_sync)
        {
            if (_calls.TryGetValue(sessionId, out var entries) && entries.FindLast(entry => entry.Speaker != Service) is { Speaker: Caller } line)
            {
                Withhold(line, TranscriptRedactor.PasswordMentioned);
            }
        }
    }

    private static void Withhold(Entry line, string mark)
    {
        line.WithheldAs = mark;
        line.Text = line.Text is null ? null : mark;
    }

    private void Add(string sessionId, string speaker, string? text, string? itemId)
    {
        if (text is not null && string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_sync)
        {
            if (!_calls.TryGetValue(sessionId, out var entries))
            {
                _calls[sessionId] = entries = [];
                _order.Enqueue(sessionId);
                while (_order.Count > MaxCalls)
                {
                    var oldest = _order.Dequeue();
                    _calls.Remove(oldest);
                    _ended.Remove(oldest);
                }
            }

            if (entries.Count < MaxLinesPerCall)
            {
                entries.Add(new Entry(time.GetUtcNow(), speaker, itemId) { Text = text is null ? null : Bounded(text) });
            }
        }
    }

    private static string Bounded(string text) => text.Length <= MaxLineLength ? text : text[..MaxLineLength] + "…";

    private sealed class Entry(DateTimeOffset at, string speaker, string? itemId)
    {
        public DateTimeOffset At { get; } = at;

        public string Speaker { get; } = speaker;

        public string? ItemId { get; } = itemId;

        public string? Text { get; set; }

        public string? WithheldAs { get; set; }
    }
}
