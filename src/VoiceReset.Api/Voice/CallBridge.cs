using System.Buffers;
using System.Buffers.Text;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Azure.Core;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;

namespace VoiceReset.Api.Voice;

/// <summary>Opens the speech-to-speech model's WebSocket for one call.</summary>
public interface IVoiceConnector
{
    Task<WebSocket> ConnectAsync(CancellationToken ct);
}

public sealed class VoiceLiveConnector(IOptions<VoiceOptions> options, TokenCredential credential) : IVoiceConnector
{
    // The handshake carries a credential, so it must never follow a redirect to another host.
    private static readonly HttpMessageInvoker Handshake = new(new SocketsHttpHandler { AllowAutoRedirect = false });

    public async Task<WebSocket> ConnectAsync(CancellationToken ct)
    {
        var voice = options.Value;
        var host = new Uri(voice.VoiceLiveEndpoint!).Host;
        var uri = new Uri(
            $"wss://{host}/voice-live/realtime?api-version={Uri.EscapeDataString(voice.VoiceLiveApiVersion)}&model={Uri.EscapeDataString(voice.VoiceLiveModel)}");

        var socket = new ClientWebSocket();
        try
        {
            if (!string.IsNullOrWhiteSpace(voice.VoiceLiveApiKey))
            {
                socket.Options.SetRequestHeader("api-key", voice.VoiceLiveApiKey);
            }
            else
            {
                // The token is presented once, at the handshake, so each call gets a fresh one.
                var token = await credential.GetTokenAsync(new TokenRequestContext(["https://ai.azure.com/.default"]), ct);
                socket.Options.SetRequestHeader("Authorization", "Bearer " + token.Token);
            }

            await socket.ConnectAsync(uri, Handshake, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public sealed class CallBridgeFactory(
    IVoiceConnector connector,
    ToolDispatcher tools,
    RecoveryOrchestrator orchestrator,
    ICallControl calls,
    IOptions<VoiceOptions> voice,
    IOptions<RecoveryOptions> recovery,
    TimeProvider time,
    ILogger<CallBridge> log,
    CallTranscript? transcript = null)
{
    public CallBridge Create(string sessionId, string? callConnectionId, WebSocket callerSocket) =>
        new(sessionId, callConnectionId, callerSocket, connector, tools, orchestrator, calls, voice.Value, recovery.Value, time, log, transcript);
}

/// <summary>
/// One call: caller audio from ACS in, agent audio from Voice Live out, and the model's tool
/// calls routed to the backend.
///
/// Contract:
/// - Everything here is per call. Nothing is shared between two calls but the services injected.
/// - Audio is passed through and never stored. What was said is never logged.
/// - Without a <see cref="CallTranscript"/> no transcription of the caller is asked for and nothing
///   said is kept. With one, each side's words go to it and nowhere else, and it redacts them.
/// - The agent does not say the caller's account identifier or verification code: the model's words
///   are read as they arrive, ahead of their audio, and an answer that starts to spell one out is
///   cancelled and what is left of it dropped (<see cref="SpokenValueGuard"/>).
/// - The bridge holds no authority: a tool call is handed to <see cref="ToolDispatcher"/> with the
///   session id of this connection, and what comes back is all the model is told.
/// - A new call does not depend on one connection to the voice service: while none has opened another
///   is started every <see cref="VoiceOptions.ConnectSeconds"/>, up to a limit, and the first is used.
/// - However the bridge ends, the call is hung up and the recovery session is told the call ended.
/// </summary>
public sealed partial class CallBridge(
    string sessionId,
    string? callConnectionId,
    WebSocket caller,
    IVoiceConnector connector,
    ToolDispatcher tools,
    RecoveryOrchestrator orchestrator,
    ICallControl calls,
    VoiceOptions voice,
    RecoveryOptions recovery,
    TimeProvider time,
    ILogger log,
    CallTranscript? transcript = null)
{
    private const int BytesPerSecond = 24000 * 2; // 24 kHz, 16-bit mono, both directions
    private const int MaxFrameBytes = 1024 * 1024;

    // The lengths the backend accepts for an identifier; a pause submits nothing shorter.
    private const int MinKeyedIdentifier = 3;
    private const int MaxKeyedIdentifier = 64;
    // After this many answers cut off on one call the model is not asked again: the silence prompts carry on.
    private const int MaxStops = 3;
    private const int MaxConnectTries = 5;
    private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ClosingBackstop = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HangUpMargin = TimeSpan.FromSeconds(1);
    // How long after a key the line is taken to carry its tone rather than the caller's voice.
    private static readonly TimeSpan KeyTone = TimeSpan.FromSeconds(1);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _voiceSend = new(1, 1);
    private readonly SemaphoreSlim _callerSend = new(1, 1);
    private readonly Channel<Func<CancellationToken, Task>> _work = Channel.CreateUnbounded<Func<CancellationToken, Task>>();
    private readonly Queue<string?> _pendingResponses = new();
    private readonly Dictionary<string, string> _functionNames = [];
    private readonly HashSet<string> _handledCalls = [];
    private readonly StringBuilder _keypad = new();
    private DateTimeOffset _lastKeyAt;
    private bool _keypadSubmitting;

    // Sticky: once a reset link has been sent, the caller may have a new password in mind.
    private bool _linkSent;

    private WebSocket? _voice;
    private RecoveryState _state = RecoveryState.CollectingIdentifier;
    private bool _responseActive;
    private string? _unconfirmedRequest;
    private bool _unconfirmedRetried;
    private DateTimeOffset _playbackEndsAt;
    private DateTimeOffset _lastCallerActivity;
    private bool _goodbyeSaid;
    private DateTimeOffset? _closingSince;
    private int _silencePrompts;
    private string _lastPollStatus = "reset_pending";

    // A closing result is handed to the model once. The backend's own check and the model's can see
    // it in the same moment; whichever is second must not ask for it to be said again.
    private int _responsesStarted;
    private int? _closingToldAt;

    // What the model was told when the request closed, kept so it can be given once more if the
    // call then goes quiet without a goodbye. What the current response has done so far, and
    // whether the last one to finish spoke.
    private string? _closingGuidance;
    private bool _closingRepeated;
    private bool _goodbyeInResponse;
    private bool _spokeInResponse;
    private bool _followUpIfSilent;
    private (int Index, bool Spoke) _lastEnded;
    private DateTimeOffset _lastResponseEndedAt;

    // What the caller has given on this call, held so the agent can be stopped from saying it. Never
    // logged or stored. What the current answer has said so far, and whether it was cut off.
    private readonly HashSet<string> _given = new(StringComparer.Ordinal);
    private readonly StringBuilder _saying = new();
    private bool _cutOff;
    private int _stops;

    // When the bridge began saying goodbye itself, because the call was due to end and nobody had.
    private DateTimeOffset? _farewellAt;

    // Counts for the one line logged when the call ends. Never the audio itself, nor what was said.
    private string? _endedBy;
    private long _callerAudioMessages;
    private double _agentAudioSeconds;
    private int _goodbyes;

    public async Task RunAsync(CancellationToken requestAborted)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        var ct = stop.Token;
        _lastCallerActivity = _playbackEndsAt = time.GetUtcNow();

        try
        {
            _voice = await ConnectVoiceAsync(ct);
            await SendVoiceAsync(SessionUpdate(), ct);
            await RequestResponseAsync(GreetingResponse(), ct);
            log.LogInformation("Session {SessionId}: voice session open", sessionId);

            var running = new[]
            {
                Guarded("caller audio closed", PumpCallerAsync, ct),
                Guarded("voice service closed", PumpAgentAsync, ct),
                Guarded("work queue ended", PumpWorkAsync, ct),
                Guarded("hang-up due", WatchAsync, ct),
            };
            await Task.WhenAny(running);
            await stop.CancelAsync();
            await Task.WhenAll(running);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EndedBy("could not start");
            log.LogError("Session {SessionId}: bridge could not start ({Error})", sessionId, ex.GetType().Name);
        }
        finally
        {
            await stop.CancelAsync();
            await FinishAsync();
            transcript?.CallEnded(sessionId, _endedBy ?? "request aborted");
            log.LogInformation(
                "Session {SessionId}: bridge ended ({Reason}); caller audio messages {CallerAudio}, agent audio {AgentAudio:F1} s, goodbyes {Goodbyes}",
                sessionId, _endedBy ?? "request aborted", Interlocked.Read(ref _callerAudioMessages), _agentAudioSeconds, _goodbyes);
        }
    }

    /// <summary>
    /// The first connection to open, of up to <see cref="MaxConnectTries"/> started one after another
    /// while none has. An earlier one is left to finish: a slow connection is as good as a new one.
    /// </summary>
    private async Task<WebSocket> ConnectVoiceAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tries = new List<Task<WebSocket>>();
        var failure = nameof(TimeoutException);
        try
        {
            for (var n = 1; n <= MaxConnectTries; n++)
            {
                if (n > 1)
                {
                    log.LogWarning("Session {SessionId}: no voice connection yet ({Error}); starting try {Try}", sessionId, failure, n);
                }

                tries.Add(connector.ConnectAsync(stop.Token));
                var wait = Task.Delay(TimeSpan.FromSeconds(voice.ConnectSeconds), stop.Token);
                while (await Task.WhenAny([.. tries, wait]) is Task<WebSocket> done)
                {
                    tries.Remove(done);
                    if (done.IsCompletedSuccessfully)
                    {
                        return await done;
                    }

                    failure = done.Exception?.InnerException?.GetType().Name ?? failure;
                }

                ct.ThrowIfCancellationRequested();
            }

            throw new TimeoutException();
        }
        finally
        {
            await stop.CancelAsync();
            foreach (var late in tries)
            {
                // One that opened too late is closed; one that failed has nothing left to say.
                _ = late.ContinueWith(
                    t => { if (t.IsCompletedSuccessfully) { t.Result.Dispose(); } else { _ = t.Exception; } },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }
    private void EndedBy(string reason) => Interlocked.CompareExchange(ref _endedBy, reason, null);

    private async Task FinishAsync()
    {
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (callConnectionId is not null)
        {
            try
            {
                await calls.HangUpAsync(callConnectionId, grace.Token);
            }
            catch (Exception)
            {
                // The caller hanging up first is the usual reason; the call is gone either way.
            }
        }

        _voice?.Dispose();
        try
        {
            await orchestrator.CallEndedAsync(sessionId, grace.Token);
        }
        catch (Exception ex)
        {
            log.LogError("Session {SessionId}: could not record the call's end ({Error}); the reconciler will", sessionId, ex.GetType().Name);
        }
    }

    /// <summary>Runs one of the call's loops. Whichever ends first is why the call ended.</summary>
    private async Task Guarded(string endedBy, Func<CancellationToken, Task> pump, CancellationToken ct)
    {
        try
        {
            await pump(ct);
            EndedBy(endedBy);
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            // A dropped socket ends the call; FinishAsync records it.
            EndedBy($"{endedBy}: socket dropped, {ex.WebSocketErrorCode}");
        }
        catch (Exception ex)
        {
            EndedBy($"{endedBy}: {ex.GetType().Name}");
            log.LogError("Session {SessionId}: bridge task failed ({Error})", sessionId, ex.GetType().Name);
        }
    }

    // ---- caller -> model -------------------------------------------------------------------

    private async Task PumpCallerAsync(CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        while (await ReceiveTextAsync(caller, buffer, ct))
        {
            using var message = ParseObject(buffer.WrittenMemory);
            if (message is null)
            {
                continue;
            }

            var root = message.RootElement;
            var kind = Text(root, "kind");

            if (kind == "AudioData"
                && Text(Child(root, "audioData"), "data") is { Length: > 0 } base64
                && Base64.IsValid(base64))
            {
                // Same format on both sides (PCM 24 kHz mono), so the payload passes through untouched.
                // Only base64 passes: the payload is written into a JSON event and must not be able to add to it.
                Interlocked.Increment(ref _callerAudioMessages);
                bool heard, tone;
                lock (_sync)
                {
                    tone = time.GetUtcNow() - _lastKeyAt < KeyTone;
                    // Nothing said can change a closed request, and an answer would be a second goodbye.
                    heard = !(_goodbyeSaid && _state.IsTerminal());
                }

                if (heard)
                {
                    // The model can read digits from keypad tones, and takes them for the caller's turn:
                    // it answers over the backend's result. It gets silence of the same length instead.
                    var audio = tone ? new string('A', base64.TrimEnd('=').Length) + base64[base64.TrimEnd('=').Length..] : base64;
                    await SendVoiceAsync($$"""{"type":"input_audio_buffer.append","audio":"{{audio}}"}""", ct);
                }
            }
            else if (kind == "DtmfData" && Text(Child(root, "dtmfData"), "data") is { Length: > 0 } key)
            {
                OnKeypad(key);
                await SendVoiceAsync("""{"type":"input_audio_buffer.clear"}""", ct); // the tone can arrive before its key
            }
        }
    }

    /// <summary>
    /// The keypad is an alternative to speech for the two things a caller reads out. Before a
    /// code is sent the keys spell the account identifier, ended by # or by a pause; once one is
    /// sent they are the verification code. At any other step, keys change nothing. Either entry
    /// goes to the backend as keyed and the model is told only the outcome.
    /// </summary>
    private void OnKeypad(string key)
    {
        string? identifier = null, code = null;
        lock (_sync)
        {
            var now = time.GetUtcNow();
            if (now - _lastKeyAt > TimeSpan.FromSeconds(voice.KeypadIdleSeconds))
            {
                // A pause ends an identifier, so one the watcher has not yet taken is taken now.
                // A paused code is a fragment the caller gave up on: it must not be joined to
                // the next entry and submitted as an attempt.
                identifier = TakeKeyedIdentifierLocked();
                _keypad.Clear();
            }

            _lastKeyAt = now;
            _lastCallerActivity = now;
            _silencePrompts = 0;

            // One entry at a time: keys that arrive while an entry is being checked are not a second one.
            var expected = _state is RecoveryState.CollectingIdentifier or RecoveryState.CodeSent;
            if (!expected || key == "*" || _keypadSubmitting)
            {
                _keypad.Clear();
            }
            else
            {
                if (key.Length == 1 && char.IsAsciiDigit(key[0]) && _keypad.Length < MaxKeyedIdentifier)
                {
                    _keypad.Append(key);
                }

                if (_state == RecoveryState.CollectingIdentifier)
                {
                    if (key == "#" && _keypad.Length > 0)
                    {
                        // Too short to be an identifier is the backend's call, which says so and starts nothing.
                        identifier = _keypad.ToString();
                        _keypad.Clear();
                        _keypadSubmitting = true;
                    }
                }
                else if (_keypad.Length >= recovery.CodeLength || (key == "#" && _keypad.Length > 0))
                {
                    code = _keypad.ToString();
                    _keypad.Clear();
                    _keypadSubmitting = true;
                }
            }
        }

        SubmitKeyed(identifier, code);
    }

    /// <summary>An identifier keyed without # is complete once the caller has stopped pressing keys.</summary>
    private void TakeKeyedIdentifierAfterPause(DateTimeOffset now)
    {
        string? identifier = null;
        lock (_sync)
        {
            if (now - _lastKeyAt >= TimeSpan.FromSeconds(voice.KeypadIdleSeconds))
            {
                identifier = TakeKeyedIdentifierLocked();
            }
        }

        SubmitKeyed(identifier, null);
    }

    private string? TakeKeyedIdentifierLocked()
    {
        if (_state != RecoveryState.CollectingIdentifier || _keypadSubmitting || _keypad.Length < MinKeyedIdentifier)
        {
            return null;
        }

        var identifier = _keypad.ToString();
        _keypad.Clear();
        _keypadSubmitting = true;
        return identifier;
    }

    private void SubmitKeyed(string? identifier, string? code)
    {
        if (identifier is null && code is null)
        {
            return;
        }

        _work.Writer.TryWrite(async ct =>
        {
            try
            {
                RememberGiven(SpokenInput.NormalizeIdentifier(identifier) ?? code);
                var outcome = identifier is not null
                    ? await orchestrator.StartRecoveryAsync(sessionId, identifier, ct)
                    : await orchestrator.SubmitCodeAsync(sessionId, code, ct);
                await AfterOutcomeAsync(outcome, ct);
                transcript?.Note(sessionId, $"The caller keyed in the {(identifier is not null ? "account identifier" : "verification code")}: {outcome.Status}");
                if (outcome.EndCall)
                {
                    lock (_sync)
                    {
                        _closingToldAt ??= _responsesStarted;
                        _closingGuidance ??= outcome.Guidance;
                    }
                }

                var lead = identifier is not null ? AgentPrompt.KeyedIdentifier : AgentPrompt.KeyedCode;

                // Put in the conversation, not only in one response's instructions: an answer the caller
                // cuts short, or one to something else, would leave the model not knowing the result.
                await SendVoiceAsync(SystemMessage(AgentPrompt.BackendUpdate(lead + outcome.Guidance)), ct);
                await RequestResponseAsync("""{"type":"response.create"}""", ct);
            }
            finally
            {
                lock (_sync)
                {
                    _keypadSubmitting = false;
                }
            }
        });
    }

    // ---- model -> caller -------------------------------------------------------------------

    private async Task PumpAgentAsync(CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        while (await ReceiveTextAsync(_voice!, buffer, ct))
        {
            using var message = ParseObject(buffer.WrittenMemory);
            if (message is null)
            {
                continue;
            }

            var root = message.RootElement;
            switch (Text(root, "type"))
            {
                case "response.audio.delta" when CutOff():
                    break; // audio of an answer the caller must not hear the rest of

                case "response.audio_transcript.delta" when Text(root, "delta") is { Length: > 0 } piece:
                    await StopIfSpellingAsync(piece, ct);
                    break;

                case "response.audio.delta" when Text(root, "delta") is { Length: > 0 } base64 && Base64.IsValid(base64):
                    await SendCallerAsync($$"""{"Kind":"AudioData","AudioData":{"Data":"{{base64}}"},"StopAudio":null}""", ct);
                    lock (_sync)
                    {
                        _spokeInResponse = true;
                        var seconds = base64.Length * 3.0 / 4.0 / BytesPerSecond;
                        _agentAudioSeconds += seconds;
                        var now = time.GetUtcNow();
                        _playbackEndsAt = (_playbackEndsAt > now ? _playbackEndsAt : now) + TimeSpan.FromSeconds(seconds);
                    }

                    break;

                case "input_audio_buffer.speech_started":
                    // Barge-in: drop whatever the caller has not heard yet. Voice Live stops generating on its own.
                    await SendCallerAsync("""{"Kind":"StopAudio","AudioData":null,"StopAudio":{}}""", ct);
                    lock (_sync)
                    {
                        var now = time.GetUtcNow();
                        _playbackEndsAt = now;
                        _lastCallerActivity = now;
                        _silencePrompts = 0;

                        // The caller spoke over the goodbye: give the model a chance to answer,
                        // unless the request is closed and there is nothing left to answer with.
                        if (!_state.IsTerminal())
                        {
                            _goodbyeSaid = false;
                            _farewellAt = null;
                        }
                    }

                    break;

                case "input_audio_buffer.speech_stopped":
                    lock (_sync)
                    {
                        _lastCallerActivity = time.GetUtcNow();
                    }

                    if (transcript is not null && Text(root, "item_id") is { Length: > 0 } spokenItem)
                    {
                        transcript.CallerSpoke(sessionId, spokenItem);
                    }

                    break;

                case "conversation.item.input_audio_transcription.completed" when transcript is not null:
                    if (Text(root, "transcript") is { Length: > 0 } heard)
                    {
                        bool linkSent;
                        lock (_sync)
                        {
                            linkSent = _linkSent;
                        }

                        transcript.CallerSaid(sessionId, Text(root, "item_id"), heard, linkSent);
                    }

                    break;

                case "conversation.item.input_audio_transcription.failed" when transcript is not null:
                    // The service's reason can quote what it heard, so none of it is read.
                    transcript.CallerNotMadeOut(sessionId, Text(root, "item_id"));
                    break;

                case "response.created":
                    lock (_sync)
                    {
                        _responsesStarted++;
                        _responseActive = true;
                        _unconfirmedRequest = null;
                        _goodbyeInResponse = _spokeInResponse = false;
                        _cutOff = false;
                        _saying.Clear();
                    }

                    break;

                case "response.audio_transcript.done":
                    // Read for one word. Kept only in the transcript, where there is one, and never logged.
                    if (Text(root, "transcript") is { Length: > 0 } said)
                    {
                        if (!CutOff())
                        {
                            // The caller did not hear an answer that was cut off; the note in its place says so.
                            transcript?.AgentSaid(sessionId, said);
                        }

                        var times = SaysGoodbye().Count(said);
                        lock (_sync)
                        {
                            _spokeInResponse = true;
                            _goodbyeInResponse |= times > 0;
                            _goodbyes += times;
                        }
                    }

                    break;

                case "response.output_item.added":
                case "conversation.item.created":
                    RememberFunctionName(root);
                    break;

                case "response.function_call_arguments.done":
                    if (Text(root, "call_id") is { } id)
                    {
                        var name = Text(root, "name");
                        lock (_sync)
                        {
                            name ??= _functionNames.GetValueOrDefault(id);
                        }

                        if (name is not null)
                        {
                            QueueToolCall(id, name, Text(root, "arguments"));
                        }
                    }

                    break;

                case "response.output_item.done":
                    // Carries the function's name, id and arguments together; covers a missing name above.
                    var finished = Child(root, "item");
                    if (Text(finished, "type") == "function_call"
                        && Text(finished, "call_id") is { } itemCallId
                        && Text(finished, "name") is { } functionName)
                    {
                        QueueToolCall(itemCallId, functionName, Text(finished, "arguments"));
                    }

                    break;

                case "response.done":
                    // A response the caller cut short did not finish what it was saying.
                    var completed = Text(Child(root, "response"), "status") is not ("cancelled" or "failed" or "incomplete");
                    await OnResponseFinishedAsync(retryUnconfirmed: false, completed, ct);
                    break;

                case "error":
                    // The service's message can echo request content, so only its code is logged.
                    var code = Text(Child(root, "error"), "code");
                    log.LogWarning("Session {SessionId}: voice service error {Code}", sessionId, code ?? "unknown");
                    await OnResponseFinishedAsync(retryUnconfirmed: true, completed: false, ct);
                    break;
            }
        }
    }

    private bool CutOff()
    {
        lock (_sync)
        {
            return _cutOff;
        }
    }

    private void RememberGiven(string? value)
    {
        if (value is { Length: > 2 })
        {
            lock (_sync)
            {
                _given.Add(value);
            }
        }
    }

    /// <summary>Cuts the agent off when its answer so far spells out an identifier or a code, and asks it to go on without it.</summary>
    private async Task StopIfSpellingAsync(string piece, CancellationToken ct)
    {
        bool ask;
        lock (_sync)
        {
            _saying.Append(piece);
            if (_cutOff || !SpokenValueGuard.Breaks(_saying.ToString(), _given, _state.IsTerminal()))
            {
                return;
            }

            _cutOff = true;
            _playbackEndsAt = time.GetUtcNow();
            ask = ++_stops <= MaxStops;
        }

        log.LogWarning("Session {SessionId}: the agent began to say a value the caller gave and was cut off", sessionId);
        transcript?.Note(sessionId, AgentPrompt.StoppedNote);
        await SendCallerAsync("""{"Kind":"StopAudio","AudioData":null,"StopAudio":{}}""", ct);
        await SendVoiceAsync("""{"type":"response.cancel"}""", ct);
        if (ask)
        {
            await RequestResponseAsync(InstructedResponse(AgentPrompt.Stopped), ct);
        }
    }

    private void RememberFunctionName(JsonElement root)
    {
        var item = Child(root, "item");
        if (Text(item, "type") == "function_call"
            && Text(item, "call_id") is { } id
            && Text(item, "name") is { } functionName)
        {
            lock (_sync)
            {
                _functionNames[id] = functionName;
            }
        }
    }

    private void QueueToolCall(string callId, string name, string? argumentsJson)
    {
        int asked;
        lock (_sync)
        {
            if (!_handledCalls.Add(callId))
            {
                return; // the same call announced by a second event
            }

            asked = _responsesStarted;
            if (name == ToolDispatcher.EndCall)
            {
                // Taken as it arrives, not when its turn in the work queue comes: the response that
                // carries it can finish first, and must not release a request that was waiting.
                _goodbyeSaid = true;
                _closingSince ??= time.GetUtcNow();
                _pendingResponses.Clear();
            }
        }

        _work.Writer.TryWrite(ct => HandleToolCallAsync(callId, name, argumentsJson, asked, ct));
    }

    /// <param name="asked">The responses started when the call arrived: which of the model's turns asked.</param>
    private async Task HandleToolCallAsync(string callId, string name, string? argumentsJson, int asked, CancellationToken ct)
    {
        JsonElement arguments = default;
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            try
            {
                arguments = JsonSerializer.Deserialize<JsonElement>(argumentsJson);
            }
            catch (JsonException)
            {
            }
        }

        switch (name)
        {
            case "start_recovery":
                RememberGiven(SpokenInput.NormalizeIdentifier(ToolDispatcher.Text(arguments, "account_identifier")));
                transcript?.CallerGave(sessionId, TranscriptRedactor.IdentifierGiven);
                break;
            case "submit_verification_code":
                RememberGiven(SpokenInput.ExtractDigits(ToolDispatcher.Text(arguments, "code")));
                transcript?.CallerGave(sessionId, TranscriptRedactor.CodeGiven);
                break;
        }

        ToolOutcome outcome;
        try
        {
            outcome = await tools.InvokeAsync(sessionId, name, arguments, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Session {SessionId}: tool {Tool} failed ({Error})", sessionId, ToolDispatcher.SafeName(name), ex.GetType().Name);
            outcome = ToolOutcome.ServiceUnavailable;
        }

        // The name is the model's text until it is matched against the tool list.
        log.LogInformation("Session {SessionId}: tool {Tool} -> {Status}", sessionId, ToolDispatcher.SafeName(name), outcome.Status);
        transcript?.Note(sessionId, $"{ToolDispatcher.SafeName(name)}: {outcome.Status}");
        await AfterOutcomeAsync(outcome, ct);

        // The model asked in a turn that began before the caller started being told this closing
        // result by a backend update. That update says it; a second response would say it twice.
        // A check made in a later turn, by a model that had the result: if that turn is itself
        // telling the caller, another response would say it twice; if it said nothing, one is owed.
        bool alreadyTold = false, checkedAgain = false;
        if (outcome.EndCall && name != ToolDispatcher.EndCall)
        {
            lock (_sync)
            {
                alreadyTold = _closingToldAt is { } told && asked <= told;
                checkedAgain = _closingToldAt is { } earlier && asked > earlier;
                _closingToldAt ??= _responsesStarted;
                _closingGuidance ??= outcome.Guidance;
            }
        }

        var output = JsonSerializer.Serialize(new { status = outcome.Status, guidance = alreadyTold ? AgentPrompt.ResultInUpdate : outcome.Guidance });
        await SendVoiceAsync(
            JsonSerializer.Serialize(new { type = "conversation.item.create", item = new { type = "function_call_output", call_id = callId, output } }), ct);

        if (name == ToolDispatcher.EndCall)
        {
            // The goodbye's audio can still be arriving: the speech is synthesised apart from the
            // model's text, so this call often comes first. WatchAsync hangs up once the response
            // has finished and everything received has had time to play. Nothing new is said after it.
            lock (_sync)
            {
                _goodbyeSaid = true;
                _closingSince ??= time.GetUtcNow();
                _pendingResponses.Clear();
            }

            return;
        }

        if (alreadyTold)
        {
            return;
        }

        if (checkedAgain)
        {
            lock (_sync)
            {
                if (_lastEnded.Index < asked)
                {
                    _followUpIfSilent = true; // the turn that asked is still running: decided when it ends
                    return;
                }

                if (_lastEnded.Index == asked && _lastEnded.Spoke)
                {
                    return;
                }
            }
        }

        await RequestResponseAsync("""{"type":"response.create"}""", ct);
    }

    private async Task AfterOutcomeAsync(ToolOutcome outcome, CancellationToken ct)
    {
        var state = await orchestrator.GetStateAsync(sessionId, ct) ?? RecoveryState.Abandoned;
        lock (_sync)
        {
            _state = state;
            _linkSent |= state == RecoveryState.LinkSent;

            // Keys pressed before this outcome belong to the step it answered.
            _keypad.Clear();
            if (outcome.EndCall)
            {
                _closingSince ??= time.GetUtcNow();
            }
        }
    }

    private async Task PumpWorkAsync(CancellationToken ct)
    {
        // Tool calls and backend updates run here, one at a time, so the audio loops never wait on them.
        await foreach (var work in _work.Reader.ReadAllAsync(ct))
        {
            await work(ct);
        }
    }

    // ---- timers ----------------------------------------------------------------------------

    private async Task WatchAsync(CancellationToken ct)
    {
        var startedAt = time.GetUtcNow();
        var lastHeartbeat = startedAt;
        var lastPoll = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        while (await timer.WaitForNextTickAsync(ct))
        {
            var now = time.GetUtcNow();
            if (now - lastHeartbeat >= HeartbeatEvery)
            {
                lastHeartbeat = now;
                await orchestrator.HeartbeatAsync(sessionId, ct);
            }

            RecoveryState state;
            bool hangUp, speaking;
            DateTimeOffset quietSince;
            int prompts;
            bool unanswered = false, farewell = false;
            lock (_sync)
            {
                state = _state;
                hangUp = (_goodbyeSaid && !_responseActive && now >= _playbackEndsAt + HangUpMargin)
                    || (_closingSince is { } since && now - since >= ClosingBackstop && now >= _playbackEndsAt);
                speaking = _responseActive || now < _playbackEndsAt;
                quietSince = _lastCallerActivity > _playbackEndsAt ? _lastCallerActivity : _playbackEndsAt;
                quietSince = quietSince > _lastResponseEndedAt ? quietSince : _lastResponseEndedAt;
                prompts = _silencePrompts;

                // A closed request whose call has gone quiet with no goodbye: the caller did not
                // answer the offer to repeat, or was never told. The model is told once to finish;
                // if the line is quiet again after that, the call is ended without it.
                if (!speaking && !_goodbyeSaid && _closingGuidance is not null
                    && now - quietSince >= TimeSpan.FromSeconds(voice.ClosingAnswerSeconds))
                {
                    unanswered = !_closingRepeated;
                    hangUp |= _closingRepeated;
                    _closingRepeated = true;
                }

                // The bridge does not hang up on a call in which nobody said goodbye: the model can
                // ask to end one without a word. A fixed goodbye is said first, and the call ends
                // when it has played, or once it has had as long as a caller gets to answer.
                if (_farewellAt is { } saidAt)
                {
                    hangUp = (!_responseActive && now >= _playbackEndsAt + HangUpMargin)
                        || now - saidAt >= TimeSpan.FromSeconds(voice.ClosingAnswerSeconds);
                }
                else if (hangUp && _goodbyes == 0)
                {
                    hangUp = false;
                    farewell = true;
                    _farewellAt = now;
                    _goodbyeSaid = true;
                    _responseActive = true;
                    _unconfirmedRequest = null;
                    _pendingResponses.Clear();
                }
            }

            if (farewell)
            {
                log.LogInformation("Session {SessionId}: the call is ending with no goodbye said; the bridge says one", sessionId);
                await SendVoiceAsync(FixedSpeech(AgentPrompt.Farewell), ct);
                continue;
            }

            if (hangUp)
            {
                return; // RunAsync hangs up
            }

            if (unanswered)
            {
                await RequestResponseAsync(InstructedResponse(AgentPrompt.ClosingUnanswered), ct);
                continue;
            }

            if (state == RecoveryState.CollectingIdentifier)
            {
                TakeKeyedIdentifierAfterPause(now);
            }

            if (now - startedAt >= TimeSpan.FromSeconds(voice.MaxCallSeconds))
            {
                // No call lasts for ever, whatever the caller does to keep it open. Once closing
                // has begun, the backstop above hangs up even if the model never says goodbye.
                bool announce;
                lock (_sync)
                {
                    announce = _closingSince is null;
                    _closingSince ??= now;
                }

                if (announce)
                {
                    log.LogInformation("Session {SessionId}: call reached its time limit", sessionId);
                    await RequestResponseAsync(InstructedResponse(AgentPrompt.BackendUpdate(
                        "This call has reached its time limit. Say so in one sentence, say the caller can call back to start again, then say goodbye and call end_call.")), ct);
                }

                continue;
            }

            if (state == RecoveryState.LinkSent)
            {
                // The caller is typing in the browser. Silence is expected; the backend watches for the result.
                if (now - lastPoll >= TimeSpan.FromSeconds(voice.ResetPollSeconds))
                {
                    lastPoll = now;
                    _work.Writer.TryWrite(PollResetAsync);
                }

                continue;
            }

            if (!speaking && _closingSince is null && now - quietSince >= TimeSpan.FromSeconds(voice.SilencePromptSeconds))
            {
                lock (_sync)
                {
                    _silencePrompts++;
                    _lastCallerActivity = now;
                }

                var guidance = prompts >= voice.MaxSilencePrompts
                    ? "The caller has not answered several times. Say you cannot hear them and are ending the call, and that they can call back. Then call end_call."
                    : "The caller has been silent. Ask briefly whether they are still there, and repeat your last question in one sentence.";
                if (prompts >= voice.MaxSilencePrompts)
                {
                    lock (_sync)
                    {
                        _closingSince ??= now;
                    }
                }

                await RequestResponseAsync(InstructedResponse(AgentPrompt.BackendUpdate(guidance)), ct);
            }
        }
    }

    private async Task PollResetAsync(CancellationToken ct)
    {
        var outcome = await orchestrator.CheckResetStatusAsync(sessionId, ct);
        await AfterOutcomeAsync(outcome, ct);

        bool announce;
        lock (_sync)
        {
            // Speak when something changed; "still pending" is silence.
            announce = outcome.Status != "reset_pending"
                && (outcome.Status != _lastPollStatus || outcome.Status == "policy_rejected");
            _lastPollStatus = outcome.Status;
            if (outcome.EndCall)
            {
                announce &= _closingToldAt is null;
                _closingToldAt ??= _responsesStarted;
                _closingGuidance ??= outcome.Guidance;
            }
        }

        if (announce)
        {
            log.LogInformation("Session {SessionId}: reset status -> {Status}", sessionId, outcome.Status);
            transcript?.Note(sessionId, $"The reset form reported: {outcome.Status}");
            await RequestResponseAsync(InstructedResponse(AgentPrompt.BackendUpdate(outcome.Guidance)), ct);
        }
    }

    // ---- responses -------------------------------------------------------------------------

    /// <summary>Asks the model to speak. Only one response can be in flight, so later requests wait their turn.</summary>
    private async Task RequestResponseAsync(string responseCreateJson, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_goodbyeSaid)
            {
                return; // the model has asked to hang up: nothing new is said after that
            }

            if (_responseActive)
            {
                _pendingResponses.Enqueue(responseCreateJson);
                return;
            }

            _responseActive = true;
            _unconfirmedRequest = responseCreateJson;
            _unconfirmedRetried = false;
        }

        await SendVoiceAsync(responseCreateJson, ct);
    }

    /// <summary>
    /// Releases the next waiting request. Once the call is closing, a response that finished
    /// having said goodbye is the goodbye: nothing more is asked, and the call ends when its audio
    /// has played, whether or not the model also called end_call.
    /// </summary>
    private async Task OnResponseFinishedAsync(bool retryUnconfirmed, bool completed, CancellationToken ct)
    {
        string? next = null;
        lock (_sync)
        {
            _responseActive = false;
            _lastResponseEndedAt = time.GetUtcNow();
            var saidGoodbye = completed && _goodbyeInResponse;
            _lastEnded = (_responsesStarted, _spokeInResponse);
            _goodbyeInResponse = _spokeInResponse = false;
            if (saidGoodbye && _closingSince is not null)
            {
                _goodbyeSaid = true;
                _pendingResponses.Clear();
            }

            if (_goodbyeSaid)
            {
                return;
            }

            if (_followUpIfSilent)
            {
                _followUpIfSilent = false;
                if (!_lastEnded.Spoke)
                {
                    _pendingResponses.Enqueue("""{"type":"response.create"}""");
                }
            }

            // A request refused before its response began (for instance, it raced the caller's
            // own turn) is sent once more, so a backend update is not silently lost.
            if (retryUnconfirmed && _unconfirmedRequest is { } lost && !_unconfirmedRetried)
            {
                _unconfirmedRetried = true;
                next = lost;
            }
            else if (_pendingResponses.Count > 0)
            {
                next = _pendingResponses.Dequeue();
                _unconfirmedRetried = false;
            }

            if (next is not null)
            {
                _responseActive = true;
                _unconfirmedRequest = next;
            }
        }

        if (next is not null)
        {
            await SendVoiceAsync(next, ct);
        }
    }

    private string SessionUpdate()
    {
        var update = JsonSerializer.SerializeToNode(SessionSettings())!;
        if (transcript is not null)
        {
            // Asked for only when there is somewhere redacted to keep it.
            var asked = new JsonObject { ["model"] = voice.TranscriptionModel };
            if (!string.IsNullOrWhiteSpace(voice.TranscriptionLanguage))
            {
                asked["language"] = voice.TranscriptionLanguage;
            }

            update["session"]!["input_audio_transcription"] = asked;
        }

        return update.ToJsonString();
    }

    private object SessionSettings() => new
    {
        type = "session.update",
        session = new
        {
            modalities = new[] { "text", "audio" },
            instructions = AgentPrompt.Instructions(recovery.CodeLength),
            voice = new { name = voice.VoiceName, type = "azure-standard" },
            input_audio_format = "pcm16",
            input_audio_sampling_rate = 24000,
            output_audio_format = "pcm16",
            turn_detection = new
            {
                type = "azure_semantic_vad",
                prefix_padding_ms = 800, // audio kept from before speech is noticed: a quiet first letter is lost without it
                silence_duration_ms = 500,
                interrupt_response = true,
                create_response = true,
                auto_truncate = true,
            },
            input_audio_noise_reduction = new { type = "azure_deep_noise_suppression" },
            input_audio_echo_cancellation = new { type = "server_echo_cancellation" },
            tools = ToolDispatcher.Tools.Select(t => new { type = "function", name = t.Name, description = t.Description, parameters = t.Parameters }),
            tool_choice = "auto",
            parallel_tool_calls = false,
            temperature = 0.6,
        },
    };

    private static string GreetingResponse() => FixedSpeech(AgentPrompt.Greeting);

    /// <summary>Words the service chooses, spoken as they are: the model is not asked what to say.</summary>
    private static string FixedSpeech(string text) => JsonSerializer.Serialize(new
    {
        type = "response.create",
        response = new
        {
            pre_generated_assistant_message = new
            {
                type = "message",
                role = "assistant",
                content = new[] { new { type = "text", text } },
            },
        },
    });

    private static string SystemMessage(string text) => JsonSerializer.Serialize(new
    {
        type = "conversation.item.create",
        item = new { type = "message", role = "system", content = new[] { new { type = "input_text", text } } },
    });

    private static string InstructedResponse(string instructions) =>
        JsonSerializer.Serialize(new { type = "response.create", response = new { instructions } });

    [GeneratedRegex(@"\b(good\W{0,2}bye|bye)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SaysGoodbye();

    // ---- sockets ---------------------------------------------------------------------------

    private async Task SendVoiceAsync(string json, CancellationToken ct)
    {
        await _voiceSend.WaitAsync(ct);
        try
        {
            await _voice!.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _voiceSend.Release();
        }
    }

    private async Task SendCallerAsync(string json, CancellationToken ct)
    {
        await _callerSend.WaitAsync(ct);
        try
        {
            await caller.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _callerSend.Release();
        }
    }

    /// <summary>The frame as a JSON object, or null: a frame of any other shape is dropped, and the call goes on.</summary>
    private static JsonDocument? ParseObject(ReadOnlyMemory<byte> frame)
    {
        try
        {
            var document = JsonDocument.Parse(frame);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>The named member, or an undefined element when the parent is not an object or has no such member.</summary>
    private static JsonElement Child(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    /// <summary>The named member when it is a string, else null. Never throws on a member of another kind.</summary>
    private static string? Text(JsonElement parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    /// <summary>
    /// Reads one whole text message. False when the peer closed, or sent a message larger than
    /// any this protocol carries: that ends the call instead of holding the message in memory.
    /// </summary>
    private static async Task<bool> ReceiveTextAsync(WebSocket socket, ArrayBufferWriter<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            buffer.Clear();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.GetMemory(4096), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return false;
                }

                buffer.Advance(result.Count);
                if (buffer.WrittenCount > MaxFrameBytes)
                {
                    return false;
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text && buffer.WrittenCount > 0)
            {
                return true;
            }
        }
    }
}
