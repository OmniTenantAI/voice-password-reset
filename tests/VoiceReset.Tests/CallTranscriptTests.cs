using Microsoft.Extensions.Time.Testing;
using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>
/// What a transcript line loses before it is kept, and how the store holds the lines. The
/// redaction is pattern matching on what a speech model heard, so these pin the patterns: the
/// forms a code, an identifier, a ticket reference and a password mention take when spoken.
/// </summary>
public sealed class CallTranscriptTests
{
    private const string Session = "call-1";
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData("4 2 7 1 9 3")]
    [InlineData("427193")]
    [InlineData("It's 427193.")]
    [InlineData("four two seven one nine three")]
    [InlineData("Four, two, seven. One, nine, three.")]
    [InlineData("4-2-7-1-9-3")]
    [InlineData("42 71 93")]
    [InlineData("double four seven oh nine")]
    [InlineData("٤٢٧١٩٣")]
    public void A_code_is_redacted_however_it_was_heard(string heard)
    {
        var kept = TranscriptRedactor.Caller(heard);

        Assert.Contains(TranscriptRedactor.Mark, kept);
        Assert.DoesNotContain(kept, char.IsDigit);
        foreach (var word in new[] { "four", "two", "seven", "nine", "three", "oh" })
        {
            Assert.DoesNotContain(word, kept, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("A B 1 2 3 4", "[redacted]")]
    [InlineData("AB1234", "[redacted]")]
    [InlineData("I heard A, B, 1, 2, 3, 4. Is that right?", "I heard [redacted]. Is that right?")]
    [InlineData("It's A-B-1-2-3-4.", "It's [redacted].")]
    [InlineData("C as in Charlie, D as in Delta, 5, 6, 7, 8", "[redacted]")]
    [InlineData("B for bravo then nine nine", "[redacted] then [redacted]")]
    [InlineData("Your ticket reference is T K T dash 1 0 4 2.", "Your ticket reference is [redacted].")]
    [InlineData("Your ticket reference is TKT-1042.", "Your ticket reference is [redacted].")]
    public void An_identifier_or_a_reference_spelled_out_is_redacted(string said, string kept) =>
        Assert.Equal(kept, TranscriptRedactor.Redact(said));

    [Theory]
    [InlineData("send it to pat@example.com please", "send it to [redacted] please")]
    [InlineData("it is pat at example dot com", "it is [redacted]")]
    [InlineData("open https://reset.test/reset?token=abc now", "open [redacted] now")]
    [InlineData("the token is Zm9vYmFyYmF6cXV4cXV1eGNvcmdl", "the token is [redacted]")]
    public void Addresses_links_and_long_strings_are_redacted(string said, string kept) =>
        Assert.Equal(kept, TranscriptRedactor.Redact(said));

    [Theory]
    [InlineData("If that account can be recovered this way, a six-digit verification code is on its way to the account's registered inbox.")]
    [InlineData("That code did not match. One more try is left.")]
    [InlineData("It lasts about two minutes.")]
    [InlineData("Yes, I can open a browser now.")]
    [InlineData("Thank you, checking that now.")]
    [InlineData("I am a new caller and I need help.")]
    public void Ordinary_speech_is_kept_as_it_was_said(string said) =>
        Assert.Equal(said, TranscriptRedactor.Redact(said));

    [Theory]
    [InlineData("my password is correct horse battery")]
    [InlineData("I need to reset my pass word")]
    [InlineData("the old Password was sunshine")]
    [InlineData("is that my passcode")]
    [InlineData("Can you just change it to winter sunshine?")]
    [InlineData("please set mine to blue harbour")]
    public void A_caller_line_that_mentions_a_password_or_dictates_one_is_not_kept_at_all(string heard) =>
        Assert.Equal(TranscriptRedactor.PasswordMentioned, TranscriptRedactor.Caller(heard));

    [Fact]
    public void Lines_come_back_in_the_order_they_were_spoken_with_who_said_them()
    {
        var transcript = new CallTranscript(_time);

        transcript.AgentSaid(Session, "Please say your account identifier.");
        _time.Advance(TimeSpan.FromSeconds(3));
        transcript.CallerSaid(Session, null, "A B 1 2 3 4", linkSent: false);
        transcript.Note(Session, "start_recovery: code_sent");

        var lines = transcript.For(Session);
        Assert.Equal([CallTranscript.Agent, CallTranscript.Caller, CallTranscript.Service], lines.Select(line => line.Speaker));
        Assert.Equal(["Please say your account identifier.", TranscriptRedactor.Mark, "start_recovery: code_sent"], lines.Select(line => line.Text));
        Assert.Equal(TimeSpan.FromSeconds(3), lines[1].At - lines[0].At);
    }

    /// <summary>The words of a caller's turn arrive after the agent has begun to answer it.</summary>
    [Fact]
    public void A_caller_line_takes_the_place_it_was_spoken_in_not_the_one_its_words_arrived_in()
    {
        var transcript = new CallTranscript(_time);

        transcript.CallerSpoke(Session, "item-1");
        transcript.AgentSaid(Session, "Thank you, checking that now.");
        transcript.CallerSaid(Session, "item-1", "yes that is right", linkSent: false);

        Assert.Equal(["yes that is right", "Thank you, checking that now."], transcript.For(Session).Select(line => line.Text));
    }

    [Fact]
    public void A_caller_turn_whose_words_never_arrive_leaves_no_line()
    {
        var transcript = new CallTranscript(_time);

        transcript.CallerSpoke(Session, "item-1");
        transcript.AgentSaid(Session, "Are you still there?");

        Assert.Equal(["Are you still there?"], transcript.For(Session).Select(line => line.Text));
    }

    [Fact]
    public void Once_the_reset_link_is_sent_nothing_the_caller_says_is_written_down()
    {
        var transcript = new CallTranscript(_time);

        transcript.CallerSaid(Session, null, "I am typing correct horse battery nine", linkSent: true);
        transcript.CallerSpoke(Session, "item-2");
        transcript.CallerSaid(Session, "item-2", "done", linkSent: true);

        Assert.All(transcript.For(Session), line => Assert.Equal(TranscriptRedactor.AfterLink, line.Text));
        Assert.Equal(2, transcript.For(Session).Count);
    }

    /// <summary>The model heard a password where no pattern would: its warning is the signal.</summary>
    [Theory]
    [InlineData("Please don't say your password aloud. Type it only in the reset page.")]
    [InlineData("Please do not say a password on this call.")]
    [InlineData("I can't take a password over the phone.")]
    public void When_the_agent_warns_about_a_spoken_password_the_callers_line_before_it_is_not_kept(string warning)
    {
        var transcript = new CallTranscript(_time);

        transcript.CallerSaid(Session, null, "it is winter sunshine", linkSent: false);
        transcript.AgentSaid(Session, warning);
        transcript.CallerSpoke(Session, "item-2");
        transcript.AgentSaid(Session, warning);
        transcript.CallerSaid(Session, "item-2", "blue harbour then", linkSent: false);

        var caller = transcript.For(Session).Where(line => line.Speaker == CallTranscript.Caller).Select(line => line.Text);
        Assert.Equal([TranscriptRedactor.PasswordMentioned, TranscriptRedactor.PasswordMentioned], caller);
    }

    [Fact]
    public void The_greetings_own_warning_removes_nothing_and_an_ordinary_answer_is_kept()
    {
        var transcript = new CallTranscript(_time);

        transcript.AgentSaid(Session, "Please never say a password on this call. To begin, say your account identifier.");
        transcript.CallerSaid(Session, null, "yes I am ready", linkSent: false);
        transcript.AgentSaid(Session, "Thank you, checking that now.");

        Assert.Equal("yes I am ready", transcript.For(Session)[1].Text);
    }

    [Fact]
    public void Speech_that_could_not_be_made_out_says_so_and_keeps_nothing()
    {
        var transcript = new CallTranscript(_time);

        transcript.CallerNotMadeOut(Session, null);

        Assert.Equal(TranscriptRedactor.NotMadeOut, Assert.Single(transcript.For(Session)).Text);
    }

    [Fact]
    public void A_call_and_the_store_are_both_bounded()
    {
        var transcript = new CallTranscript(_time);

        transcript.AgentSaid(Session, "Hello.");
        for (var i = 0; i < CallTranscript.MaxCalls + 5; i++)
        {
            transcript.AgentSaid("other-" + i, "Hello.");
        }

        Assert.Empty(transcript.For(Session));
        Assert.Equal(CallTranscript.MaxCalls, transcript.Recent().Count);
        Assert.Equal("other-" + (CallTranscript.MaxCalls + 4), transcript.Recent()[0].SessionId);

        for (var i = 0; i < CallTranscript.MaxLinesPerCall + 25; i++)
        {
            transcript.AgentSaid("long", string.Join(' ', Enumerable.Repeat("word", CallTranscript.MaxLineLength)));
        }

        var kept = transcript.For("long");
        Assert.Equal(CallTranscript.MaxLinesPerCall, kept.Count);
        Assert.All(kept, line => Assert.True(line.Text.Length <= CallTranscript.MaxLineLength + 1));
    }

    [Fact]
    public void A_call_nobody_spoke_on_has_no_transcript()
    {
        var transcript = new CallTranscript(_time);

        Assert.Empty(transcript.For("never"));
        Assert.Empty(transcript.Recent());
    }
}
