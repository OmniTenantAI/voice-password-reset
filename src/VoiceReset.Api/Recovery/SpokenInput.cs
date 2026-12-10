using System.Text;

namespace VoiceReset.Api.Recovery;

/// <summary>
/// Turns what the model heard into a value the backend will act on. The backend, not the
/// model, decides whether a spoken code is complete.
/// </summary>
public static class SpokenInput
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
    /// Spoken spacing and number words are folded ("a b one two" becomes "AB12").
    /// </summary>
    public static string? NormalizeIdentifier(string? spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken))
        {
            return null;
        }

        var result = new StringBuilder();
        foreach (var token in spoken.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = token.Trim(',', ';', ':', '!', '?', '"', '\'');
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

        return result.Length is >= 3 and <= 64 ? result.ToString() : null;
    }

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
