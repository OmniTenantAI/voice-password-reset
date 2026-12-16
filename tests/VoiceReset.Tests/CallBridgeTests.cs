using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;
using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>
/// The bridge between two in-memory WebSockets: the test plays ACS on one and the speech model
/// on the other. This pins the wire messages and the routing; it is not a test against Azure.
/// </summary>
public sealed class CallBridgeTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Harness _h = new();
    private WebSocket _acs = null!;
    private WebSocket _model = null!;
    private Task _bridge = null!;
    private string _sessionId = null!;
    private readonly VoiceOptions _voice = new() { ResetPollSeconds = 1, KeypadIdleSeconds = 1, ClosingAnswerSeconds = 1, ConnectSeconds = 1 };

    public async Task InitializeAsync()
    {
        _sessionId = await _h.NewCallAsync();
        var (bridgeCallerEnd, acs) = SocketPair.Create();
        var (model, bridgeModelEnd) = SocketPair.Create();
        _acs = acs;
        _model = model;

        var bridge = new CallBridge(
            _sessionId,
            "conn-" + _sessionId,
            bridgeCallerEnd,
            new FixedConnector(bridgeModelEnd),
            new ToolDispatcher(_h.Orchestrator),
            _h.Orchestrator,
            _h.Calls,
            _voice,
            _h.Recovery,
            TimeProvider.System,
            NullLogger<CallBridge>.Instance);
        _bridge = bridge.RunAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        _acs.Abort();
        _model.Abort();
        await _bridge.WaitAsync(Patience);
        _h.Dispose();
    }

    [Fact]
    public async Task The_session_is_configured_with_the_tools_and_no_transcription_then_greets_with_fixed_text()
    {
        using var update = await NextFromBridgeAsync(_model, "session.update");
        var session = update.RootElement.GetProperty("session");

        var toolNames = session.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Assert.Equal(ToolDispatcher.Tools.Select(t => t.Name), toolNames);
        Assert.False(session.TryGetProperty("input_audio_transcription", out _));
        Assert.Equal(800, session.GetProperty("turn_detection").GetProperty("prefix_padding_ms").GetInt32()); // a quiet first letter is kept
        Assert.Contains("Never ask for", session.GetProperty("instructions").GetString());

        // No tool lets the model name a session, and only the first names an account.
        foreach (var tool in session.GetProperty("tools").EnumerateArray())
        {
            var properties = tool.GetProperty("parameters").GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();
            Assert.DoesNotContain(properties, p => p.Contains("session"));
            if (tool.GetProperty("name").GetString() != "start_recovery")
            {
                Assert.DoesNotContain(properties, p => p.Contains("account"));
            }
        }

        using var greeting = await NextFromBridgeAsync(_model, "response.create");
        Assert.Equal(
            AgentPrompt.Greeting,
            greeting.RootElement.GetProperty("response").GetProperty("pre_generated_assistant_message")
                .GetProperty("content")[0].GetProperty("text").GetString());
    }

    /// <summary>Seen live: the voice service left one connection in four hanging for 21 seconds and then refused it, and the caller heard silence, then a hang-up.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_voice_connection_that_fails_or_hangs_once_is_tried_again_and_the_caller_is_greeted(bool hangs)
    {
        var (model, bridgeModelEnd) = SocketPair.Create();
        var connector = new FlakyConnector(failures: 1, bridgeModelEnd, hangs);
        var (sessionId, _, bridge) = await StartAsync(connector);

        using var greeting = await NextFromBridgeAsync(model, "response.create");

        Assert.Equal(
            AgentPrompt.Greeting,
            greeting.RootElement.GetProperty("response").GetProperty("pre_generated_assistant_message")
                .GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(2, connector.Attempts);
        Assert.DoesNotContain("conn-" + sessionId, _h.Calls.HungUp);
        model.Abort();
        await bridge.WaitAsync(Patience);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_voice_service_that_stays_down_is_tried_five_times_then_the_call_is_hung_up(bool hangs)
    {
        var (_, unused) = SocketPair.Create();
        var connector = new FlakyConnector(failures: int.MaxValue, unused, hangs);
        var (sessionId, _, bridge) = await StartAsync(connector);

        await bridge.WaitAsync(Patience);

        Assert.Equal(5, connector.Attempts);
        Assert.Contains("conn-" + sessionId, _h.Calls.HungUp);
    }

    [Fact]
    public async Task A_slow_voice_connection_is_still_used_when_it_opens_before_the_ones_started_after_it()
    {
        var (model, bridgeModelEnd) = SocketPair.Create();
        var connector = new SlowThenHungConnector(TimeSpan.FromSeconds(2.5), bridgeModelEnd);
        var (_, _, bridge) = await StartAsync(connector);

        (await NextFromBridgeAsync(model, "response.create")).Dispose();

        Assert.Equal(3, connector.Attempts);
        await UntilAsync(() => Task.FromResult(connector.GivenUp == 2));
        model.Abort();
        await bridge.WaitAsync(Patience);
    }

    private async Task<(string SessionId, WebSocket Caller, Task Bridge)> StartAsync(IVoiceConnector connector)
    {
        var sessionId = await _h.NewCallAsync();
        var (bridgeCallerEnd, caller) = SocketPair.Create();
        var bridge = new CallBridge(
            sessionId, "conn-" + sessionId, bridgeCallerEnd, connector, new ToolDispatcher(_h.Orchestrator), _h.Orchestrator,
            _h.Calls, _voice, _h.Recovery, TimeProvider.System, NullLogger<CallBridge>.Instance);
        return (sessionId, caller, bridge.RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Audio_passes_both_ways_and_a_caller_interruption_flushes_playback()
    {
        await FinishGreetingAsync();

        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"AAAA","silent":false}}""");
        using var appended = await NextFromBridgeAsync(_model, "input_audio_buffer.append");
        Assert.Equal("AAAA", appended.RootElement.GetProperty("audio").GetString());

        await SendAsync(_model, """{"type":"response.audio.delta","delta":"BBBB"}""");
        using var played = await NextAsync(_acs);
        Assert.Equal("AudioData", played.RootElement.GetProperty("Kind").GetString());
        Assert.Equal("BBBB", played.RootElement.GetProperty("AudioData").GetProperty("Data").GetString());

        await SendAsync(_model, """{"type":"input_audio_buffer.speech_started"}""");
        using var stopped = await NextAsync(_acs);
        Assert.Equal("StopAudio", stopped.RootElement.GetProperty("Kind").GetString());
    }

    [Fact]
    public async Task A_tool_call_reaches_the_backend_once_and_only_its_outcome_goes_back()
    {
        await FinishGreetingAsync();

        // The same call is announced by two events; it must run once.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"c1","name":"start_recovery"}}""");
        await SendAsync(_model, """{"type":"response.function_call_arguments.done","call_id":"c1","arguments":"{\"account_identifier\":\"A B 1 2 3 4\"}"}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c1","name":"start_recovery","arguments":"{\"account_identifier\":\"A B 1 2 3 4\"}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        using var output = await NextFromBridgeAsync(_model, "conversation.item.create");
        var item = output.RootElement.GetProperty("item");
        Assert.Equal("function_call_output", item.GetProperty("type").GetString());
        Assert.Equal("c1", item.GetProperty("call_id").GetString());
        using var result = JsonDocument.Parse(item.GetProperty("output").GetString()!);
        Assert.Equal("code_sent", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(["status", "guidance"], result.RootElement.EnumerateObject().Select(p => p.Name));

        using var next = await NextFromBridgeAsync(_model, "response.create");
        Assert.False(next.RootElement.TryGetProperty("response", out _));
        Assert.Single(_h.Enterprise.ReadInbox(Harness.Account));
        Assert.Equal(1, (await _h.SessionAsync(_sessionId)).ChallengesIssued);
    }

    [Fact]
    public async Task A_code_entered_on_the_keypad_is_submitted_by_the_backend()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");

        foreach (var digit in _h.CodeFor(Harness.Account))
        {
            await SendAsync(_acs, """{"kind":"DtmfData","dtmfData":{"data":"DIGIT"}}""".Replace("DIGIT", digit.ToString()));
        }

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        var instructions = update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("keypad", instructions);
        Assert.Contains("The code was accepted", instructions);
        Assert.Equal(RecoveryState.Verified, (await _h.SessionAsync(_sessionId)).State);
    }

    [Fact]
    public async Task A_keyed_result_stays_in_the_conversation_for_any_later_answer()
    {
        // Told only in the instructions of one response, the result is gone when the model answers
        // something else: a caller whose code was accepted was asked for the code again.
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");

        await KeyAsync(_h.CodeFor(Harness.Account));

        using var added = await NextFromBridgeAsync(_model, "conversation.item.create");
        var item = added.RootElement.GetProperty("item");
        Assert.Equal("message", item.GetProperty("type").GetString());
        Assert.Equal("system", item.GetProperty("role").GetString());
        Assert.Contains("The code was accepted", item.GetProperty("content")[0].GetProperty("text").GetString());
        using var asked = await NextFromBridgeAsync(_model, "response.create");
        Assert.False(asked.RootElement.TryGetProperty("response", out _)); // the standing instructions stay in force
    }

    [Fact]
    public async Task The_model_does_not_hear_the_tones_of_the_keypad()
    {
        await FinishGreetingAsync();

        await KeyAsync("2");
        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"BBBB","silent":false}}""");

        (await NextFromBridgeAsync(_model, "input_audio_buffer.clear")).Dispose();
        using var during = await NextFromBridgeAsync(_model, "input_audio_buffer.append");
        Assert.Equal("AAAA", during.RootElement.GetProperty("audio").GetString()); // silence of the same length

        await Task.Delay(TimeSpan.FromSeconds(1.3));
        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"BBBB","silent":false}}""");
        using var after = await NextFromBridgeAsync(_model, "input_audio_buffer.append");
        Assert.Equal("BBBB", after.RootElement.GetProperty("audio").GetString());
    }

    [Fact]
    public async Task Keys_left_over_from_an_abandoned_entry_are_not_joined_to_the_next_one()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        var code = _h.CodeFor(Harness.Account);

        foreach (var digit in code[..3])
        {
            await SendAsync(_acs, """{"kind":"DtmfData","dtmfData":{"data":"DIGIT"}}""".Replace("DIGIT", digit.ToString()));
        }

        await Task.Delay(TimeSpan.FromSeconds(1.5)); // the caller stops, then starts again from the first digit
        foreach (var digit in code)
        {
            await SendAsync(_acs, """{"kind":"DtmfData","dtmfData":{"data":"DIGIT"}}""".Replace("DIGIT", digit.ToString()));
        }

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Contains("The code was accepted", update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(1, _h.Enterprise.IssuerSubmissions);
    }

    [Fact]
    public async Task An_identifier_keyed_in_and_ended_with_pound_starts_the_recovery_without_the_model()
    {
        await FinishGreetingAsync();

        await KeyAsync(KeyedAccount + "#");

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        var instructions = update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("on the keypad", instructions);
        Assert.Contains("verification code is on its way", instructions);
        Assert.Equal(RecoveryState.CodeSent, (await _h.SessionAsync(_sessionId)).State);
        Assert.Single(_h.Enterprise.ReadInbox(Harness.Account));
    }

    [Fact]
    public async Task An_identifier_keyed_in_without_pound_is_taken_after_a_pause()
    {
        await FinishGreetingAsync();

        await KeyAsync(KeyedAccount);

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Contains("verification code is on its way", update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Single(_h.Enterprise.ReadInbox(Harness.Account));
        Assert.Equal(1, (await _h.SessionAsync(_sessionId)).ChallengesIssued);
    }

    [Fact]
    public async Task Star_discards_a_keyed_identifier_so_the_caller_can_start_again()
    {
        await FinishGreetingAsync();

        await KeyAsync("999*" + KeyedAccount + "#");

        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        var session = await _h.SessionAsync(_sessionId);
        Assert.Equal(KeyedAccount, session.AccountIdentifier);
        Assert.Equal(1, session.ChallengesIssued);
        Assert.Single(_h.Enterprise.ReadInbox(Harness.Account));
    }

    [Fact]
    public async Task The_identifier_and_the_code_can_both_be_keyed_in()
    {
        await FinishGreetingAsync();
        await KeyAsync(KeyedAccount + "#");
        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        await KeyAsync(_h.CodeFor(Harness.Account));

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Contains("The code was accepted", update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(RecoveryState.Verified, (await _h.SessionAsync(_sessionId)).State);
    }

    [Fact]
    public async Task A_keyed_identifier_no_account_has_gets_the_same_answer_and_no_code()
    {
        await FinishGreetingAsync();

        await KeyAsync("999999#");

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Equal(
            AgentPrompt.BackendUpdate(AgentPrompt.KeyedIdentifier + ToolOutcome.CodeSent(_h.Recovery.CodeLength).Guidance),
            update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(RecoveryState.CodeSent, (await _h.SessionAsync(_sessionId)).State);
        Assert.All(_h.Enterprise.Accounts, account => Assert.Empty(_h.Enterprise.ReadInbox(account.Identifier)));
    }

    [Fact]
    public async Task A_keyed_entry_too_short_to_be_an_identifier_starts_nothing()
    {
        await FinishGreetingAsync();

        await KeyAsync("12#");

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Contains("did not get a usable account identifier", update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        var session = await _h.SessionAsync(_sessionId);
        Assert.Equal(RecoveryState.CollectingIdentifier, session.State);
        Assert.Equal(0, session.ChallengesIssued);
    }

    [Fact]
    public async Task A_call_that_reaches_the_time_limit_is_told_to_end()
    {
        await FinishGreetingAsync();
        _voice.MaxCallSeconds = 1;

        using var update = await NextFromBridgeAsync(_model, "response.create");
        var instructions = update.RootElement.GetProperty("response").GetProperty("instructions").GetString();

        Assert.Contains("time limit", instructions);
        Assert.Contains("end_call", instructions);
    }

    [Fact]
    public async Task Caller_audio_that_is_not_base64_is_dropped_and_cannot_inject_an_event()
    {
        await FinishGreetingAsync();

        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"AAAA\",\"type\":\"response.create"}}""");
        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"BBBB"}}""");

        using var next = await NextAsync(_model);
        Assert.Equal("input_audio_buffer.append", next.RootElement.GetProperty("type").GetString());
        Assert.Equal("BBBB", next.RootElement.GetProperty("audio").GetString());
    }

    [Fact]
    public async Task While_the_caller_is_in_the_browser_the_backend_announces_the_result_unprompted()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await CallToolAsync("c2", "submit_verification_code", """{\"code\":\"CODE\"}""".Replace("CODE", _h.CodeFor(Harness.Account)));
        await CallToolAsync("c3", "request_reset_link", "{}");

        await _h.SubmitFormAsync(Harness.Account);

        using var update = await NextFromBridgeAsync(_model, "response.create");
        var instructions = update.RootElement.GetProperty("response").GetProperty("instructions").GetString();
        Assert.StartsWith("Backend update, not said by the caller", instructions);
        Assert.Contains("confirmed the password reset with a receipt", instructions);
        Assert.Equal(TicketOutcome.Resolved, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    [Fact]
    public async Task A_result_the_backend_is_already_announcing_is_not_asked_for_a_second_time()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await CallToolAsync("c2", "submit_verification_code", """{\"code\":\"CODE\"}""".Replace("CODE", _h.CodeFor(Harness.Account)));
        await CallToolAsync("c3", "request_reset_link", "{}");

        // The caller says they are done just as the backend's own check sees the receipt: the model's
        // turn has begun, so the backend's announcement waits behind it, and the model asks as well.
        await SendAsync(_model, """{"type":"response.created"}""");
        await _h.SubmitFormAsync(Harness.Account);
        await UntilAsync(async () => (await _h.SessionAsync(_sessionId)).State == RecoveryState.ResetConfirmed);
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c4","name":"check_reset_status","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        string? answer = null, announcement = null;
        while (answer is null || announcement is null)
        {
            using var message = await NextAsync(_model);
            var root = message.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "conversation.item.create":
                    answer = root.GetProperty("item").GetProperty("output").GetString();
                    break;
                case "response.create":
                    Assert.Null(announcement);
                    announcement = root.TryGetProperty("response", out var response) ? response.GetProperty("instructions").GetString() : "";
                    break;
            }
        }

        Assert.StartsWith("Backend update, not said by the caller", announcement);
        Assert.Contains("confirmed the password reset with a receipt", announcement);
        Assert.Contains("reset_confirmed", answer);

        // The announcement is spoken and the model ends the call in the same turn. Nothing else was asked of it.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Your password reset is complete. Goodbye."}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        await _bridge.WaitAsync(Patience);

        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));
        Assert.Contains("backend update", answer); // the model's own check is pointed at the announcement
        Assert.Equal(TicketOutcome.Resolved, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    [Fact]
    public async Task A_closing_the_model_has_spoken_is_not_asked_for_again_when_it_also_checks_for_itself()
    {
        await TakeTheCallToAConfirmedResetAsync();

        // Told the result by the backend, the model says it and the goodbye, and in the same turn
        // makes its own check. That check's answer must not have it say the closing again.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Your password reset is complete. Goodbye."}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c4","name":"check_reset_status","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));

        // The goodbye was said, so the call ends without waiting for the model to call end_call.
        await _bridge.WaitAsync(Patience);
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task Once_the_goodbye_of_a_closed_request_is_said_the_caller_is_no_longer_heard()
    {
        await TakeTheCallToAConfirmedResetAsync();

        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Your password reset is complete. Goodbye."}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        (await NextFromBridgeAsync(_model, "conversation.item.create")).Dispose(); // end_call has been handled

        // The goodbye is still playing when the caller says "thanks, bye" over it. Nothing they say
        // can change a closed request, and an answer would be a second goodbye.
        var halfSecond = new string('A', 32000);
        await SendAsync(_model, """{"type":"response.audio.delta","delta":"AUDIO"}""".Replace("AUDIO", halfSecond));
        (await NextAsync(_acs)).Dispose();
        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"AAAA"}}""");
        await SendAsync(_model, """{"type":"input_audio_buffer.speech_started"}""");
        (await NextAsync(_acs)).Dispose(); // playback flushed
        await SendAsync(_model, """{"type":"response.done"}""");

        var rest = await RestFromBridgeAsync(_model);
        Assert.DoesNotContain("input_audio_buffer.append", rest);
        Assert.DoesNotContain("response.create", rest);

        // A late "the caller is speaking" does not reopen the call either.
        await _bridge.WaitAsync(Patience);
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task A_result_the_model_is_already_telling_the_caller_is_not_asked_for_again_by_its_own_check()
    {
        await TakeTheCallToAConfirmedResetAsync();

        // The model reads the result and the ticket out, offers to repeat it, and in the same turn
        // checks for itself. It is waiting for the caller's answer: the check must not make it speak.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Your password reset is complete. The ticket is T K T 1 0 0 1. Would you like me to repeat it?"}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c4","name":"check_reset_status","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        (await NextFromBridgeAsync(_model, "conversation.item.create")).Dispose();

        // The caller says no, and the model's answer to that is the goodbye.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Goodbye."}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        await _bridge.WaitAsync(Patience);

        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task A_model_that_only_checks_when_told_the_result_is_asked_to_speak()
    {
        await TakeTheCallToAConfirmedResetAsync();

        // Told the result, the model says nothing and makes its own check: the caller is still to be told.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c4","name":"check_reset_status","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        using var answer = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Contains("confirmed the password reset with a receipt", answer.RootElement.GetProperty("item").GetProperty("output").GetString());
        using var followUp = await NextFromBridgeAsync(_model, "response.create");
        Assert.False(followUp.RootElement.TryGetProperty("response", out _));
    }

    [Fact]
    public async Task A_closed_call_that_goes_quiet_without_a_goodbye_is_told_once_to_finish()
    {
        await TakeTheCallToAConfirmedResetAsync();

        // The model offers to repeat the ticket and the caller never answers, or it talked past the
        // result altogether. Either way the line is quiet and nobody has said goodbye.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Would you like me to repeat that?"}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        using var again = await NextFromBridgeAsync(_model, "response.create");
        var instructions = again.RootElement.GetProperty("response").GetProperty("instructions").GetString();
        Assert.StartsWith("Backend update, not said by the caller: The caller has not answered.", instructions);

        // It still does not say goodbye. It is not told a second time: the line stays quiet, and
        // the service says the goodbye itself before the call is ended.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"One moment."}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        await TheBridgeSaysGoodbyeItselfAsync();
        await _bridge.WaitAsync(Patience);

        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task A_model_that_ends_the_call_without_saying_goodbye_has_one_said_for_it()
    {
        await TakeTheCallToAConfirmedResetAsync();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Your reset is complete. Would you like me to repeat the ticket?"}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        (await NextFromBridgeAsync(_model, "response.create")).Dispose(); // the caller has not answered

        // Told to say goodbye and end the call, the model ends the call without a word.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        (await NextFromBridgeAsync(_model, "conversation.item.create")).Dispose(); // end_call has been handled

        await TheBridgeSaysGoodbyeItselfAsync();
        await _bridge.WaitAsync(Patience);

        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task A_goodbye_the_voice_service_never_speaks_does_not_keep_the_call_open()
    {
        await TakeTheCallToAConfirmedResetAsync();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        using var farewell = await NextFromBridgeAsync(_model, "response.create");
        Assert.Contains(AgentPrompt.Farewell, farewell.RootElement.GetRawText());

        // Nothing comes back. The call is ended all the same, and the goodbye is not asked for twice.
        await _bridge.WaitAsync(Patience);
        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    /// <summary>The service asks for its own fixed goodbye, the call stays up while it is spoken, and it is played.</summary>
    private async Task TheBridgeSaysGoodbyeItselfAsync()
    {
        using var farewell = await NextFromBridgeAsync(_model, "response.create");
        var message = farewell.RootElement.GetProperty("response").GetProperty("pre_generated_assistant_message");
        Assert.Equal(AgentPrompt.Farewell, message.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Empty(_h.Calls.HungUp);

        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Thank you for calling. Goodbye."}""");
        await SendAsync(_model, """{"type":"response.done"}""");
    }

    /// <summary>The whole journey up to the backend's own check seeing the receipt and telling the model.</summary>
    private async Task TakeTheCallToAConfirmedResetAsync()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await CallToolAsync("c2", "submit_verification_code", """{\"code\":\"CODE\"}""".Replace("CODE", _h.CodeFor(Harness.Account)));
        await CallToolAsync("c3", "request_reset_link", "{}");
        await _h.SubmitFormAsync(Harness.Account);

        using var update = await NextFromBridgeAsync(_model, "response.create");
        Assert.Contains("confirmed the password reset with a receipt", update.RootElement.GetProperty("response").GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task Nothing_is_asked_of_the_model_after_end_call_even_by_a_request_that_was_waiting()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await CallToolAsync("c2", "submit_verification_code", """{\"code\":\"CODE\"}""".Replace("CODE", _h.CodeFor(Harness.Account)));
        await CallToolAsync("c3", "request_reset_link", "{}");

        // The model is already saying goodbye when the backend's announcement joins the queue behind it.
        await SendAsync(_model, """{"type":"response.created"}""");
        await _h.SubmitFormAsync(Harness.Account);
        await UntilAsync(async () => (await _h.SessionAsync(_sessionId)).State == RecoveryState.ResetConfirmed);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Goodbye."}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        await _bridge.WaitAsync(Patience);

        Assert.DoesNotContain("response.create", await RestFromBridgeAsync(_model));
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task End_call_hangs_up_and_records_that_the_call_ended()
    {
        await FinishGreetingAsync();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        await _bridge.WaitAsync(Patience);

        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
        Assert.False((await _h.SessionAsync(_sessionId)).CallActive);
    }

    [Fact]
    public async Task End_call_waits_for_goodbye_audio_that_arrives_after_it_before_hanging_up()
    {
        await FinishGreetingAsync();
        var started = DateTime.UtcNow;

        // The speech service synthesises the goodbye separately from the model's text, so the tool
        // call can arrive while most of the audio is still to come.
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"Goodbye."}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"c9","name":"end_call","arguments":"{}"}}""");
        (await NextFromBridgeAsync(_model, "conversation.item.create")).Dispose(); // end_call has been handled
        var halfSecond = new string('A', 32000); // 24000 bytes of PCM 24 kHz 16-bit mono
        for (var i = 0; i < 6; i++)
        {
            await SendAsync(_model, """{"type":"response.audio.delta","delta":"AUDIO"}""".Replace("AUDIO", halfSecond));
            (await NextAsync(_acs)).Dispose();
        }

        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(_bridge.IsCompleted, "The call was hung up while the goodbye was still playing.");
        Assert.Empty(_h.Calls.HungUp);

        await SendAsync(_model, """{"type":"response.done"}""");
        await _bridge.WaitAsync(Patience);

        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(3), "The call was hung up before three seconds of goodbye could play.");
        Assert.Equal(["conn-" + _sessionId], _h.Calls.HungUp);
    }

    [Fact]
    public async Task A_dropped_call_ends_the_bridge_and_closes_the_session_truthfully()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");

        _acs.Abort(); // the caller hangs up mid-verification
        await _bridge.WaitAsync(Patience);

        Assert.Equal(RecoveryState.Abandoned, (await _h.SessionAsync(_sessionId)).State);
        Assert.Equal(TicketOutcome.Abandoned, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    private async Task FinishGreetingAsync()
    {
        (await NextFromBridgeAsync(_model, "session.update")).Dispose();
        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");
    }

    /// <summary>Plays the model making one tool call, and waits for the backend's answer to come back.</summary>
    private async Task CallToolAsync(string callId, string name, string escapedArguments)
    {
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(
            _model,
            """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"ID","name":"NAME","arguments":"ARGS"}}"""
                .Replace("ID", callId).Replace("NAME", name).Replace("ARGS", escapedArguments));
        await SendAsync(_model, """{"type":"response.done"}""");
        (await NextFromBridgeAsync(_model, "conversation.item.create")).Dispose();
        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");
    }

    /// <summary>AB1234 as a caller keys it: each letter by the key it is printed on.</summary>
    private const string KeyedAccount = "221234";

    private async Task KeyAsync(string keys)
    {
        foreach (var key in keys)
        {
            await SendAsync(_acs, """{"kind":"DtmfData","dtmfData":{"data":"KEY"}}""".Replace("KEY", key.ToString()));
        }
    }

    private static Task SendAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonDocument> NextFromBridgeAsync(WebSocket socket, string type)
    {
        while (true)
        {
            var message = await NextAsync(socket);
            if (message.RootElement.GetProperty("type").GetString() == type)
            {
                return message;
            }

            message.Dispose();
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }

    /// <summary>The type of each message the bridge has sent and the test has not yet read, once the bridge has ended.</summary>
    private static async Task<List<string?>> RestFromBridgeAsync(WebSocket socket)
    {
        var types = new List<string?>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var chunk = new byte[8192];
        try
        {
            while (true)
            {
                using var buffer = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(chunk, timeout.Token);
                    buffer.Write(chunk, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                using var message = JsonDocument.Parse(buffer.ToArray());
                types.Add(message.RootElement.GetProperty("type").GetString());
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            // The bridge has gone: everything it sent has been read.
        }

        return types;
    }

    private static async Task<JsonDocument> NextAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(Patience);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(chunk, timeout.Token);
            buffer.Write(chunk, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return JsonDocument.Parse(buffer.ToArray());
    }

    internal sealed class FixedConnector(WebSocket socket) : IVoiceConnector
    {
        public Task<WebSocket> ConnectAsync(CancellationToken ct) => Task.FromResult(socket);
    }

    /// <summary>The first connection opens after a while; any later one hangs until it is given up.</summary>
    private sealed class SlowThenHungConnector(TimeSpan slow, WebSocket socket) : IVoiceConnector
    {
        private int _givenUp;

        public int Attempts { get; private set; }

        public int GivenUp => Volatile.Read(ref _givenUp);

        public async Task<WebSocket> ConnectAsync(CancellationToken ct)
        {
            if (++Attempts == 1)
            {
                await Task.Delay(slow, ct);
                return socket;
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _givenUp);
                throw;
            }

            throw new InvalidOperationException();
        }
    }

    private sealed class FlakyConnector(int failures, WebSocket socket, bool hangs) : IVoiceConnector
    {
        public int Attempts { get; private set; }

        public async Task<WebSocket> ConnectAsync(CancellationToken ct)
        {
            if (++Attempts > failures)
            {
                return socket;
            }

            if (hangs)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            throw new WebSocketException(WebSocketError.Faulted);
        }
    }

    internal static class SocketPair
    {
        public static (WebSocket First, WebSocket Second) Create()
        {
            var toFirst = new Pipe();
            var toSecond = new Pipe();
            var first = WebSocket.CreateFromStream(
                new Duplex(toFirst.Reader.AsStream(), toSecond.Writer.AsStream()), isServer: true, null, Timeout.InfiniteTimeSpan);
            var second = WebSocket.CreateFromStream(
                new Duplex(toSecond.Reader.AsStream(), toFirst.Writer.AsStream()), isServer: false, null, Timeout.InfiniteTimeSpan);
            return (first, second);
        }
    }

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            read.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            read.ReadAsync(buffer, offset, count, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await write.WriteAsync(buffer, cancellationToken);
            await write.FlushAsync(cancellationToken);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await write.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
            await write.FlushAsync(cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);

        public override void Write(byte[] buffer, int offset, int count)
        {
            write.Write(buffer, offset, count);
            write.Flush();
        }

        public override void Flush() => write.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                read.Dispose();
                write.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
