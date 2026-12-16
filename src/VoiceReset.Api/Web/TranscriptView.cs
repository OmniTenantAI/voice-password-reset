using System.Globalization;
using System.Net;
using System.Text;
using VoiceReset.Api.Voice;

namespace VoiceReset.Api.Web;

/// <summary>
/// A call's kept transcript as plain text and as a page. Everything shown came out of
/// <see cref="CallTranscript"/>, so it is already redacted; here it is only laid out, and on the
/// page every value is encoded, so what was said can never become markup.
/// </summary>
public static class TranscriptView
{
    public const string Redaction =
        "Redacted before it was kept: the account identifier and the verification code, with every figure, anything spelled out a character at a time, email addresses and links. "
        + "A caller's line that mentions a password, or that the agent took for one, is not kept, and nothing a caller says is written down once the reset link has been sent. "
        + "This is pattern matching on what the speech service heard, not a guarantee.";

    private const string InMemory = " Held in memory here: a restart clears it.";

    /// <summary>When the call started and the end of its id: enough to find it, not enough to name its session.</summary>
    public static string FileName(string sessionId, DateTimeOffset startedAt) =>
        startedAt.UtcDateTime.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + "Z_" + Tail(sessionId) + ".txt";

    /// <summary>What the pages call a call: its file's name, so no page or address holds a session id.</summary>
    public static string Reference(TranscriptCall call) => Path.GetFileNameWithoutExtension(call.File);

    private static string Tail(string sessionId) =>
        string.Concat(sessionId.Where(char.IsAsciiLetterOrDigit)) is var id && id.Length > 6 ? id[^6..] : id;

    public static string Text(string sessionId, IReadOnlyList<TranscriptLine> lines)
    {
        var text = new StringBuilder()
            .Append("Redacted transcript of the call ending ").AppendLine(Tail(sessionId))
            .AppendLine(Redaction)
            .AppendLine();
        if (lines.Count == 0)
        {
            return text.AppendLine("No lines are held for this call.").ToString();
        }

        text.Append(lines[0].At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).AppendLine(" (times are UTC)");
        foreach (var line in lines)
        {
            text.Append(Clock(line.At)).Append("  ").Append(Who(line.Speaker).PadRight(9)).AppendLine(line.Text);
        }

        return text.ToString();
    }

    public static string ListPage(IReadOnlyList<TranscriptCall> calls, bool withKey)
    {
        var body = new StringBuilder("<section class=\"panel\"><div class=\"panel-head\"><h2>Recent calls</h2>")
            .Append(withKey ? "<a class=\"button\" href=\"/demo\">Console</a></div>" : "<a class=\"button\" href=\"/demo/inbox\">Caller's inbox</a></div>");
        if (!withKey)
        {
            body.Append("<p class=\"note\">A call is listed here once it has ended. Load the page again after hanging up.</p>");
        }

        if (calls.Count == 0)
        {
            body.Append("<p class=\"note\">No finished call is held. A restart of the service clears them.</p>");
        }
        else
        {
            body.Append("<ol class=\"inbox\">");
            foreach (var call in calls)
            {
                body.Append("<li class=\"mail\"><time>").Append(call.Lines).Append(call.Lines == 1 ? " line" : " lines").Append("</time>")
                    .Append("<a class=\"subject\" href=\"/demo/transcripts/").Append(Uri.EscapeDataString(Reference(call))).Append("\">Call started ")
                    .Append(Encode(call.StartedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(" UTC</a>")
                    .Append("<p class=\"body link\">Call ending ").Append(Encode(Tail(call.SessionId))).Append("</p></li>");
            }

            body.Append("</ol>");
        }

        return Page("call transcripts", body.Append("</section>").ToString());
    }

    public static string CallPage(TranscriptCall call, IReadOnlyList<TranscriptLine> lines)
    {
        var body = new StringBuilder("<section class=\"panel\"><div class=\"panel-head\"><h2>One call</h2>")
            .Append("<a class=\"button\" href=\"/demo/transcripts\">All calls</a></div>")
            .Append("<p class=\"note\">Call ending <code>").Append(Encode(Tail(call.SessionId))).Append("</code>");
        if (lines.Count == 0)
        {
            body.Append(". No lines are held for this call.</p>");
        }
        else
        {
            body.Append(", ").Append(Encode(lines[0].At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Append(". Times are UTC. ")
                .Append("<a href=\"/demo/transcripts/").Append(Uri.EscapeDataString(Reference(call))).Append("?format=text\">Plain text</a></p>")
                .Append("<ol class=\"transcript whole\">");
            foreach (var line in lines)
            {
                var kind = line.Speaker switch { CallTranscript.Agent => "agent", CallTranscript.Caller => "caller", _ => "system" };
                body.Append("<li class=\"line ").Append(kind).Append("\"><span class=\"who\">").Append(Who(line.Speaker)).Append(" &middot; ").Append(Clock(line.At))
                    .Append("</span>").Append(Encode(line.Text)).Append("</li>");
            }

            body.Append("</ol>");
        }

        return Page("call transcript", body.Append("</section>").ToString());
    }

    private static string Page(string title, string body) =>
        "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">"
        + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><meta name=\"robots\" content=\"noindex\">"
        + "<title>Voice password reset: " + title + "</title><link rel=\"icon\" href=\"data:,\"><link rel=\"stylesheet\" href=\"/demo/console.css\"></head>"
        + "<body><header class=\"top\"><div class=\"title\"><h1>Voice password reset <span>" + title + "</span></h1>"
        + "<p class=\"lede\">" + Encode(Redaction + InMemory) + "</p></div></header><main class=\"page\">" + body + "</main></body></html>";

    private static string Who(string speaker) => speaker switch
    {
        CallTranscript.Agent => "Agent",
        CallTranscript.Caller => "Caller",
        _ => "Service",
    };

    private static string Clock(DateTimeOffset at) => at.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
