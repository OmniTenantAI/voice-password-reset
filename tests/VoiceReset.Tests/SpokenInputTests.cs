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
    [InlineData("A as in apple B as in boy 1234", "AB1234")]
    [InlineData("A as in Apple, B as in Boy, one, two, three, four.", "AB1234")]
    [InlineData("a as in alpha b as in bravo 1 2 3 4", "AB1234")]
    [InlineData("A for Apple, B for Boy, 1, 2, 3, 4", "AB1234")]
    [InlineData("A is for apple B like boy 1 2 3 4", "AB1234")]
    [InlineData("A-as-in-Apple B-as-in-Boy 1234", "AB1234")]
    [InlineData("C as in Charlie D 5 6 7 8", "CD5678")]
    [InlineData("alpha bravo one two three four", "AB1234")]
    [InlineData("A B 1234.", "AB1234")]
    public void A_letter_said_with_a_word_is_that_letter(string heard, string expected) =>
        Assert.Equal(expected, SpokenInput.NormalizeIdentifier(heard));

    [Theory]
    [InlineData("mike", "MIKE")]
    [InlineData("mike.golf@contoso.test", "MIKE.GOLF@CONTOSO.TEST")]
    [InlineData("basin12", "BASIN12")]
    [InlineData("jasins", "JASINS")]
    public void A_word_that_is_the_identifier_is_left_alone(string heard, string expected) =>
        Assert.Equal(expected, SpokenInput.NormalizeIdentifier(heard));

    [Theory]
    [InlineData("AASINAPPLEBASINBOY1234")]
    [InlineData("AasinAppleBasinBoy1234")]
    [InlineData("P as in boy 1 2 3 4")]
    [InlineData("A as in 1 2 3 4")]
    public void A_spelling_that_cannot_be_read_for_certain_is_asked_for_again(string heard) =>
        Assert.Null(SpokenInput.NormalizeIdentifier(heard));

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
