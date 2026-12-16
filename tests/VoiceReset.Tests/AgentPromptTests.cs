using System.Text.Json;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>
/// Pins the wording the voice model depends on when a code is read in pieces. The backend cannot
/// tell a code joined from two readings apart from a wrong one, so this rule exists only as
/// instruction, in three places the model reads: its standing instructions, the tool's
/// description, and the result of a refused partial code.
/// </summary>
public sealed class AgentPromptTests
{
    [Fact]
    public void Instructions_discard_a_partial_code_and_never_join_readings()
    {
        var instructions = AgentPrompt.Instructions(6);

        Assert.Contains("discard", instructions);
        Assert.Contains("Never join digits from different readings", instructions);
        Assert.Contains("all 6 digits", instructions);
    }

    [Fact]
    public void The_caller_is_offered_the_keypad_for_the_identifier_and_the_code()
    {
        var instructions = AgentPrompt.Instructions(6);

        Assert.Contains("keypad", AgentPrompt.Greeting);
        Assert.Contains("key it in", instructions);
        Assert.Contains("the key it is printed on", instructions);
        Assert.Contains("keypad", ToolOutcome.CodeSent(6).Guidance);
    }

    [Fact]
    public void The_identifier_is_never_said_back_to_the_caller()
    {
        var instructions = AgentPrompt.Instructions(6);
        var rules = instructions[instructions.IndexOf("# Rules you must never break", StringComparison.Ordinal)..];
        var tool = ToolDispatcher.Tools.Single(t => t.Name == "start_recovery");
        var schema = System.Text.Json.JsonSerializer.Serialize(tool.Parameters);

        Assert.Contains("Never say the account identifier or any character of it", rules);
        Assert.Contains("Never say any character of the identifier", tool.Description);
        Assert.Contains("do not say any character of it", AgentPrompt.KeyedIdentifier);
        Assert.DoesNotContain("read it back one character", instructions);
        Assert.DoesNotContain("read-back", instructions);
        Assert.DoesNotContain("confirmed", tool.Description + schema);
        Assert.Contains("\"required\":[\"account_identifier\"]", schema);
    }

    /// <summary>With no read-back, a misheard identifier shows up as a code that never arrives.</summary>
    [Fact]
    public void An_unclear_identifier_or_a_code_that_never_came_is_asked_for_again_without_saying_what_was_heard()
    {
        var instructions = AgentPrompt.Instructions(6);

        Assert.Contains("say each letter with a word", instructions);
        Assert.Contains("take the first letter of the word", instructions);
        Assert.Contains("Do not say what you heard", instructions);
        Assert.Contains("If the caller says no code has arrived", instructions);
    }

    [Fact]
    public void A_keyed_identifier_is_not_started_twice() =>
        Assert.Contains("do not call start_recovery", AgentPrompt.KeyedIdentifier);

    [Fact]
    public void The_code_tool_asks_for_one_complete_reading()
    {
        var tool = ToolDispatcher.Tools.Single(tool => tool.Name == "submit_verification_code");

        Assert.Contains("one complete reading", tool.Description);
    }

    /// <summary>
    /// The model hears a spoken code, so nothing in the backend can stop it saying one back. The
    /// rule is given everywhere the model reads about codes, with words to say in its place.
    /// </summary>
    [Fact]
    public void The_code_is_never_said_back_to_the_caller()
    {
        var instructions = AgentPrompt.Instructions(6);
        var rules = instructions[instructions.IndexOf("# Rules you must never break", StringComparison.Ordinal)..];
        var tool = ToolDispatcher.Tools.Single(tool => tool.Name == "submit_verification_code");

        Assert.Contains("Never say the verification code or any digit of it", rules);
        Assert.Contains("\"Thank you, checking that now.\"", instructions);
        Assert.Contains("Never say any digit of the code", tool.Description);
        foreach (var outcome in new[] { ToolOutcome.CodeSent(6), ToolOutcome.NeedFullCode(6), ToolOutcome.WrongCode(1), ToolOutcome.WrongCode(null) })
        {
            Assert.Contains("A rule for you, not something to tell the caller: do not say any digit of the code yourself.", outcome.Guidance);
        }

        Assert.Contains("A rule for you, not something to tell the caller: do not say any digit of the code yourself.", AgentPrompt.KeyedCode);
        Assert.Contains("Do not announce this rule", rules);
    }

    [Fact]
    public void A_refused_partial_code_tells_the_agent_to_use_only_the_next_reading()
    {
        var outcome = ToolOutcome.NeedFullCode(6);

        Assert.Equal("need_full_code", outcome.Status);
        Assert.Contains("only that new reading", outcome.Guidance);
    }

    [Fact]
    public void A_letter_given_with_a_word_is_sent_as_the_letter_alone()
    {
        var start = ToolDispatcher.Tools.Single(tool => tool.Name == "start_recovery");

        Assert.Contains("leave the word out", JsonSerializer.Serialize(start.Parameters));
        Assert.Contains("send only that letter, never the word", AgentPrompt.Instructions(6));
        Assert.Contains("leave out any word", ToolOutcome.NeedIdentifier.Guidance);
    }

    /// <summary>Told to ask when unsure, the agent asked for a word with each letter on calls it had heard correctly.</summary>
    [Fact]
    public void The_first_saying_of_the_identifier_is_submitted_rather_than_asked_for_again()
    {
        var instructions = AgentPrompt.Instructions(6);
        var start = ToolDispatcher.Tools.Single(tool => tool.Name == "start_recovery");

        Assert.Contains("call start_recovery straight away with your best hearing", instructions);
        Assert.Contains("even if you are unsure of a letter", instructions);
        Assert.Contains("even if you are unsure of a letter", start.Description);
        Assert.DoesNotContain("if you are unsure of any character", instructions);
        Assert.DoesNotContain("If you are unsure of any character", start.Description);
    }

    [Fact]
    public void A_letter_a_at_the_start_is_not_taken_for_the_word() =>
        Assert.Contains("may begin with the letter A", AgentPrompt.Instructions(6));

    [Fact]
    public void The_caller_is_asked_to_say_so_when_no_code_arrives() =>
        Assert.Contains("tell you if no code arrives", ToolOutcome.CodeSent(6).Guidance);
}
