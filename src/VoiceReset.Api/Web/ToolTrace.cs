using System.Collections.Concurrent;

namespace VoiceReset.Api.Web;

/// <summary>
/// What the model proposed on recent calls, for the dev session view: each tool call's name and
/// the status the backend answered with.
///
/// Contract:
/// - Arguments are never recorded, so no code, identifier or reason is kept here.
/// - A name that is not one of the service's tools is recorded as "unknown", so nothing a
///   caller of the dev route chose is stored or shown.
/// - Held in memory only, bounded per call and across calls, and registered only while the dev
///   routes exist. It is a diagnostic view, not a record: the ticket is the record.
/// </summary>
public sealed class ToolTrace
{
    private const int MaxCalls = 200;
    private const int MaxPerCall = 64;

    private readonly ConcurrentDictionary<string, ConcurrentQueue<Entry>> _byCall = new();
    private readonly ConcurrentQueue<string> _order = new();

    public void Record(string sessionId, string tool, string status)
    {
        var entries = _byCall.GetOrAdd(sessionId, id =>
        {
            _order.Enqueue(id);
            return new ConcurrentQueue<Entry>();
        });

        if (entries.Count < MaxPerCall)
        {
            entries.Enqueue(new Entry(tool, status));
        }

        while (_order.Count > MaxCalls && _order.TryDequeue(out var oldest))
        {
            _byCall.TryRemove(oldest, out _);
        }
    }

    public IReadOnlyList<Entry> For(string sessionId) =>
        _byCall.TryGetValue(sessionId, out var entries) ? [.. entries] : [];

    public sealed record Entry(string Tool, string Status);
}
