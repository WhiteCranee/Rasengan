using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rasengan.Core.Abstractions;

namespace Rasengan.Core.Mistral;

public sealed class VoxtralRealtimeTtsClient : IVoxtralTtsClient, IDisposable
{
    public const string DefaultRealtimeEndpoint = "wss://api.mistral.ai/v1/audio/speech/realtime";
    public const string DefaultHttpEndpoint = "https://api.mistral.ai/v1/audio/speech";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _realtimeEndpoint;
    private readonly string _httpEndpoint;

    public VoxtralRealtimeTtsClient(
        HttpClient? httpClient = null,
        string realtimeEndpoint = DefaultRealtimeEndpoint,
        string httpEndpoint = DefaultHttpEndpoint)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _realtimeEndpoint = realtimeEndpoint;
        _httpEndpoint = httpEndpoint;
    }

    public async Task<IVoxtralTtsStreamSession> OpenStreamSessionAsync(
        string apiKey,
        string model,
        string voiceId,
        Action<ReadOnlyMemory<byte>> onPcm24kAudio,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Mistral API key is required for Voxtral TTS.");
        }

        try
        {
            var session = new RealtimeWebSocketSession(_realtimeEndpoint, apiKey.Trim(), model, voiceId, onPcm24kAudio);
            await session.ConnectAsync(ct).ConfigureAwait(false);
            return session;
        }
        catch when (!ct.IsCancellationRequested)
        {
            // Seamless fallback: buffer sentence chunks and stream via HTTP /v1/audio/speech (PCM 24kHz)
            return new HttpFallbackTtsSession(this, apiKey.Trim(), model, voiceId, onPcm24kAudio);
        }
    }

    public async Task SpeakAsync(
        string apiKey,
        string model,
        string voiceId,
        string text,
        Action<ReadOnlyMemory<byte>> onPcm24kAudio,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        await using IVoxtralTtsStreamSession session = await OpenStreamSessionAsync(
            apiKey,
            model,
            voiceId,
            onPcm24kAudio,
            ct).ConfigureAwait(false);

        await session.AppendTextAsync(text, ct).ConfigureAwait(false);
        await session.FlushAsync(ct).ConfigureAwait(false);
        await session.CompleteAsync(ct).ConfigureAwait(false);
    }

    internal async Task StreamHttpSpeechAsync(
        string apiKey,
        string model,
        string voiceId,
        string text,
        Action<ReadOnlyMemory<byte>> onPcm24kAudio,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["input"] = text,
            ["voice_id"] = voiceId,
            ["response_format"] = "wav",
            ["stream"] = true
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, _httpEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Voxtral HTTP TTS error {(int)response.StatusCode}: {err}");
        }

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        if (mediaType is not null &&
            (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)))
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                string trimmed = line.Trim();
                if (trimmed.StartsWith("data:", StringComparison.Ordinal))
                {
                    trimmed = trimmed[5..].Trim();
                }

                if (trimmed.Length == 0 || trimmed == "[DONE]")
                {
                    continue;
                }

                if (TryExtractAudioDeltaBytes(trimmed, out byte[]? raw) && raw is { Length: > 0 })
                {
                    ReadOnlyMemory<byte> pcm = StripWavHeaderIfPresent(raw);
                    if (!pcm.IsEmpty)
                    {
                        onPcm24kAudio(pcm);
                    }
                }
            }
        }
        else
        {
            byte[] buf = new byte[8192];
            bool firstChunk = true;
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                ReadOnlyMemory<byte> chunk = buf.AsMemory(0, read);
                if (firstChunk)
                {
                    firstChunk = false;
                    chunk = StripWavHeaderIfPresent(chunk);
                }

                if (!chunk.IsEmpty)
                {
                    onPcm24kAudio(chunk);
                }
            }
        }
    }

    public static string BuildSessionUpdatePayload(string voiceId)
    {
        var obj = new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["voice"] = voiceId,
                ["response_format"] = "wav",
                ["expressiveness"] = 1.2
            }
        };
        return obj.ToJsonString();
    }

    /// <summary>
    /// Strips a leading RIFF/WAVE header (typically 44 bytes) from the first audio chunk
    /// so downstream 24kHz 16-bit mono PCM playback receives pure sample-aligned audio with zero start click.
    /// </summary>
    public static ReadOnlyMemory<byte> StripWavHeaderIfPresent(ReadOnlyMemory<byte> chunk)
    {
        ReadOnlySpan<byte> span = chunk.Span;
        if (span.Length < 12 ||
            span[0] != (byte)'R' || span[1] != (byte)'I' || span[2] != (byte)'F' || span[3] != (byte)'F' ||
            span[8] != (byte)'W' || span[9] != (byte)'A' || span[10] != (byte)'V' || span[11] != (byte)'E')
        {
            return chunk;
        }

        // Locate the "data" subchunk marker cleanly (handles standard 44-byte headers and extended RIFF metadata).
        int searchLimit = Math.Min(span.Length - 8, 256);
        for (int i = 12; i <= searchLimit; i++)
        {
            if (span[i] == (byte)'d' && span[i + 1] == (byte)'a' && span[i + 2] == (byte)'t' && span[i + 3] == (byte)'a')
            {
                int pcmOffset = i + 8;
                return pcmOffset < chunk.Length ? chunk[pcmOffset..] : ReadOnlyMemory<byte>.Empty;
            }
        }

        return chunk.Length > 44 ? chunk[44..] : ReadOnlyMemory<byte>.Empty;
    }

    public static string BuildInputTextAppendPayload(string textDelta)
    {
        var obj = new JsonObject
        {
            ["type"] = "input_text.append",
            ["text"] = textDelta
        };
        return obj.ToJsonString();
    }

    public static bool TryExtractAudioDeltaBytes(string json, out byte[]? pcmBytes)
    {
        pcmBytes = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("audio_data", out JsonElement audioDataEl) &&
                audioDataEl.ValueKind == JsonValueKind.String)
            {
                string? b64 = audioDataEl.GetString();
                if (!string.IsNullOrEmpty(b64))
                {
                    pcmBytes = Convert.FromBase64String(b64);
                    return true;
                }
            }

            if (root.TryGetProperty("audio", out JsonElement audioEl) &&
                audioEl.ValueKind == JsonValueKind.String)
            {
                string? b64 = audioEl.GetString();
                if (!string.IsNullOrEmpty(b64))
                {
                    pcmBytes = Convert.FromBase64String(b64);
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class RealtimeWebSocketSession : IVoxtralTtsStreamSession
    {
        private readonly string _endpoint;
        private readonly string _apiKey;
        private readonly string _model;
        private readonly string _voiceId;
        private readonly Action<ReadOnlyMemory<byte>> _onPcm;
        private readonly ClientWebSocket _ws = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly TaskCompletionSource _doneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _receiveCts;
        private Task? _receiveTask;
        private bool _hasSentText;

        public RealtimeWebSocketSession(
            string endpoint,
            string apiKey,
            string model,
            string voiceId,
            Action<ReadOnlyMemory<byte>> onPcm)
        {
            _endpoint = endpoint;
            _apiKey = apiKey;
            _model = model;
            _voiceId = voiceId;
            _onPcm = onPcm;
        }

        public async Task ConnectAsync(CancellationToken ct)
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(10));

            _ws.Options.SetRequestHeader("Authorization", $"Bearer {_apiKey}");
            var uri = new Uri($"{_endpoint}?model={Uri.EscapeDataString(_model)}");
            await _ws.ConnectAsync(uri, handshakeCts.Token).ConfigureAwait(false);

            // Wait briefly for initial session.created, then send session.update
            string? firstMsg = await ReceiveSingleMessageAsync(handshakeCts.Token).ConfigureAwait(false);
            if (firstMsg is not null && firstMsg.Contains("\"error\"", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Voxtral TTS session rejected: {firstMsg}");
            }

            await SendJsonAsync(BuildSessionUpdatePayload(_voiceId), handshakeCts.Token).ConfigureAwait(false);

            _receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token));
        }

        public async Task AppendTextAsync(string textDelta, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(textDelta) || _ws.State != WebSocketState.Open)
            {
                return;
            }

            _hasSentText = true;
            await SendJsonAsync(BuildInputTextAppendPayload(textDelta), ct).ConfigureAwait(false);
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            if (!_hasSentText || _ws.State != WebSocketState.Open)
            {
                return;
            }

            await SendJsonAsync("""{"type":"input_text.flush"}""", ct).ConfigureAwait(false);
        }

        public async Task CompleteAsync(CancellationToken ct)
        {
            if (_ws.State == WebSocketState.Open)
            {
                if (_hasSentText)
                {
                    await SendJsonAsync("""{"type":"input_text.end"}""", ct).ConfigureAwait(false);
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(20));
                    try
                    {
                        await _doneTcs.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }

        private async Task SendJsonAsync(string json, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task<string?> ReceiveSingleMessageAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[32 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            _doneTcs.TrySetResult();
                            return;
                        }

                        ms.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        continue;
                    }

                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl) ||
                        typeEl.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string evType = typeEl.GetString()!;
                    if (evType == "speech.audio.delta" &&
                        TryExtractAudioDeltaBytes(json, out byte[]? raw) &&
                        raw is { Length: > 0 })
                    {
                        ReadOnlyMemory<byte> pcm = StripWavHeaderIfPresent(raw);
                        if (!pcm.IsEmpty)
                        {
                            _onPcm(pcm);
                        }
                    }
                    else if (evType is "speech.audio.done" or "error")
                    {
                        _doneTcs.TrySetResult();
                    }
                }
            }
            catch
            {
                _doneTcs.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _doneTcs.TrySetResult();
            if (_receiveCts is not null)
            {
                await _receiveCts.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", closeCts.Token)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
            }

            if (_receiveTask is not null)
            {
                try { await _receiveTask.ConfigureAwait(false); } catch { }
            }

            _ws.Dispose();
            _receiveCts?.Dispose();
            _sendLock.Dispose();
        }
    }

    private sealed class HttpFallbackTtsSession : IVoxtralTtsStreamSession
    {
        private readonly VoxtralRealtimeTtsClient _owner;
        private readonly string _apiKey;
        private readonly string _model;
        private readonly string _voiceId;
        private readonly Action<ReadOnlyMemory<byte>> _onPcm;
        private readonly StringBuilder _buffer = new();

        public HttpFallbackTtsSession(
            VoxtralRealtimeTtsClient owner,
            string apiKey,
            string model,
            string voiceId,
            Action<ReadOnlyMemory<byte>> onPcm)
        {
            _owner = owner;
            _apiKey = apiKey;
            _model = model;
            _voiceId = voiceId;
            _onPcm = onPcm;
        }

        public Task AppendTextAsync(string textDelta, CancellationToken ct)
        {
            _buffer.Append(textDelta);
            return Task.CompletedTask;
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            string text = _buffer.ToString().Trim();
            _buffer.Clear();
            if (text.Length > 0)
            {
                await _owner.StreamHttpSpeechAsync(_apiKey, _model, _voiceId, text, _onPcm, ct).ConfigureAwait(false);
            }
        }

        public Task CompleteAsync(CancellationToken ct) => FlushAsync(ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
