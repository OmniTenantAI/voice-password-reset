using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>What counts as the agent saying an identifier or a code aloud.</summary>
public sealed class SpokenValueGuardTests
{
    private static readonly string[] None = [];
    private static readonly string[] Given = ["AB1234", "427193", "JSMITH"];

    [Theory]
    [InlineData("I heard A, B, 1, 2, 3, 4. Is that right?")]
    [InlineData("I heard A, B, 1")]
    [InlineData("So that is AB1234.")]
    [InlineData("A-B-1-2-3-4")]
    [InlineData("Alpha, bravo, one, two")]
    [InlineData("A as in Alpha, B as in Bravo")]
    [InlineData("Your code is four two seven one nine three")]
    [InlineData("The code 427193 is being checked")]
    [InlineData("42 71")]
    public void Before_the_request_is_closed_nothing_may_be_spelled_out(string said) =>
        Assert.True(SpokenValueGuard.Breaks(said, None, closed: false));

    [Theory]
    [InlineData("You've reached the IT help desk password reset line.")]
    [InlineData("Please say each letter with a word, for example \"C as in Charlie\", or use the keypad.")]
    [InlineData("A 6-digit verification code is on its way. It lasts about 2 minutes.")]
    [InlineData("Please read all six digits again from the first one.")]
    [InlineData("It must be at least 12 characters, with a letter and a number.")]
    [InlineData("One more try is left. I am an automated assistant.")]
    [InlineData("If this is an emergency, hang up and call 911.")]
    [InlineData("Thank you, checking that now.")]
    public void Ordinary_speech_is_let_through(string said)
    {
        Assert.False(SpokenValueGuard.Breaks(said, Given, closed: false));
        Assert.False(SpokenValueGuard.Breaks(said, Given, closed: true));
    }

    [Theory]
    [InlineData("Your support ticket is T, K, T, dash, 1, 0, 4, 2.", false)]
    [InlineData("Your support ticket is TKT-1042.", false)]
    [InlineData("That was for account A, B, 1, 2, 3, 4.", true)]
    [InlineData("Account AB1234 is done.", true)]
    [InlineData("The code was 4 2 7 1 9 3.", true)]
    [InlineData("Goodbye, jsmith.", true)]
    public void Once_closed_a_ticket_reference_may_be_spelled_but_never_a_value_the_caller_gave(string said, bool breaks) =>
        Assert.Equal(breaks, SpokenValueGuard.Breaks(said, Given, closed: true));
}