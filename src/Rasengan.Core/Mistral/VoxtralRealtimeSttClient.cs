using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Rasengan.Core.Abstractions;

namespace Rasengan.Core.Mistral;

public sealed class VoxtralRealtimeSttClient : IVoxtralSttClient
{
    public const string DefaultRealtimeEndpoint = "wss://api.mistral.ai/v1/audio/transcriptions/realtime";

    private readonly string _endpoint;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly StringBuilder _turnTranscript = new();
    private readonly object _transcriptLock = new();

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _turnDrainCts;
    private Channel<string>? _outboundChannel;
    private Task? _receiveLoopTask;
    private Task? _sendLoopTask;

    public event Action? SpeechStarted;
    public event Action? SpeechStopped;
    public event Action<string>? TranscriptDelta;
    public event Action<string>? TranscriptCompleted;
    public event Action<string>? ErrorOccurred;
    public event Action? Disconnected;

    private volatile bool _deliberateDisconnect;

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public VoxtralRealtimeSttClient(string endpoint = DefaultRealtimeEndpoint)
    {
        _endpoint = endpoint;
    }

    public async Task ConnectAsync(string apiKey, string model, int targetStreamingDelayMs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Mistral API key is required for Voxtral Realtime STT.");
        }

        string normalizedModel = NormalizeSttModelId(model);

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
            _deliberateDisconnect = false;

            var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Bearer {apiKey.Trim()}");
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

            // Strict 10s handshake timeout so stalled networks/firewalls can never wedge activation
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));

            try
            {
                var uri = new Uri($"{_endpoint}?model={Uri.EscapeDataString(normalizedModel)}");
                await ws.ConnectAsync(uri, handshakeCts.Token).ConfigureAwait(false);

                // Wait for initial session.created frame before transmitting session.update
                string? firstMsg = await ReceiveSingleMessageAsync(ws, handshakeCts.Token).ConfigureAwait(false);
                if (firstMsg is not null && firstMsg.Contains("\"type\":\"error\"", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Voxtral STT rejected session: {firstMsg}");
                }

                string sessionUpdateJson = BuildSessionUpdatePayload(targetStreamingDelayMs);
                await SendRawTextAsync(ws, sessionUpdateJson, handshakeCts.Token).ConfigureAwait(false);

                // Wait for session.updated acknowledgment before starting audio stream
                string? ackMsg = await ReceiveSingleMessageAsync(ws, handshakeCts.Token).ConfigureAwait(false);
                if (ackMsg is not null && ackMsg.Contains("\"type\":\"error\"", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Voxtral STT session.update failed: {ackMsg}");
                }
            }
            catch
            {
                ws.Dispose();
                throw;
            }

            _ws = ws;
            _sessionCts = new CancellationTokenSource();
            _outboundChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            lock (_transcriptLock)
            {
                _turnTranscript.Clear();
            }

            _sendLoopTask = Task.Run(() => RunSendLoopAsync(ws, _outboundChannel.Reader, _sessionCts.Token));
            _receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(ws, _sessionCts.Token));
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public static string NormalizeSttModelId(string model)
    {
        string trimmed = string.IsNullOrWhiteSpace(model) ? "voxtral-mini-transcribe-realtime-3-1" : model.Trim();
        // Auto-repair legacy dotted version strings (e.g. 3.1 -> 3-1)
        if (trimmed.Equals("voxtral-mini-transcribe-realtime-3.1", StringComparison.OrdinalIgnoreCase))
        {
            return "voxtral-mini-transcribe-realtime-3-1";
        }

        return trimmed;
    }

    public Task SendAudioChunkAsync(ReadOnlyMemory<byte> pcm16kMono16, CancellationToken ct)
    {
        Channel<string>? channel = _outboundChannel;
        if (channel is null || !IsConnected || pcm16kMono16.IsEmpty)
        {
            return Task.CompletedTask;
        }

        string frame = BuildInputAudioAppendPayload(pcm16kMono16.Span);
        channel.Writer.TryWrite(frame);
        return Task.CompletedTask;
    }

    public Task CommitAudioAsync(CancellationToken ct)
    {
        Channel<string>? channel = _outboundChannel;
        if (channel is null || !IsConnected)
        {
            return Task.CompletedTask;
        }

        channel.Writer.TryWrite("""{"type":"input_audio.flush"}""");
        return Task.CompletedTask;
    }

    public async Task DisconnectAsync()
    {
        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public static string BuildSessionUpdatePayload(int targetStreamingDelayMs)
    {
        int clampedDelay = Math.Clamp(targetStreamingDelayMs, 80, 2400);
        var payload = new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["audio_format"] = new JsonObject
                {
                    ["encoding"] = "pcm_s16le",
                    ["sample_rate"] = 16000
                },
                ["language"] = "en",
                ["target_streaming_delay_ms"] = clampedDelay,
                ["turn_detection"] = new JsonObject
                {
                    ["start_threshold"] = 0.50,
                    ["eager_end_threshold"] = 0.50,
                    ["end_threshold"] = 0.35,
                    ["min_silence_ms"] = 260,
                    ["end_timeout_ms"] = 1400
                }
            }
        };
        return payload.ToJsonString();
    }

    public static string BuildInputAudioAppendPayload(ReadOnlySpan<byte> pcm16k)
    {
        string b64 = Convert.ToBase64String(pcm16k);
        return $"{{\"type\":\"input_audio.append\",\"audio\":\"{b64}\"}}";
    }

    public void ProcessServerEventJson(string json, int turnEndDrainMs = 55)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                return;
            }

            string eventType = typeEl.GetString()!;
            switch (eventType)
            {
                case "turn.start":
                case "turn.resume":
                case "speech_started":
                case "input_audio_buffer.speech_started":
                    CancelPendingTurnDrain();
                    SpeechStarted?.Invoke();
                    break;

                case "turn.end":
                case "speech_stopped":
                case "input_audio_buffer.speech_stopped":
                    SpeechStopped?.Invoke();
                    // Voxtral 3.1 may still emit trailing transcription.text.delta chunks briefly after turn.end;
                    // allow a short drain window (0 ms in synchronous unit tests) before committing the turn.
                    ScheduleTurnTranscriptFlush(turnEndDrainMs);
                    break;

                case "transcription.text.delta":
                {
                    string? delta = ReadString(root, "text") ?? ReadString(root, "delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        string accumulated;
                        lock (_transcriptLock)
                        {
                            _turnTranscript.Append(delta);
                            accumulated = _turnTranscript.ToString();
                        }

                        TranscriptDelta?.Invoke(accumulated);
                    }

                    break;
                }

                case "transcription.done":
                case "transcription.segment":
                {
                    CancelPendingTurnDrain();
                    string? finalText = ReadString(root, "text");
                    lock (_transcriptLock)
                    {
                        if (string.IsNullOrWhiteSpace(finalText))
                        {
                            finalText = _turnTranscript.ToString();
                        }

                        _turnTranscript.Clear();
                    }

                    finalText = finalText?.Trim();
                    if (!string.IsNullOrWhiteSpace(finalText))
                    {
                        TranscriptCompleted?.Invoke(finalText);
                    }

                    break;
                }

                case "error":
                {
                    string msg = ExtractErrorMessage(root);
                    ErrorOccurred?.Invoke(msg);
                    break;
                }
            }
        }
        catch (JsonException ex)
        {
            ErrorOccurred?.Invoke($"Malformed Voxtral STT frame: {ex.Message}");
        }
    }

    private void ScheduleTurnTranscriptFlush(int drainMs)
    {
        if (drainMs <= 0)
        {
            FlushTurnTranscriptIfPending();
            return;
        }

        CancellationTokenSource drainCts;
        lock (_transcriptLock)
        {
            _turnDrainCts?.Cancel();
            _turnDrainCts?.Dispose();
            drainCts = new CancellationTokenSource();
            _turnDrainCts = drainCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(drainMs, drainCts.Token).ConfigureAwait(false);
                FlushTurnTranscriptIfPending();
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelPendingTurnDrain()
    {
        lock (_transcriptLock)
        {
            _turnDrainCts?.Cancel();
            _turnDrainCts?.Dispose();
            _turnDrainCts = null;
        }
    }

    private void FlushTurnTranscriptIfPending()
    {
        string? pending;
        lock (_transcriptLock)
        {
            pending = _turnTranscript.ToString().Trim();
            if (pending.Length > 0)
            {
                _turnTranscript.Clear();
            }
        }

        if (!string.IsNullOrWhiteSpace(pending))
        {
            TranscriptCompleted?.Invoke(pending);
        }
    }

    private async Task RunSendLoopAsync(ClientWebSocket ws, ChannelReader<string> reader, CancellationToken ct)
    {
        try
        {
            await foreach (string message in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ws.State != WebSocketState.Open)
                {
                    break;
                }

                await SendRawTextAsync(ws, message, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Voxtral STT send error: {ex.Message}");
        }
    }

    private async Task RunReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    ProcessServerEventJson(json);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Voxtral STT receive error: {ex.Message}");
        }
        finally
        {
            if (!_deliberateDisconnect && !ct.IsCancellationRequested)
            {
                Disconnected?.Invoke();
            }
        }
    }

    private static async Task<string?> ReceiveSingleMessageAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task SendRawTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    private async Task DisconnectCoreAsync()
    {
        _deliberateDisconnect = true;
        CancelPendingTurnDrain();
        _outboundChannel?.Writer.TryComplete();
        _outboundChannel = null;

        if (_sessionCts is not null)
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
        }

        if (_ws is not null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", closeCts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
            }

            _ws.Dispose();
            _ws = null;
        }

        if (_sendLoopTask is not null)
        {
            try { await _sendLoopTask.ConfigureAwait(false); } catch { }
            _sendLoopTask = null;
        }

        if (_receiveLoopTask is not null)
        {
            try { await _receiveLoopTask.ConfigureAwait(false); } catch { }
            _receiveLoopTask = null;
        }

        _sessionCts?.Dispose();
        _sessionCts = null;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string ExtractErrorMessage(JsonElement root)
    {
        if (root.TryGetProperty("error", out JsonElement errEl))
        {
            if (errEl.ValueKind == JsonValueKind.String) return errEl.GetString() ?? "Unknown STT error";
            if (errEl.ValueKind == JsonValueKind.Object)
            {
                return ReadString(errEl, "message") ?? errEl.ToString();
            }
        }

        return ReadString(root, "message") ?? "Unknown Voxtral STT error";
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _connectLock.Dispose();
    }
}
