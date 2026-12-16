namespace VoiceReset.Api.Recovery;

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