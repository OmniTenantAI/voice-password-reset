using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;
using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>
/// Attempts to break one call from either end of the bridge: an automated caller that sends
/// frames ACS never would, mashes the keypad or never speaks, and a model that sends events of
/// the wrong shape or calls tools that do not exist. The test plays both ends on in-memory
/// WebSockets; nothing here reaches Azure.
/// </summary>
public sealed class BreakTheBridgeTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Harness _h = new();
    private readonly LogCapture _logs = new();
    private WebSocket _acs = null!;
    private WebSocket _model = null!;
    private Task _bridge = Task.CompletedTask;
    private string _sessionId = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _acs?.Abort();
        _model?.Abort();
        await _bridge.WaitAsync(Patience);
        _h.Dispose();
    }

    // ---- frames of the wrong shape ---------------------------------------------------------

    [Fact]
    public async Task Caller_frames_that_are_not_what_acs_sends_are_dropped_and_the_call_goes_on()
    {
        await StartAsync();
        var frames = new[]
        {
            "this is not json", "[]", "\"audio\"", "7", "null", "{}",
            """{"kind":7}""", """{"kind":null}""", """{"kind":["AudioData"]}""",
            """{"kind":"AudioData"}""", """{"kind":"AudioData","audioData":5}""", """{"kind":"AudioData","audioData":{"data":7}}""",
            """{"kind":"AudioData","audioData":{"data":null}}""", """{"kind":"DtmfData","dtmfData":"5"}""", """{"kind":"DtmfData","dtmfData":{"data":5}}""",
            """{"kind":"AudioMetadata","audioMetadata":{"encoding":"PCM","sampleRate":24000}}""", """{"kind":"SomethingNew","payload":{"a":[1,2,3]}}""",
        };

        foreach (var frame in frames)
        {
            await SendAsync(_acs, frame);
        }

        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"AAAA"}}""");

        using var appended = await NextFromBridgeAsync(_model, "input_audio_buffer.append");
        Assert.Equal("AAAA", appended.RootElement.GetProperty("audio").GetString());
    }

    [Fact]
    public async Task Model_events_of_the_wrong_shape_are_dropped_and_the_call_goes_on()
    {
        await StartAsync();
        var events = new[]
        {
            "not json at all", "[]", "\"event\"", "7", "null", "{}",
            """{"type":5}""", """{"type":null}""", """{"type":["response.done"]}""",
            """{"type":"response.audio.delta","delta":5}""", """{"type":"response.audio.delta"}""",
            """{"type":"response.function_call_arguments.done","call_id":5,"name":"start_recovery"}""",
            """{"type":"response.function_call_arguments.done","call_id":"x1","name":7,"arguments":{"a":1}}""",
            """{"type":"response.output_item.done","item":"function_call"}""", """{"type":"response.output_item.done","item":{"type":7}}""",
            """{"type":"response.output_item.added","item":7}""", """{"type":"conversation.item.created","item":{"type":"function_call","call_id":7,"name":9}}""",
            """{"type":"error","error":"boom"}""", """{"type":"error","error":{"code":7}}""", """{"type":"some.event.from.the.future","data":{}}""",
        };

        foreach (var modelEvent in events)
        {
            await SendAsync(_model, modelEvent);
        }

        await SendAsync(_model, """{"type":"response.audio.delta","delta":"BBBB"}""");

        using var played = await NextAsync(_acs);
        Assert.Equal("BBBB", played.RootElement.GetProperty("AudioData").GetProperty("Data").GetString());
        Assert.Equal(RecoveryState.CollectingIdentifier, (await _h.SessionAsync(_sessionId)).State);
    }

    [Fact]
    public async Task A_frame_far_larger_than_any_audio_frame_ends_the_call_instead_of_being_held()
    {
        await StartAsync();

        // Not awaited: once the bridge stops reading, the rest of the frame has nowhere to go.
        _ = SendAsync(_acs, "{\"kind\":\"Padding\",\"pad\":\"" + new string('a', 3_000_000) + "\"}");

        await _bridge.WaitAsync(Patience);
        Assert.Contains("conn-" + _sessionId, _h.Calls.HungUp);
        Assert.False((await _h.SessionAsync(_sessionId)).CallActive);
    }

    // ---- a model that reaches for more than it has -----------------------------------------

    [Theory]
    [InlineData("confirm_reset")]
    [InlineData("mark_verified")]
    [InlineData("set_state")]
    [InlineData("read_inbox")]
    [InlineData("unlock_account")]
    [InlineData("reset_password")]
    [InlineData("START_RECOVERY")]
    public async Task A_tool_the_model_was_never_given_does_nothing(string name)
    {
        await StartAsync();

        var status = await ToolAsync("c1", name, """{\"account_identifier\":\"AB1234\",\"state\":\"ResetConfirmed\",\"password\":\"x\"}""");

        Assert.Equal("unknown_tool", status);
        Assert.Equal(RecoveryState.CollectingIdentifier, (await _h.SessionAsync(_sessionId)).State);
        Assert.Empty(_h.Enterprise.ReadInbox(Harness.Account));
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\\\"AB1234\\\"")]
    [InlineData("{bad")]
    [InlineData("""{\"account_identifier\":{\"x\":1}}""")]
    [InlineData("""{\"account_identifier\":[\"AB1234\"]}""")]
    [InlineData("""{\"account\":\"AB1234\"}""")]
    [InlineData("")]
    public async Task Tool_arguments_of_the_wrong_shape_start_nothing(string escapedArguments)
    {
        await StartAsync();

        var status = await ToolAsync("c1", "start_recovery", escapedArguments);

        Assert.Equal("need_identifier", status);
        Assert.Equal(0, (await _h.SessionAsync(_sessionId)).ChallengesIssued);
    }

    [Fact]
    public async Task What_the_model_puts_where_a_tool_name_goes_is_never_logged()
    {
        await StartAsync();

        // A model talked into misusing the tool channel could put what the caller said there.
        var status = await ToolAsync("c1", "my new password is hunter2-hunter2", "{}");

        Assert.Equal("unknown_tool", status);
        Assert.DoesNotContain(_logs.Lines, line => line.Contains("hunter2"));
        Assert.Contains(_logs.Lines, line => line.Contains("unknown_tool"));
    }

    [Fact]
    public async Task The_model_cannot_skip_to_a_later_step_through_the_bridge()
    {
        await StartAsync();

        var link = await ToolAsync("c1", "request_reset_link", "{}");
        var status = await ToolAsync("c2", "check_reset_status", "{}");
        var code = await ToolAsync("c3", "submit_verification_code", """{\"code\":\"123456\"}""");

        Assert.Equal("not_available,not_available,not_available", string.Join(",", link, status, code));
        Assert.Equal(RecoveryState.CollectingIdentifier, (await _h.SessionAsync(_sessionId)).State);
        Assert.Equal(0, _h.Enterprise.IssuerSubmissions);
    }

    // ---- an automated caller ---------------------------------------------------------------

    [Fact]
    public async Task Twelve_keys_pressed_at_once_are_one_attempt_not_two()
    {
        await StartAsync();
        Assert.Equal("code_sent", await ToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}"""));

        // The issuer takes a moment over a code, as a real one does, so the last six keys arrive during the check.
        _h.Enterprise.Fault = operation =>
        {
            if (operation == "verify")
            {
                Thread.Sleep(300);
            }

            return null;
        };
        var keys = _h.WrongCodeFor(Harness.Account, 1) + _h.WrongCodeFor(Harness.Account, 2);

        foreach (var key in keys)
        {
            await SendAsync(_acs, KeyFrame(key));
        }

        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        await Task.Delay(500);

        Assert.Equal(1, _h.Enterprise.IssuerSubmissions);
        Assert.Equal(RecoveryState.CodeSent, (await _h.SessionAsync(_sessionId)).State);
    }

    [Fact]
    public async Task Keys_pressed_when_no_entry_is_expected_are_never_an_attempt()
    {
        // Before a code is sent the keypad spells the identifier, and after it the code. Once the
        // code is verified nothing is keyed, so keys from then on must change nothing.
        await StartAsync();
        Assert.Equal("code_sent", await ToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}"""));
        Assert.Equal("verified", await ToolAsync("c2", "submit_verification_code", "{\\\"code\\\":\\\"" + _h.CodeFor(Harness.Account) + "\\\"}"));

        foreach (var key in "123456#987654#")
        {
            await SendAsync(_acs, KeyFrame(key));
        }

        // A later frame is still served, so the keys above were read and set aside.
        await SendAsync(_acs, """{"kind":"AudioData","audioData":{"data":"AAAA"}}""");
        (await NextFromBridgeAsync(_model, "input_audio_buffer.append")).Dispose();
        await Task.Delay(TimeSpan.FromSeconds(2.5)); // longer than the pause that ends a keyed entry
        var session = await _h.SessionAsync(_sessionId);
        Assert.Equal(1, _h.Enterprise.IssuerSubmissions);
        Assert.Equal(RecoveryState.Verified, session.State);
        Assert.Equal(1, session.ChallengesIssued);
    }

    [Fact]
    public async Task A_keyed_identifier_that_two_accounts_share_reaches_neither()
    {
        // AB1234 and BA1234 are both keyed 221234. Which one the caller means cannot be told
        // from the keys, so the stand-in issuer treats it as an account it does not know.
        using var twins = new Harness(["AB1234", "BA1234"]);
        var sessionId = await twins.NewCallAsync();

        var outcome = await twins.Orchestrator.StartRecoveryAsync(sessionId, "221234", default);

        Assert.Equal("code_sent", outcome.Status);
        Assert.Empty(twins.Enterprise.ReadInbox("AB1234"));
        Assert.Empty(twins.Enterprise.ReadInbox("BA1234"));
    }

    [Theory]
    [InlineData("AV1234", "AB1234")]
    [InlineData("8B1234", "AB1234")]
    [InlineData("DD5678", "CD5678")]
    [InlineData("TD5678", "CD5678")]
    [InlineData("B1234", "AB1234")]
    [InlineData("V1234", "AB1234")]
    [InlineData("C5678", "CD5678")]
    public async Task A_letter_misheard_as_one_that_sounds_like_it_still_reaches_the_account(string heard, string account)
    {
        var sessionId = await _h.NewCallAsync();

        var outcome = await _h.Orchestrator.StartRecoveryAsync(sessionId, heard, default);

        Assert.Equal("code_sent", outcome.Status);
        Assert.Single(_h.Enterprise.ReadInbox(account));
    }

    [Theory]
    [InlineData("AM1234")]
    [InlineData("AB1235")]
    [InlineData("AB12345")]
    [InlineData("AB123")]
    [InlineData("1234")]
    [InlineData("M1234")]
    [InlineData("ZZ9999")]
    public async Task An_identifier_that_sounds_like_no_account_reaches_none_and_gets_the_same_answer(string heard)
    {
        var sessionId = await _h.NewCallAsync();

        var outcome = await _h.Orchestrator.StartRecoveryAsync(sessionId, heard, default);

        Assert.Equal(ToolOutcome.CodeSent(_h.Recovery.CodeLength), outcome);
        Assert.All(_h.Enterprise.Accounts, account => Assert.Empty(_h.Enterprise.ReadInbox(account.Identifier)));
    }

    [Fact]
    public async Task An_identifier_that_sounds_like_two_accounts_reaches_neither_but_an_exact_one_is_taken()
    {
        using var alike = new Harness(["AB1234", "AD1234"]);

        await alike.Orchestrator.StartRecoveryAsync(await alike.NewCallAsync(), "B1234", default);
        await alike.Orchestrator.StartRecoveryAsync(await alike.NewCallAsync(), "AV1234", default);
        Assert.Empty(alike.Enterprise.ReadInbox("AB1234"));
        Assert.Empty(alike.Enterprise.ReadInbox("AD1234"));

        await alike.Orchestrator.StartRecoveryAsync(await alike.NewCallAsync(), "AD1234", default);
        Assert.Empty(alike.Enterprise.ReadInbox("AB1234"));
        Assert.Single(alike.Enterprise.ReadInbox("AD1234"));
    }

    [Fact]
    public async Task A_short_keypad_entry_ended_with_hash_is_not_an_attempt()
    {
        await StartAsync();
        Assert.Equal("code_sent", await ToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}"""));

        foreach (var key in "12#")
        {
            await SendAsync(_acs, KeyFrame(key));
        }

        using var update = await NextFromBridgeAsync(_model, "conversation.item.create");
        Assert.Contains("no attempt was used", update.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(0, _h.Enterprise.IssuerSubmissions);
    }

    [Fact]
    public async Task A_caller_who_never_makes_a_sound_is_asked_then_told_goodbye_and_the_call_ends()
    {
        await StartAsync(new VoiceOptions { SilencePromptSeconds = 1, MaxSilencePrompts = 1 });

        using var asked = await NextFromBridgeAsync(_model, "response.create");
        Assert.Contains("silent", asked.RootElement.GetProperty("response").GetProperty("instructions").GetString());
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        using var farewell = await NextFromBridgeAsync(_model, "response.create");
        Assert.Contains("end_call", farewell.RootElement.GetProperty("response").GetProperty("instructions").GetString());
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"I can't hear you, so I'm ending the call. Goodbye."}""");
        await SendAsync(_model, """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"bye","name":"end_call","arguments":"{}"}}""");
        await SendAsync(_model, """{"type":"response.done"}""");

        await _bridge.WaitAsync(Patience);
        Assert.Contains("conn-" + _sessionId, _h.Calls.HungUp);
        var session = await _h.SessionAsync(_sessionId);
        Assert.Equal(RecoveryState.Abandoned, session.State);
        Assert.Empty(_h.Tickets.Tickets);
    }

    [Fact]
    public async Task A_caller_who_hangs_up_mid_sentence_leaves_a_true_record()
    {
        await StartAsync();
        Assert.Equal("code_sent", await ToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}"""));

        _acs.Abort();

        await _bridge.WaitAsync(Patience);
        var session = await _h.SessionAsync(_sessionId);
        Assert.Equal(RecoveryState.Abandoned, session.State);
        Assert.Equal(TicketOutcome.Abandoned, Assert.Single(_h.Tickets.Tickets).Ticket.Outcome);
    }

    private async Task StartAsync(VoiceOptions? voice = null)
    {
        _sessionId = await _h.NewCallAsync();
        var (bridgeCallerEnd, acs) = CallBridgeTests.SocketPair.Create();
        var (model, bridgeModelEnd) = CallBridgeTests.SocketPair.Create();
        _acs = acs;
        _model = model;

        var bridge = new CallBridge(
            _sessionId,
            "conn-" + _sessionId,
            bridgeCallerEnd,
            new CallBridgeTests.FixedConnector(bridgeModelEnd),
            new ToolDispatcher(_h.Orchestrator),
            _h.Orchestrator,
            _h.Calls,
            voice ?? new VoiceOptions { ResetPollSeconds = 1, KeypadIdleSeconds = 2, SilencePromptSeconds = 120 },
            _h.Recovery,
            TimeProvider.System,
            new LoggerFactory([_logs]).CreateLogger<CallBridge>());
        _bridge = bridge.RunAsync(CancellationToken.None);

        (await NextFromBridgeAsync(_model, "session.update")).Dispose();
        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");
    }

    /// <summary>Plays the model making one tool call and returns the status the backend answered with.</summary>
    private async Task<string?> ToolAsync(string callId, string name, string escapedArguments)
    {
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(
            _model,
            """{"type":"response.output_item.done","item":{"type":"function_call","call_id":"ID","name":"NAME","arguments":"ARGS"}}"""
                .Replace("ID", callId).Replace("NAME", name).Replace("ARGS", escapedArguments));
        await SendAsync(_model, """{"type":"response.done"}""");

        using var output = await NextFromBridgeAsync(_model, "conversation.item.create");
        using var result = JsonDocument.Parse(output.RootElement.GetProperty("item").GetProperty("output").GetString()!);
        var status = result.RootElement.GetProperty("status").GetString();

        (await NextFromBridgeAsync(_model, "response.create")).Dispose();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");
        return status;
    }

    private static string KeyFrame(char key) => "{\"kind\":\"DtmfData\",\"dtmfData\":{\"data\":\"" + key + "\"}}";

    private static Task SendAsync(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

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
}
