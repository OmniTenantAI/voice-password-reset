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
    public void A_keyed_identifier_is_not_read_back_or_started_twice()
    {
        Assert.Contains("do not read it back", AgentPrompt.KeyedIdentifier);
        Assert.Contains("do not call start_recovery", AgentPrompt.KeyedIdentifier);
    }

    [Fact]
    public void The_code_tool_asks_for_one_complete_reading()
    {
        var tool = ToolDispatcher.Tools.Single(tool => tool.Name == "submit_verification_code");

        Assert.Contains("one complete reading", tool.Description);
    }

    [Fact]
    public void A_refused_partial_code_tells_the_agent_to_use_only_the_next_reading()
    {
        var outcome = ToolOutcome.NeedFullCode(6);

        Assert.Equal("need_full_code", outcome.Status);
        Assert.Contains("only that new reading", outcome.Guidance);
    }
}
