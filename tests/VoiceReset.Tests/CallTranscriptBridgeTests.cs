using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Voice;

namespace VoiceReset.Tests;

/// <summary>
/// The bridge with a transcript to keep: what it asks the speech service for, what it writes
/// down from each side of the call, and that none of it is logged. The test plays ACS on one
/// socket and the speech model on the other, as <see cref="CallBridgeTests"/> does.
/// </summary>
public sealed class CallTranscriptBridgeTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Harness _h = new();
    private readonly LogCapture _log = new();
    private readonly CallTranscript _transcript = new(TimeProvider.System);
    private WebSocket _acs = null!;
    private WebSocket _model = null!;
    private Task _bridge = null!;
    private string _sessionId = null!;

    public async Task InitializeAsync()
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
            new VoiceOptions { ResetPollSeconds = 1, KeypadIdleSeconds = 1, ClosingAnswerSeconds = 1 },
            _h.Recovery,
            TimeProvider.System,
            _log.CreateLogger("bridge"),
            _transcript);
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
    public async Task With_a_transcript_to_keep_the_session_asks_for_the_caller_to_be_transcribed()
    {
        using var update = await NextFromBridgeAsync("session.update");

        var asked = update.RootElement.GetProperty("session").GetProperty("input_audio_transcription");
        Assert.Equal("azure-speech", asked.GetProperty("model").GetString());
        Assert.Equal("en-US", asked.GetProperty("language").GetString());
    }

    [Fact]
    public async Task What_each_side_says_is_kept_redacted_and_in_the_order_it_was_spoken()
    {
        await FinishGreetingAsync();

        await SendAsync(_model, """{"type":"input_audio_buffer.speech_stopped","item_id":"item-1"}""");
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"I heard A, B, 1, 2, 3, 4. Is that right?"}""");
        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item-1","transcript":"A B 1 2 3 4"}""");

        await UntilAsync(() => _transcript.For(_sessionId).Count == 2);
        var lines = _transcript.For(_sessionId);
        Assert.Equal([CallTranscript.Caller, CallTranscript.Agent], lines.Select(line => line.Speaker));
        Assert.Equal([TranscriptRedactor.Mark, "I heard [redacted]. Is that right?"], lines.Select(line => line.Text));
    }

    [Fact]
    public async Task Speech_the_service_could_not_transcribe_is_noted_as_such()
    {
        await FinishGreetingAsync();

        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.failed","item_id":"item-9","error":{"message":"caller said 427193"}}""");

        await UntilAsync(() => _transcript.For(_sessionId).Count == 1);
        Assert.Equal(TranscriptRedactor.NotMadeOut, _transcript.For(_sessionId)[0].Text);
    }

    [Fact]
    public async Task A_keyed_code_and_the_backends_answers_are_noted_without_a_digit()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");

        foreach (var digit in _h.CodeFor(Harness.Account))
        {
            await SendAsync(_acs, """{"kind":"DtmfData","dtmfData":{"data":"DIGIT"}}""".Replace("DIGIT", digit.ToString()));
        }

        (await NextFromBridgeAsync("response.create")).Dispose();
        var notes = _transcript.For(_sessionId).Where(line => line.Speaker == CallTranscript.Service).Select(line => line.Text).ToArray();
        Assert.Equal(["start_recovery: code_sent", "The caller keyed in the verification code: verified"], notes);
        Assert.DoesNotContain(_transcript.For(_sessionId), line => line.Text.Any(char.IsDigit));
    }

    [Fact]
    public async Task Once_the_reset_link_is_sent_what_the_caller_says_is_not_written_down()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item-1","transcript":"yes I have it"}""");
        await CallToolAsync("c2", "submit_verification_code", """{\"code\":\"CODE\"}""".Replace("CODE", _h.CodeFor(Harness.Account)));
        await CallToolAsync("c3", "request_reset_link", "{}");

        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item-2","transcript":"I am typing correct horse battery"}""");

        await UntilAsync(() => _transcript.For(_sessionId).Count(line => line.Speaker == CallTranscript.Caller) == 2);
        var caller = _transcript.For(_sessionId).Where(line => line.Speaker == CallTranscript.Caller).Select(line => line.Text).ToArray();
        Assert.Equal([TranscriptRedactor.CodeGiven, TranscriptRedactor.AfterLink], caller);
    }

    [Fact]
    public async Task Nothing_that_was_said_is_logged_and_the_end_of_the_call_is_noted()
    {
        await FinishGreetingAsync();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"The heron is purple today."}""");
        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item-1","transcript":"purple herons indeed"}""");
        await UntilAsync(() => _transcript.For(_sessionId).Count == 2);

        _acs.Abort();
        await _bridge.WaitAsync(Patience);

        Assert.StartsWith("The call ended (", _transcript.For(_sessionId)[^1].Text);
        Assert.NotEmpty(_log.Lines);
        Assert.DoesNotContain(_log.Lines, line => line.Contains("purple", StringComparison.OrdinalIgnoreCase) || line.Contains("heron", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The model's text runs ahead of its audio, so a read-back is stopped before it is heard.</summary>
    [Fact]
    public async Task An_agent_that_starts_to_say_the_identifier_back_is_cut_off_and_told_to_go_on_without_it()
    {
        await FinishGreetingAsync();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio.delta","delta":"AAAA"}""");
        Assert.Equal("AudioData", await NextKindToCallerAsync());

        foreach (var piece in new[] { "I heard", " A", ",", " B", ",", " 1", ",", " 2" })
        {
            await SendAsync(_model, """{"type":"response.audio_transcript.delta","delta":"PIECE"}""".Replace("PIECE", piece));
        }

        (await NextFromBridgeAsync("response.cancel")).Dispose();
        Assert.Equal("StopAudio", await NextKindToCallerAsync());

        // Audio already on its way for that answer is dropped; the next answer's is not.
        await SendAsync(_model, """{"type":"response.audio.delta","delta":"BBBB"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.done","transcript":"I heard A, B, 1, 2, 3, 4. Is that right?"}""");
        await SendAsync(_model, """{"type":"response.done","response":{"status":"cancelled"}}""");
        using var again = await NextFromBridgeAsync("response.create");
        Assert.Contains("stopped", again.RootElement.GetProperty("response").GetProperty("instructions").GetString());
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio.delta","delta":"CCCC"}""");
        Assert.Equal("AudioData:CCCC", await NextKindToCallerAsync(withData: true));
        Assert.Contains(_transcript.For(_sessionId), line => line.Text == AgentPrompt.StoppedNote);
        Assert.DoesNotContain(_transcript.For(_sessionId), line => line.Text.StartsWith("I heard", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_ticket_reference_is_not_cut_off_once_the_request_is_closed()
    {
        await FinishGreetingAsync();
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await CallToolAsync("c2", "cancel_recovery", "{}");

        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.audio_transcript.delta","delta":"Your ticket is T, K, T, dash, 1, 0, 0, 1."}""");
        await SendAsync(_model, """{"type":"response.audio.delta","delta":"DDDD"}""");

        Assert.Equal("AudioData:DDDD", await NextKindToCallerAsync(withData: true));
    }

    [Fact]
    public async Task The_callers_line_that_gave_each_value_is_replaced_whole()
    {
        await FinishGreetingAsync();
        await SendAsync(_model, """{"type":"input_audio_buffer.speech_stopped","item_id":"i1"}""");
        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"i1","transcript":"hey bee twelve thirty"}""");
        await CallToolAsync("c1", "start_recovery", """{\"account_identifier\":\"AB1234\"}""");
        await SendAsync(_model, """{"type":"input_audio_buffer.speech_stopped","item_id":"i2"}""");
        await CallToolAsync("c2", "submit_verification_code", """{\"code\":\"CODE\"}""".Replace("CODE", _h.CodeFor(Harness.Account)));
        await SendAsync(_model, """{"type":"conversation.item.input_audio_transcription.completed","item_id":"i2","transcript":"for to won"}""");

        await UntilAsync(() => _transcript.For(_sessionId).Count(line => line.Speaker == CallTranscript.Caller) == 2);
        var caller = _transcript.For(_sessionId).Where(line => line.Speaker == CallTranscript.Caller).Select(line => line.Text);
        Assert.Equal([TranscriptRedactor.IdentifierGiven, TranscriptRedactor.CodeGiven], caller);
    }

    private async Task<string> NextKindToCallerAsync(bool withData = false)
    {
        using var timeout = new CancellationTokenSource(Patience);
        var chunk = new byte[8192];
        var result = await _acs.ReceiveAsync(chunk, timeout.Token);
        using var message = JsonDocument.Parse(chunk.AsMemory(0, result.Count));
        var kind = message.RootElement.GetProperty("Kind").GetString()!;
        return withData ? kind + ":" + message.RootElement.GetProperty("AudioData").GetProperty("Data").GetString() : kind;
    }

    private async Task FinishGreetingAsync()
    {
        (await NextFromBridgeAsync("session.update")).Dispose();
        (await NextFromBridgeAsync("response.create")).Dispose();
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
        (await NextFromBridgeAsync("conversation.item.create")).Dispose();
        (await NextFromBridgeAsync("response.create")).Dispose();
        await SendAsync(_model, """{"type":"response.created"}""");
        await SendAsync(_model, """{"type":"response.done"}""");
    }

    private static Task SendAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);

    private async Task<JsonDocument> NextFromBridgeAsync(string type)
    {
        while (true)
        {
            using var timeout = new CancellationTokenSource(Patience);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            WebSocketReceiveResult result;
            do
            {
                result = await _model.ReceiveAsync(chunk, timeout.Token);
                buffer.Write(chunk, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var message = JsonDocument.Parse(buffer.ToArray());
            if (message.RootElement.GetProperty("type").GetString() == type)
            {
                return message;
            }

            message.Dispose();
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }
}
