using System.Text;
using System.Text.RegularExpressions;

namespace VoiceReset.Api.Recovery;

/// <summary>
/// Turns what the model heard into a value the backend will act on. The backend, not the
/// model, decides whether a spoken code is complete.
/// </summary>
public static partial class SpokenInput
{
    private static readonly Dictionary<string, char> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = '0', ["oh"] = '0', ["o"] = '0',
        ["one"] = '1', ["two"] = '2', ["three"] = '3', ["four"] = '4', ["five"] = '5',
        ["six"] = '6', ["seven"] = '7', ["eight"] = '8', ["nine"] = '9',
    };

    /// <summary>
    /// Digits only, in the order spoken. Number words and "double"/"triple" are understood;
    /// everything else (filler, punctuation) is dropped.
    /// </summary>
    public static string ExtractDigits(string? spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken))
        {
            return string.Empty;
        }

        var digits = new StringBuilder();
        var repeat = 1;
        foreach (var token in Tokenize(spoken))
        {
            if (token.Equals("double", StringComparison.OrdinalIgnoreCase))
            {
                repeat = 2;
                continue;
            }

            if (token.Equals("triple", StringComparison.OrdinalIgnoreCase))
            {
                repeat = 3;
                continue;
            }

            string? value = null;
            if (token.All(char.IsAsciiDigit))
            {
                value = token;
            }
            else if (NumberWords.TryGetValue(token, out var digit))
            {
                value = digit.ToString();
            }

            if (value is not null)
            {
                // "double four" repeats one digit; "double 42" is not a thing callers say.
                digits.Append(value.Length == 1 ? new string(value[0], repeat) : value);
            }

            repeat = 1;
        }

        return digits.ToString();
    }

    /// <summary>
    /// An account identifier as one upper-case token, or null when nothing usable was said.
    /// Spoken spacing and number words are folded ("a b one two" becomes "AB12"), and a letter said
    /// with a word is that letter ("A as in apple"). A spelling that cannot be read for certain is
    /// null, so the caller is asked again: as an account it would fail silently, because an unknown
    /// account gets the same answer as a real one.
    /// </summary>
    public static string? NormalizeIdentifier(string? spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken))
        {
            return null;
        }

        var agrees = true;
        var spelled = LetterWithWord().Replace(spoken, match =>
        {
            var letter = match.Groups["letter"].Value;
            agrees &= match.Groups["word"].Value.StartsWith(letter, StringComparison.OrdinalIgnoreCase);
            return $" {letter} ";
        });
        if (!agrees || AsIn().IsMatch(spelled))
        {
            return null;
        }

        var tokens = spelled.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim(',', ';', ':', '!', '?', '"', '\'').TrimEnd('.'))
            .Where(token => token.Length > 0)
            .ToArray();

        // "alpha bravo one two" is spelling; "mike" on its own, or beside another name, may be the identifier.
        var readOut = tokens.Length > 1 && tokens.All(token =>
            token.Length == 1 || token.All(char.IsAsciiDigit) || NumberWords.ContainsKey(token) || SpokenAlphabet.Words.Contains(token));

        var result = new StringBuilder();
        foreach (var trimmed in tokens)
        {
            if (readOut && SpokenAlphabet.Words.Contains(trimmed))
            {
                result.Append(char.ToUpperInvariant(trimmed[0]));
                continue;
            }

            if (trimmed.Length > 1 && NumberWords.TryGetValue(trimmed, out var digit))
            {
                result.Append(digit);
                continue;
            }

            foreach (var c in trimmed)
            {
                if (char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '_' or '-')
                {
                    result.Append(char.ToUpperInvariant(c));
                }
            }
        }

        var identifier = result.ToString();
        return identifier.Length is >= 3 and <= 64 && JoinedSpelling().Count(identifier) < 2 ? identifier : null;
    }

    /// <summary>"A as in apple", "A for apple", "A is for apple", "A like apple".</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}@._-])(?<letter>[A-Za-z])[\s,-]+(?:as[\s-]+(?:in|an)|is[\s-]+for|for|like)[\s-]+(?<word>[A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LetterWithWord();

    [GeneratedRegex(@"\bas[\s-]+in\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsIn();

    /// <summary>"AASINAPPLEBASINBOY": run together, nothing says where a word ends and the next letter begins.</summary>
    [GeneratedRegex(@"([A-Z])ASIN\1")]
    private static partial Regex JoinedSpelling();

    /// <summary>
    /// The digits a caller presses to key an identifier in: a digit is itself and a letter is
    /// the key it is printed on. Null when a character has no key. Two identifiers can share a
    /// spelling ("AB12" and "BA12" are both 2212), so the keys alone do not name an account.
    /// </summary>
    public static string? KeypadSpelling(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return null;
        }

        var keys = new StringBuilder(identifier.Length);
        foreach (var c in identifier)
        {
            var key = char.ToUpperInvariant(c) switch
            {
                >= '0' and <= '9' => c,
                >= 'A' and <= 'C' => '2',
                >= 'D' and <= 'F' => '3',
                >= 'G' and <= 'I' => '4',
                >= 'J' and <= 'L' => '5',
                >= 'M' and <= 'O' => '6',
                >= 'P' and <= 'S' => '7',
                >= 'T' and <= 'V' => '8',
                >= 'W' and <= 'Z' => '9',
                _ => '\0',
            };
            if (key == '\0')
            {
                return null;
            }

            keys.Append(key);
        }

        return keys.ToString();
    }

    /// <summary>
    /// An identifier by how it sounds on a phone line: letters that are mistaken for each other become
    /// one letter, so "AB1234" and "AV1234" are the same. Digits stay apart from each other, so two
    /// accounts that differ by a number never sound alike. It finds an account; it proves nothing.
    /// </summary>
    public static string SoundSpelling(string identifier) =>
        string.Concat(identifier.Select(c => char.ToUpperInvariant(c) switch
        {
            'B' or 'C' or 'D' or 'E' or 'G' or 'P' or 'T' or 'V' or 'Z' or '3' => 'B',
            'A' or 'H' or 'J' or 'K' or '8' => 'A',
            'M' or 'N' => 'M',
            'F' or 'S' or 'X' => 'F',
            'I' or 'Y' => 'I',
            'Q' or 'U' => 'Q',
            'O' or '0' => 'O',
            var other => other,
        }));

    /// <summary>
    /// Whether <paramref name="heard"/> is the identifier with one letter lost, as "AB1234" arrives as
    /// "B1234" when a quiet first letter is missed or taken for the word "a". A lost digit does not count.
    /// </summary>
    public static bool LostOneLetter(string heard, string identifier) =>
        heard.Length == identifier.Length - 1
        && Enumerable.Range(0, identifier.Length).Any(i =>
            char.IsAsciiLetter(identifier[i]) && SoundSpelling(identifier.Remove(i, 1)) == SoundSpelling(heard));

    private static IEnumerable<string> Tokenize(string spoken)
    {
        var current = new StringBuilder();
        foreach (var c in spoken)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                // Split "4two" style runs so digits and letters are separate tokens.
                if (current.Length > 0 && char.IsAsciiDigit(current[^1]) != char.IsAsciiDigit(c))
                {
                    yield return current.ToString();
                    current.Clear();
                }

                current.Append(c);
            }
            else if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}
