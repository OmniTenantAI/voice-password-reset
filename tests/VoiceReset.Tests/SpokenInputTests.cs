using VoiceReset.Api.Recovery;

namespace VoiceReset.Tests;

public sealed class SpokenInputTests
{
    [Theory]
    [InlineData("427193", "427193")]
    [InlineData("4 2 7 1 9 3", "427193")]
    [InlineData("four two seven, one nine three", "427193")]
    [InlineData("Four-Two-Seven-One-Nine-Three.", "427193")]
    [InlineData("it's 42 71 93", "427193")]
    [InlineData("oh five oh one two zero", "050120")]
    [InlineData("double four, triple one, 9", "441119")]
    [InlineData("um, the code is... 4 2", "42")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Digits_are_extracted_in_the_order_spoken(string? heard, string expected) =>
        Assert.Equal(expected, SpokenInput.ExtractDigits(heard));

    [Theory]
    [InlineData("AB1234", "AB1234")]
    [InlineData("a b 1 2 3 4", "AB1234")]
    [InlineData("A B one two three four", "AB1234")]
    [InlineData("jane.doe@contoso.test", "JANE.DOE@CONTOSO.TEST")]
    [InlineData("  ab-12 ", "AB-12")]
    public void Identifiers_are_folded_to_one_token(string heard, string expected) =>
        Assert.Equal(expected, SpokenInput.NormalizeIdentifier(heard));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("!!!")]
    public void Nothing_usable_is_not_an_identifier(string? heard) =>
        Assert.Null(SpokenInput.NormalizeIdentifier(heard));

    [Theory]
    [InlineData("AB1234", "221234")]
    [InlineData("cd5678", "235678")]
    [InlineData("PQRS", "7777")]
    [InlineData("wxyz09", "999909")]
    [InlineData("123456", "123456")]
    public void An_identifier_is_spelt_on_a_keypad_by_the_key_each_letter_is_printed_on(string identifier, string keyed) =>
        Assert.Equal(keyed, SpokenInput.KeypadSpelling(identifier));

    [Theory]
    [InlineData("jane.doe@contoso.test")]
    [InlineData("AB-12")]
    [InlineData("")]
    public void An_identifier_with_a_character_no_key_carries_cannot_be_keyed(string identifier) =>
        Assert.Null(SpokenInput.KeypadSpelling(identifier));
}
