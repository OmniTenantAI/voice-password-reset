using System.Text;
using System.Text.RegularExpressions;

namespace VoiceReset.Api.Voice;

/// <summary>
/// Whether the agent is saying an account identifier or a verification code aloud. The bridge asks
/// as the model's words arrive, which is before their audio does, and cuts the agent off.
///
/// Contract:
/// - Until a request is closed the agent has nothing to spell out, so any run of three or more
///   letters or digits is taken for a value, whatever it is. An identifier the model misheard is
///   caught too.
/// - Once it is closed the agent reads out a ticket reference, so only a value the caller gave on
///   this call is refused.
/// - It matches how a value is written down when spoken. A value that is an ordinary word is
///   recognised only if the caller has already given it.
/// </summary>
public static partial class SpokenValueGuard
{
    private const int ShortestValue = 3;

    // The one number an agent may have a good reason to say.
    private const string Emergency = "911";

    private static readonly Dictionary<string, string> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = "0", ["oh"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5",
        ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10", ["eleven"] = "11", ["twelve"] = "12",
        ["thirteen"] = "13", ["fourteen"] = "14", ["fifteen"] = "15", ["sixteen"] = "16", ["seventeen"] = "17", ["eighteen"] = "18",
        ["nineteen"] = "19", ["twenty"] = "2", ["thirty"] = "3", ["forty"] = "4", ["fifty"] = "5", ["sixty"] = "6",
        ["seventy"] = "7", ["eighty"] = "8", ["ninety"] = "9",
    };

    /// <param name="said">What the agent has said so far in this answer.</param>
    /// <param name="given">The values the caller has given on this call, in upper case with no spaces.</param>
    /// <param name="closed">Whether the request is closed, when a ticket reference may be spelled out.</param>
    public static bool Breaks(string said, IReadOnlyCollection<string> given, bool closed)
    {
        var words = Word().Matches(said).Select(match => match.Value).ToArray();
        if (words.Any(word => given.Contains(word, StringComparer.OrdinalIgnoreCase)))
        {
            return true;
        }

        var run = new StringBuilder();
        var spelledWithWords = 0;
        for (var i = 0; i <= words.Length; i++)
        {
            if (i < words.Length && Characters(words, i) is { } characters)
            {
                run.Append(characters);
                if (Spelling(words, i) is var used and > 0)
                {
                    spelledWithWords++;
                    i += used;
                }

                continue;
            }

            var value = run.ToString();
            run.Clear();
            if (given.Any(secret => secret.Length >= ShortestValue && value.Contains(secret, StringComparison.OrdinalIgnoreCase))
                || (!closed && value.Length >= ShortestValue && value != Emergency))
            {
                return true;
            }
        }

        return !closed && spelledWithWords > 1;
    }

    /// <summary>The letters or digits a word stands for when read out, empty for a spoken hyphen, or null for an ordinary word.</summary>
    private static string? Characters(string[] words, int i)
    {
        var word = words[i];
        if (word.All(char.IsDigit) || (word.Any(char.IsDigit) && word.Any(char.IsLetter)))
        {
            return word;
        }

        if (NumberWords.TryGetValue(word, out var digits))
        {
            return digits;
        }

        if (word is "dash" or "hyphen")
        {
            return string.Empty;
        }

        if (word.Length == 1)
        {
            // "a" and "I" are words unless another character stands beside them.
            return word is not ("a" or "A" or "I" or "i") || Spelling(words, i) > 0 || Spelled(words, i - 1) || Spelled(words, i + 1)
                ? word
                : null;
        }

        if (SpokenAlphabet.Words.Contains(word))
        {
            return word[..1];
        }

        return SpokenAlphabet.IsLetterCluster(word) ? word : null;
    }

    private static bool Spelled(string[] words, int i) =>
        i >= 0 && i < words.Length
        && (words[i].Any(char.IsDigit)
            || NumberWords.ContainsKey(words[i])
            || (words[i].Length == 1 && words[i] is not ("a" or "I" or "i"))
            || SpokenAlphabet.Words.Contains(words[i]));

    /// <summary>How many words after a letter only say which letter it is: "as in Charlie", "for Charlie".</summary>
    private static int Spelling(string[] words, int i)
    {
        if (words[i].Length != 1)
        {
            return 0;
        }

        if (i + 3 < words.Length && Is(i + 1, "as") && Is(i + 2, "in"))
        {
            return 3;
        }

        return i + 2 < words.Length && Is(i + 1, "for") && words[i + 2].StartsWith(words[i], StringComparison.OrdinalIgnoreCase) ? 2 : 0;

        bool Is(int at, string word) => words[at].Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]+(?:['’]\p{L}+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}

/// <summary>How letters are written down when a caller or an agent reads them out.</summary>
internal static class SpokenAlphabet
{
    /// <summary>The words that stand for a letter: "alpha bravo one two".</summary>
    public static readonly IReadOnlySet<string> Words = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "alpha", "alfa", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel", "india", "juliet", "juliett", "kilo",
        "lima", "mike", "november", "oscar", "papa", "quebec", "romeo", "sierra", "tango", "uniform", "victor", "whiskey", "whisky",
        "xray", "yankee", "zulu",
    };

    private static readonly HashSet<string> Abbreviations =
        ["AI", "AM", "FAQ", "HR", "ID", "IT", "MFA", "OK", "PC", "PIN", "PM", "TV", "UK", "URL", "US", "VPN"];

    /// <summary>"AB": letters read out one by one and written as one word, unless it is an abbreviation people say.</summary>
    public static bool IsLetterCluster(string word) =>
        word.Length is >= 2 and <= 5 && word.All(char.IsAsciiLetterUpper) && !Abbreviations.Contains(word);
}