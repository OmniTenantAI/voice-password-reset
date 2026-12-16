using System.Text;
using System.Text.RegularExpressions;
using VoiceReset.Api.Recovery;

namespace VoiceReset.Api.Voice;

/// <summary>
/// What a transcript line loses before it is kept.
///
/// Contract:
/// - No digit survives, written as a figure or as a run of number words. That covers a
///   verification code and the figures of an identifier or a ticket reference.
/// - Anything spelled out a character at a time goes, with "C as in Charlie" spellings, runs of
///   "alpha bravo", letters written together ("AB"), email addresses, links and long unbroken strings.
/// - The caller's line that gave an identifier or a code is replaced whole by
///   <see cref="CallTranscript.CallerGave"/>, so a spelling no pattern here knows is not kept.
/// - A caller's line that mentions a password, or asks for one to be set to something, is not
///   kept at all. Nor is the line the agent answered by warning against saying a password: the
///   model heard one where no pattern here would.
/// - It matches patterns in what a speech model heard, and errs towards removing. A secret said
///   in ordinary words is not recognised: what keeps passwords out of a call is that the agent
///   never asks for one and the form is in the browser, not this.
/// </summary>
public static partial class TranscriptRedactor
{
    public const string Mark = "[redacted]";
    public const string PasswordMentioned = "[not kept: the caller may have said a password]";
    public const string AfterLink = "[not kept: caller speech is not written down once the reset link has been sent]";
    public const string NotMadeOut = "[the speech service could not make out what was said]";

    public const string IdentifierGiven = "[redacted: the caller gave an account identifier]";
    public const string CodeGiven = "[redacted: the caller gave a verification code]";

    private const int LongToken = 24;

    // Words a figure is read out with, and the two a reference's hyphen is read out with.
    private static readonly HashSet<string> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "zero", "oh", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
        "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety", "hundred", "thousand",
        "double", "triple", "dash", "hyphen",
    };

    private enum Kind
    {
        Plain,

        /// <summary>"a" or "I": a word on its own, a letter beside another spelled character.</summary>
        WordLetter,

        /// <summary>A number word or "alpha": kept on its own ("one more try", "Mike"), removed in a run.</summary>
        NumberWord,

        /// <summary>One letter or digit that is not a word.</summary>
        Character,
        Secret,
    }

    public static string Caller(string heard) =>
        MentionsPassword().IsMatch(heard) || DictatesAValue().IsMatch(heard) ? PasswordMentioned : Redact(heard);

    /// <summary>The agent telling a caller not to say a password, as it does when it has just heard one.</summary>
    public static bool WarnsOfASpokenPassword(string said) => PasswordWarning().IsMatch(said);

    public static string Redact(string said)
    {
        var text = SpelledWithAWord().Replace(said, Mark);
        text = SpokenAddress().Replace(text, Mark);
        text = MarkBetweenCharacters().Replace(text, " ");

        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kinds = Array.ConvertAll(tokens, Classify);
        var kept = new StringBuilder(text.Length);
        var inRun = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!WillRemove(kinds, i))
            {
                kept.Append(kept.Length > 0 ? " " : string.Empty).Append(tokens[i]);
                inRun = false;
                continue;
            }

            if (!inRun)
            {
                kept.Append(kept.Length > 0 ? " " : string.Empty).Append(Mark);
                inRun = true;
            }

            // The run reads as one thing; only the punctuation that ends it is kept.
            var runEnds = i == tokens.Length - 1 || !WillRemove(kinds, i + 1);
            if (runEnds && tokens[i][^1] is '.' or '?' or '!')
            {
                kept.Append(tokens[i][^1]);
            }
        }

        // Whatever the rules above missed, a figure is never kept.
        return AnyDigit().Replace(kept.ToString(), Mark);
    }

    private static bool Spelled(Kind kind) => kind is Kind.NumberWord or Kind.Character or Kind.Secret;

    private static bool WillRemove(Kind[] kinds, int i)
    {
        var before = i > 0 ? kinds[i - 1] : Kind.Plain;
        var after = i < kinds.Length - 1 ? kinds[i + 1] : Kind.Plain;
        return kinds[i] switch
        {
            Kind.Secret or Kind.Character => true,
            Kind.NumberWord => Spelled(before) || Spelled(after),
            Kind.WordLetter => before is Kind.Character or Kind.WordLetter || after is Kind.Character or Kind.WordLetter,
            _ => false,
        };
    }

    private static Kind Classify(string token)
    {
        if (token.Contains(Mark, StringComparison.Ordinal))
        {
            return Kind.Secret;
        }

        var core = token.Trim().Trim('.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '[', ']', '<', '>');
        if (core.Length == 0)
        {
            return Kind.Plain;
        }

        if (core.Any(char.IsDigit)
            || core.Contains('@')
            || core.Contains("://", StringComparison.Ordinal)
            || core.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            || core.Length >= LongToken)
        {
            return Kind.Secret;
        }

        if (core.Length == 1 && char.IsLetter(core[0]))
        {
            return core is "a" or "A" or "I" or "i" ? Kind.WordLetter : Kind.Character;
        }

        if (SpokenAlphabet.IsLetterCluster(core))
        {
            return Kind.Character;
        }

        return NumberWords.Contains(core) || SpokenAlphabet.Words.Contains(core) ? Kind.NumberWord : Kind.Plain;
    }

    [GeneratedRegex(@"pass[\s-]*(?:word|code|phrase)|\bpin\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MentionsPassword();

    // "change it to ...", "set mine to ...": a caller telling the agent what a password should be.
    [GeneratedRegex(@"\b(?:change|set|make|reset|update)\s+(?:it|mine|that|this)\s+(?:to|as)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DictatesAValue();

    [GeneratedRegex(@"\b(?:don['’]?t|do\s+not|never|can['’]?t|cannot|not)\b[^.?!]{0,40}\bpass[\s-]*(?:word|code|phrase)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordWarning();

    // "C as in Charlie", "B for bravo": the letter and the word that gives it away.
    [GeneratedRegex(@"\b[A-Za-z]\s+(?:as\s+in|for)\s+[A-Za-z]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpelledWithAWord();

    [GeneratedRegex(@"\S+\s+at\s+\S+\s+dot\s+[A-Za-z]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpokenAddress();

    // "A-B", "A:B", "A.B.": characters spelled with a mark between them and no space.
    [GeneratedRegex(@"(?<=\b[A-Za-z0-9])[-:.,/_](?=[A-Za-z0-9]\b)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkBetweenCharacters();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex AnyDigit();
}
