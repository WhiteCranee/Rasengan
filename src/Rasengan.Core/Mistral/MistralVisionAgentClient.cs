using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;

namespace Rasengan.Core.Mistral;

public sealed class MistralVisionAgentClient : IMistralVisionClient, IDisposable
{
    public const string DefaultBaseUrl = "https://api.mistral.ai";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _baseUrl;

    public MistralVisionAgentClient(HttpClient? httpClient = null, string baseUrl = DefaultBaseUrl)
    {
        _ownsHttp = httpClient is null;
        if (httpClient is not null)
        {
            _http = httpClient;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(4),
                EnableMultipleHttp2Connections = true,
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Brotli
            };
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60),
                DefaultRequestVersion = new Version(2, 0),
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
        }

        _baseUrl = baseUrl.TrimEnd('/');
    }

    public static bool IsLocalEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return uri.IsLoopback ||
               uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("127.0.0.1", StringComparison.Ordinal);
    }

    public static bool IsMistralEndpoint(string? baseUrl) =>
        string.IsNullOrWhiteSpace(baseUrl) ||
        baseUrl.Contains("mistral.ai", StringComparison.OrdinalIgnoreCase);

    private string ResolveBaseUrl(string? baseUrlOverride)
    {
        string raw = string.IsNullOrWhiteSpace(baseUrlOverride) ? _baseUrl : baseUrlOverride.Trim();
        raw = raw.TrimEnd('/');
        if (raw.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[..^3];
        }

        return raw;
    }

    public async Task<ConnectionCheckResult> VerifyConnectionAsync(
        string apiKey,
        string requestedModel,
        CancellationToken ct,
        string? baseUrlOverride = null)
    {
        string effectiveBaseUrl = ResolveBaseUrl(baseUrlOverride);
        bool isLocal = IsLocalEndpoint(effectiveBaseUrl);

        if (string.IsNullOrWhiteSpace(apiKey) && !isLocal)
        {
            return new ConnectionCheckResult(false, "No API key configured.", 0, false);
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{effectiveBaseUrl}/v1/models");
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                if (MistralBillingException.TryParse(resp.StatusCode, body, out MistralBillingException? billing))
                {
                    return new ConnectionCheckResult(false, billing!.UserFriendlyMessage, 0, false, IsBillingBlocked: true);
                }

                return new ConnectionCheckResult(false, $"HTTP {(int)resp.StatusCode}: {TruncateError(body)}", 0, false);
            }

            using JsonDocument doc = JsonDocument.Parse(body);
            int count = 0;
            bool hasModel = false;
            var availableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in data.EnumerateArray())
                {
                    count++;
                    if (item.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        string id = idEl.GetString()!;
                        availableIds.Add(id);
                        if (string.Equals(id, requestedModel, StringComparison.OrdinalIgnoreCase))
                        {
                            hasModel = true;
                        }
                    }
                }
            }

            string? recommended = hasModel
                ? requestedModel
                : IsMistralEndpoint(effectiveBaseUrl)
                    ? RasenganSettings.AvailableVisionModels.FirstOrDefault(m => availableIds.Contains(m))
                    : availableIds.FirstOrDefault();

            string summary = hasModel
                ? $"Connected! {count} models available — '{requestedModel}' ready."
                : recommended is not null
                    ? $"Connected ({count} models) — auto-switching to available '{recommended}'."
                    : $"Connected ({count} models), but '{requestedModel}' was not listed; check your model ID.";

            return new ConnectionCheckResult(true, summary, count, hasModel, RecommendedModel: recommended);
        }
        catch (Exception ex)
        {
            return new ConnectionCheckResult(false, $"Connection failed: {ex.Message}", 0, false);
        }
    }

    public async Task<MistralTurnResult> StreamTurnAsync(
        string apiKey,
        string model,
        AgentMode mode,
        IReadOnlyList<MistralMessage> messages,
        Action<string>? onTextDelta,
        CancellationToken ct,
        string? reasoningEffort = "low",
        string? baseUrlOverride = null)
    {
        string effectiveBaseUrl = ResolveBaseUrl(baseUrlOverride);
        bool isLocal = IsLocalEndpoint(effectiveBaseUrl);
        bool isMistral = IsMistralEndpoint(effectiveBaseUrl);

        if (string.IsNullOrWhiteSpace(apiKey) && !isLocal)
        {
            throw new InvalidOperationException("API key is not configured.");
        }

        string activeModel = model;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            JsonObject payload = BuildChatRequestPayload(
                activeModel,
                mode,
                messages,
                stream: true,
                reasoningEffort,
                out int attachedImageBytes,
                allowReasoningEffort: isMistral);
            string jsonBody = payload.ToJsonString();
            int payloadBytes = Encoding.UTF8.GetByteCount(jsonBody);

            var sw = Stopwatch.StartNew();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{effectiveBaseUrl}/v1/chat/completions");
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            }

            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            long uploadAndHeadersMs = sw.ElapsedMilliseconds;

            if (!response.IsSuccessStatusCode)
            {
                string errBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (MistralBillingException.TryParse(response.StatusCode, errBody, out MistralBillingException? billingEx))
                {
                    throw billingEx!;
                }

                int codeNum = (int)response.StatusCode;
                // Auto-fallback to mistral-small-latest only on Mistral endpoint if tier doesn't have requested model
                if (attempt == 0 &&
                    isMistral &&
                    (codeNum == 404 || errBody.Contains("invalid_model", StringComparison.OrdinalIgnoreCase)) &&
                    !string.Equals(activeModel, "mistral-small-latest", StringComparison.OrdinalIgnoreCase))
                {
                    activeModel = "mistral-small-latest";
                    continue;
                }

                if (attempt == 0 && (codeNum == 429 || codeNum is 500 or 502 or 503 or 504))
                {
                    await Task.Delay(450, ct).ConfigureAwait(false);
                    continue;
                }

                throw MistralApiException.FromResponse(response.StatusCode, response.ReasonPhrase, errBody);
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            return await ParseSseStreamAsync(
                reader,
                onTextDelta,
                ct,
                sw,
                payloadBytes,
                attachedImageBytes,
                uploadAndHeadersMs).ConfigureAwait(false);
        }

        throw new InvalidOperationException("API request failed after retry.");
    }

    public static JsonObject BuildChatRequestPayload(
        string model,
        AgentMode mode,
        IReadOnlyList<MistralMessage> messages,
        bool stream,
        string? reasoningEffort = "low") =>
        BuildChatRequestPayload(model, mode, messages, stream, reasoningEffort, out _, allowReasoningEffort: true);

    public static JsonObject BuildChatRequestPayload(
        string model,
        AgentMode mode,
        IReadOnlyList<MistralMessage> messages,
        bool stream,
        string? reasoningEffort,
        out int attachedImageBytes,
        bool allowReasoningEffort = true)
    {
        List<MistralMessage> sanitized = EnsureBalancedToolHistory(messages);
        var msgArray = new JsonArray();
        attachedImageBytes = 0;

        // Smart image retention:
        // - Normally keep ONLY the latest full-screen image (low upload & prefill tokens).
        // - When the latest image is a "Zoom crop", keep BOTH the latest full-screen image AND the zoom crop
        //   so Mistral NEVER goes blind to the global desktop while zooming!
        int lastImageIdx = -1;
        int lastFullScreenIdx = -1;
        for (int idx = 0; idx < sanitized.Count; idx++)
        {
            MistralMessage m = sanitized[idx];
            if (m.ImageJpeg is { Length: > 0 })
            {
                lastImageIdx = idx;
                if (!string.Equals(m.ImageCaption, "Zoom crop", StringComparison.OrdinalIgnoreCase))
                {
                    lastFullScreenIdx = idx;
                }
            }
        }

        // Track the last 2 user message indices so we compact verbose historical "Marks:\n#1..." lists on older turns
        // (saves ~4,000-6,000 stale junk tokens per turn and keeps Mistral's attention razor-sharp!)
        var userIndices = new List<int>();
        for (int idx = 0; idx < sanitized.Count; idx++)
        {
            if (sanitized[idx].Role == "user")
            {
                userIndices.Add(idx);
            }
        }

        int freshUserCutoff = userIndices.Count >= 2 ? userIndices[^2] : 0;

        for (int idx = 0; idx < sanitized.Count; idx++)
        {
            MistralMessage msg = sanitized[idx];
            var obj = new JsonObject
            {
                ["role"] = msg.Role
            };

            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                obj["content"] = msg.Text ?? string.Empty;
                var tcArray = new JsonArray();
                foreach (AgentAction action in msg.ToolCalls)
                {
                    tcArray.Add(new JsonObject
                    {
                        ["id"] = action.ToolCallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = ToolNameForKind(action.Kind),
                            ["arguments"] = SerializeActionArguments(action)
                        }
                    });
                }

                obj["tool_calls"] = tcArray;
            }
            else if (msg.Role == "tool")
            {
                obj["tool_call_id"] = msg.ToolCallId ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(msg.ToolName))
                {
                    obj["name"] = msg.ToolName;
                }

                obj["content"] = msg.Text ?? "{}";
            }
            else if (msg.ImageJpeg is { Length: > 0 })
            {
                bool keepImage = idx == lastImageIdx ||
                                 (lastImageIdx >= 0 &&
                                  string.Equals(sanitized[lastImageIdx].ImageCaption, "Zoom crop", StringComparison.OrdinalIgnoreCase) &&
                                  idx == lastFullScreenIdx);

                string textForPayload = idx < freshUserCutoff
                    ? CompactHistoricalUserObservation(msg.Text)
                    : (msg.Text ?? string.Empty);

                if (keepImage)
                {
                    attachedImageBytes += msg.ImageJpeg.Length;
                    var parts = new JsonArray();
                    if (!string.IsNullOrWhiteSpace(textForPayload))
                    {
                        parts.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = textForPayload
                        });
                    }

                    string dataUri = $"data:image/jpeg;base64,{Convert.ToBase64String(msg.ImageJpeg)}";
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = dataUri
                        }
                    });
                    obj["content"] = parts;
                }
                else
                {
                    string fallbackText = string.IsNullOrWhiteSpace(textForPayload)
                        ? (msg.ImageCaption ?? "[Prev frame]")
                        : textForPayload;
                    obj["content"] = fallbackText;
                }
            }
            else
            {
                string contentText = msg.Role == "user" && idx < freshUserCutoff
                    ? CompactHistoricalUserObservation(msg.Text)
                    : (msg.Text ?? string.Empty);
                obj["content"] = contentText;
            }

            msgArray.Add(obj);
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = msgArray,
            ["tools"] = MistralToolSchemas.BuildTools(mode),
            ["tool_choice"] = "auto",
            ["max_tokens"] = 4096,
            ["stream"] = stream
        };

        // Hybrid reasoning models (Mistral 5 Flash/Nano, Mistral Large 4) control temperature via reasoning_effort
        // and reject non-1.0 temperature values (HTTP 400 code 3051). Omit temperature for reasoning models.
        if (allowReasoningEffort && SupportsReasoningEffort(model))
        {
            string normalizedEffort = (reasoningEffort ?? "low").Trim().ToLowerInvariant() switch
            {
                "high" => "high",
                "max" => "max",
                _ => "low"
            };
            payload["reasoning_effort"] = normalizedEffort;
        }
        else
        {
            payload["temperature"] = 0.2;
        }

        return payload;
    }

    public static bool SupportsReasoningEffort(string model) =>
        model.StartsWith("mistral-5-", StringComparison.OrdinalIgnoreCase) ||
        model.StartsWith("mistral-large-4", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Guarantees strict Mistral API message ordering invariants:
    /// 1. System message stays first, followed by a user message (never leading orphan tool/assistant).
    /// 2. Every assistant tool_call has a unique ID and an exact matching tool response immediately after it.
    /// 3. Consecutive user messages (e.g. after an interrupted/failed turn) are coalesced cleanly.
    /// </summary>
    public static List<MistralMessage> EnsureBalancedToolHistory(IReadOnlyList<MistralMessage> messages)
    {
        var result = new List<MistralMessage>(messages.Count + 4);
        int i = 0;

        while (i < messages.Count)
        {
            MistralMessage msg = messages[i];

            // Drop stray orphan tool messages
            if (msg.Role == "tool")
            {
                i++;
                continue;
            }

            // Drop stray empty assistant messages (e.g. if a reasoning model exhausted output tokens before emitting text/tool calls)
            // Prevents Mistral HTTP 400 code 3240 ("Assistant message must have either content or tool_calls, but not none").
            if (msg.Role == "assistant" &&
                string.IsNullOrWhiteSpace(msg.Text) &&
                msg.ToolCalls is not { Count: > 0 })
            {
                i++;
                continue;
            }

            // Never emit an assistant message before any user message exists (e.g. after pruning)
            if (msg.Role == "assistant" && !result.Any(static m => m.Role == "user"))
            {
                i++;
                while (i < messages.Count && messages[i].Role == "tool")
                {
                    i++;
                }

                continue;
            }

            // Coalesce consecutive user messages (keeps latest screenshot + combined intent cleanly)
            if (msg.Role == "user" && result.Count > 0 && result[^1].Role == "user")
            {
                MistralMessage prev = result[^1];
                string mergedText = string.IsNullOrWhiteSpace(prev.Text)
                    ? (msg.Text ?? string.Empty)
                    : string.IsNullOrWhiteSpace(msg.Text)
                        ? prev.Text
                        : $"{prev.Text}\n\n[Updated user message]\n{msg.Text}";

                result[^1] = new MistralMessage(
                    Role: "user",
                    Text: mergedText,
                    ImageJpeg: msg.ImageJpeg ?? prev.ImageJpeg,
                    ImageCaption: msg.ImageCaption ?? prev.ImageCaption);
                i++;
                continue;
            }

            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 })
            {
                // Deduplicate any repeated tool_call IDs
                var uniqueCalls = new List<AgentAction>(msg.ToolCalls.Count);
                var expected = new Dictionary<string, AgentAction>(StringComparer.Ordinal);
                foreach (AgentAction tc in msg.ToolCalls)
                {
                    string safeId = string.IsNullOrWhiteSpace(tc.ToolCallId) ? Guid.NewGuid().ToString("N")[..9] : tc.ToolCallId;
                    if (expected.ContainsKey(safeId))
                    {
                        safeId = Guid.NewGuid().ToString("N")[..9];
                    }

                    AgentAction normalized = safeId == tc.ToolCallId ? tc : tc with { ToolCallId = safeId };
                    uniqueCalls.Add(normalized);
                    expected[safeId] = normalized;
                }

                result.Add(msg with { ToolCalls = uniqueCalls });
                i++;

                var answered = new HashSet<string>(StringComparer.Ordinal);
                while (i < messages.Count && messages[i].Role == "tool")
                {
                    MistralMessage toolMsg = messages[i];
                    if (toolMsg.ToolCallId is not null &&
                        expected.ContainsKey(toolMsg.ToolCallId) &&
                        answered.Add(toolMsg.ToolCallId))
                    {
                        result.Add(toolMsg);
                    }

                    i++;
                }

                foreach (AgentAction tc in uniqueCalls)
                {
                    if (!answered.Contains(tc.ToolCallId))
                    {
                        result.Add(new MistralMessage(
                            Role: "tool",
                            Text: """{"ok":false,"interrupted":true,"reason":"Interrupted before completion"}""",
                            ToolCallId: tc.ToolCallId,
                            ToolName: ToolNameForKind(tc.Kind)));
                    }
                }

                continue;
            }

            result.Add(msg);
            i++;
        }

        return result;
    }

    public static async Task<MistralTurnResult> ParseSseStreamAsync(
        TextReader reader,
        Action<string>? onTextDelta,
        CancellationToken ct,
        Stopwatch? stopwatch = null,
        int payloadBytes = 0,
        int attachedImageBytes = 0,
        long uploadAndHeadersMs = 0)
    {
        var textBuilder = new StringBuilder();
        var pendingToolCalls = new SortedDictionary<int, ToolCallAccumulator>();
        string? finishReason = null;
        TokenUsage? usage = null;
        long ttftMs = -1;
        long firstVisibleMs = -1;

        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> payloadSpan = line.AsSpan(5).Trim();
            if (payloadSpan.IsEmpty)
            {
                continue;
            }

            if (payloadSpan.SequenceEqual("[DONE]"))
            {
                break;
            }

            if (ttftMs < 0 && stopwatch is not null)
            {
                ttftMs = stopwatch.ElapsedMilliseconds;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(payloadSpan.ToString());
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("usage", out JsonElement usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                int promptTok = ReadInt(usageEl, "prompt_tokens") ?? 0;
                int compTok = ReadInt(usageEl, "completion_tokens") ?? 0;
                int totalTok = ReadInt(usageEl, "total_tokens") ?? (promptTok + compTok);
                int cachedTok = 0;
                if (usageEl.TryGetProperty("prompt_tokens_details", out JsonElement ptd) && ptd.ValueKind == JsonValueKind.Object)
                {
                    cachedTok = ReadInt(ptd, "cached_tokens") ?? 0;
                }

                usage = new TokenUsage(promptTok, compTok, totalTok, cachedTok);
            }

            if (!root.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                continue;
            }

            JsonElement choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out JsonElement fr) && fr.ValueKind == JsonValueKind.String)
            {
                finishReason = fr.GetString();
            }

            if (!choice.TryGetProperty("delta", out JsonElement delta) || delta.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (delta.TryGetProperty("content", out JsonElement contentEl))
            {
                string? chunk = ExtractVisibleTextChunk(contentEl);
                if (!string.IsNullOrEmpty(chunk))
                {
                    if (firstVisibleMs < 0 && stopwatch is not null)
                    {
                        firstVisibleMs = stopwatch.ElapsedMilliseconds;
                    }

                    textBuilder.Append(chunk);
                    onTextDelta?.Invoke(chunk);
                }
            }

            if (delta.TryGetProperty("tool_calls", out JsonElement tcArray) && tcArray.ValueKind == JsonValueKind.Array)
            {
                if (firstVisibleMs < 0 && stopwatch is not null)
                {
                    firstVisibleMs = stopwatch.ElapsedMilliseconds;
                }
                int fallbackIndex = 0;
                foreach (JsonElement tc in tcArray.EnumerateArray())
                {
                    int idx = tc.TryGetProperty("index", out JsonElement idxEl) && idxEl.TryGetInt32(out int parsedIdx)
                        ? parsedIdx
                        : fallbackIndex;
                    fallbackIndex++;

                    if (!pendingToolCalls.TryGetValue(idx, out ToolCallAccumulator? acc))
                    {
                        acc = new ToolCallAccumulator();
                        pendingToolCalls[idx] = acc;
                    }

                    if (tc.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        string? id = idEl.GetString();
                        if (!string.IsNullOrEmpty(id))
                        {
                            acc.Id = id;
                        }
                    }

                    if (tc.TryGetProperty("function", out JsonElement fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                    {
                        if (fnEl.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                        {
                            acc.Name.Append(nameEl.GetString());
                        }

                        if (fnEl.TryGetProperty("arguments", out JsonElement argsEl) && argsEl.ValueKind == JsonValueKind.String)
                        {
                            acc.Arguments.Append(argsEl.GetString());
                        }
                    }
                }
            }
            }
        }

        var actions = new List<AgentAction>(pendingToolCalls.Count);
        foreach (ToolCallAccumulator acc in pendingToolCalls.Values)
        {
            string callId = string.IsNullOrWhiteSpace(acc.Id) ? Guid.NewGuid().ToString("N")[..9] : acc.Id;
            AgentAction? action = ParseToolCall(callId, acc.Name.ToString(), acc.Arguments.ToString());
            if (action is not null)
            {
                actions.Add(action);
            }
        }

        TurnTimingMetrics? timing = stopwatch is not null
            ? new TurnTimingMetrics(
                PayloadBytes: payloadBytes,
                ImageBytes: attachedImageBytes,
                UploadAndHeadersMs: uploadAndHeadersMs,
                TtftMs: ttftMs >= 0 ? ttftMs : stopwatch.ElapsedMilliseconds,
                FirstVisibleMs: firstVisibleMs >= 0 ? firstVisibleMs : stopwatch.ElapsedMilliseconds,
                TotalStreamMs: stopwatch.ElapsedMilliseconds)
            : null;

        return new MistralTurnResult(textBuilder.ToString().Trim(), actions, finishReason, usage, timing);
    }

    public static AgentAction? ParseToolCall(string toolCallId, string functionName, string argumentsJson)
    {
        ActionKind? kind = functionName.Trim().ToLowerInvariant() switch
        {
            "click" => ActionKind.Click,
            "double_click" => ActionKind.DoubleClick,
            "right_click" => ActionKind.RightClick,
            "move" => ActionKind.Move,
            "drag" => ActionKind.Drag,
            "drag_path" => ActionKind.DragPath,
            "type_text" => ActionKind.TypeText,
            "press_hotkey" => ActionKind.PressHotkey,
            "scroll" => ActionKind.Scroll,
            "focus_window" => ActionKind.FocusWindow,
            "zoom_region" => ActionKind.ZoomRegion,
            "look" => ActionKind.Look,
            "annotate" => ActionKind.Annotate,
            "clear_annotations" => ActionKind.ClearAnnotations,
            "wait" => ActionKind.Wait,
            "done" => ActionKind.Done,
            _ => null
        };

        if (kind is null)
        {
            return null;
        }

        JsonDocument? doc = null;
        try
        {
            string raw = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return new AgentAction(toolCallId, kind.Value, Reason: "Malformed tool arguments");
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new AgentAction(toolCallId, kind.Value);
            }

            List<string>? keys = null;
            if (root.TryGetProperty("keys", out JsonElement keysEl) && keysEl.ValueKind == JsonValueKind.Array)
            {
                keys = new List<string>();
                foreach (JsonElement k in keysEl.EnumerateArray())
                {
                    if (k.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(k.GetString()))
                    {
                        keys.Add(k.GetString()!);
                    }
                }
            }

            AnnotationKind? annotationKind = null;
            string? annKindStr = ReadString(root, "kind");
            if (!string.IsNullOrWhiteSpace(annKindStr))
            {
                annotationKind = annKindStr.Trim().ToLowerInvariant() switch
                {
                    "box" => AnnotationKind.Box,
                    "arrow" => AnnotationKind.Arrow,
                    "callout" => AnnotationKind.Callout,
                    "ripple" => AnnotationKind.Ripple,
                    "spotlight" => AnnotationKind.Spotlight,
                    _ => AnnotationKind.Box
                };
            }

            List<(int X, int Y)>? pathPoints = null;
            if (root.TryGetProperty("points", out JsonElement ptsEl) && ptsEl.ValueKind == JsonValueKind.Array)
            {
                pathPoints = new List<(int X, int Y)>();
                foreach (JsonElement ptEl in ptsEl.EnumerateArray())
                {
                    if (ptEl.ValueKind == JsonValueKind.Array && ptEl.GetArrayLength() >= 2)
                    {
                        int? px = ReadNumericElement(ptEl[0]);
                        int? py = ReadNumericElement(ptEl[1]);
                        if (px.HasValue && py.HasValue)
                        {
                            pathPoints.Add((Math.Clamp(px.Value, 0, 1000), Math.Clamp(py.Value, 0, 1000)));
                        }
                    }
                    else if (ptEl.ValueKind == JsonValueKind.Object)
                    {
                        int? px = ReadInt(ptEl, "x");
                        int? py = ReadInt(ptEl, "y");
                        if (px.HasValue && py.HasValue)
                        {
                            pathPoints.Add((Math.Clamp(px.Value, 0, 1000), Math.Clamp(py.Value, 0, 1000)));
                        }
                    }

                    if (pathPoints.Count >= 64)
                    {
                        break;
                    }
                }
            }

            return new AgentAction(
                ToolCallId: toolCallId,
                Kind: kind.Value,
                MarkId: ReadInt(root, "mark_id"),
                X: ReadInt(root, "x"),
                Y: ReadInt(root, "y"),
                EndX: ReadInt(root, "end_x"),
                EndY: ReadInt(root, "end_y"),
                Width: ReadInt(root, "width"),
                Height: ReadInt(root, "height"),
                Text: ReadString(root, "text"),
                Keys: keys,
                ScrollDeltaX: ReadInt(root, "delta_x"),
                ScrollDeltaY: ReadInt(root, "delta_y"),
                DurationMs: ReadInt(root, "duration_ms"),
                WindowQuery: ReadString(root, "window_query"),
                AnnotationKind: annotationKind,
                Label: ReadString(root, "label"),
                BadgeNumber: ReadInt(root, "badge_number"),
                AccentHex: ReadString(root, "accent_hex"),
                Summary: ReadString(root, "summary"),
                Reason: ReadString(root, "reason"),
                TargetText: ReadString(root, "target_text"),
                PathPoints: pathPoints);
        }
    }

    public static string ToolNameForKind(ActionKind kind) => kind switch
    {
        ActionKind.Click => "click",
        ActionKind.DoubleClick => "double_click",
        ActionKind.RightClick => "right_click",
        ActionKind.Move => "move",
        ActionKind.Drag => "drag",
        ActionKind.DragPath => "drag_path",
        ActionKind.TypeText => "type_text",
        ActionKind.PressHotkey => "press_hotkey",
        ActionKind.Scroll => "scroll",
        ActionKind.FocusWindow => "focus_window",
        ActionKind.ZoomRegion => "zoom_region",
        ActionKind.Look => "look",
        ActionKind.Annotate => "annotate",
        ActionKind.ClearAnnotations => "clear_annotations",
        ActionKind.Wait => "wait",
        ActionKind.Done => "done",
        _ => "wait"
    };

    private static string SerializeActionArguments(AgentAction action)
    {
        var obj = new JsonObject();
        if (action.MarkId.HasValue) obj["mark_id"] = action.MarkId.Value;
        if (action.X.HasValue) obj["x"] = action.X.Value;
        if (action.Y.HasValue) obj["y"] = action.Y.Value;
        if (action.EndX.HasValue) obj["end_x"] = action.EndX.Value;
        if (action.EndY.HasValue) obj["end_y"] = action.EndY.Value;
        if (action.Width.HasValue) obj["width"] = action.Width.Value;
        if (action.Height.HasValue) obj["height"] = action.Height.Value;
        if (action.Text is not null) obj["text"] = action.Text;
        if (action.Keys is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (string k in action.Keys) arr.Add(k);
            obj["keys"] = arr;
        }
        if (action.ScrollDeltaX.HasValue) obj["delta_x"] = action.ScrollDeltaX.Value;
        if (action.ScrollDeltaY.HasValue) obj["delta_y"] = action.ScrollDeltaY.Value;
        if (action.DurationMs.HasValue) obj["duration_ms"] = action.DurationMs.Value;
        if (action.WindowQuery is not null) obj["window_query"] = action.WindowQuery;
        if (action.AnnotationKind.HasValue) obj["kind"] = action.AnnotationKind.Value.ToString().ToLowerInvariant();
        if (action.Label is not null) obj["label"] = action.Label;
        if (action.BadgeNumber.HasValue) obj["badge_number"] = action.BadgeNumber.Value;
        if (action.AccentHex is not null) obj["accent_hex"] = action.AccentHex;
        if (action.Summary is not null) obj["summary"] = action.Summary;
        if (action.Reason is not null) obj["reason"] = action.Reason;
        if (action.TargetText is not null) obj["target_text"] = action.TargetText;
        if (action.PathPoints is { Count: > 0 })
        {
            var pts = new JsonArray();
            foreach ((int x, int y) in action.PathPoints)
            {
                pts.Add(new JsonArray(x, y));
            }

            obj["points"] = pts;
        }

        return obj.ToJsonString();
    }

    private static string CompactHistoricalUserObservation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        int marksIdx = text.IndexOf("\nMarks:", StringComparison.Ordinal);
        if (marksIdx < 0)
        {
            marksIdx = text.IndexOf("\r\nMarks:", StringComparison.Ordinal);
        }

        return marksIdx > 0
            ? string.Concat(text.AsSpan(0, marksIdx), "\n[Old UI marks omitted]")
            : text;
    }

    private static int? ReadNumericElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out int v)) return v;
            if (el.TryGetDouble(out double d)) return (int)Math.Round(d);
        }

        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), out double parsed))
        {
            return (int)Math.Round(parsed);
        }

        return null;
    }

    /// <summary>
    /// Extracts ONLY user-visible spoken text from Mistral SSE content chunks, skipping internal "thinking" reasoning blocks.
    /// </summary>
    private static string? ExtractVisibleTextChunk(JsonElement contentEl)
    {
        if (contentEl.ValueKind == JsonValueKind.String)
        {
            return contentEl.GetString();
        }

        if (contentEl.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (JsonElement item in contentEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? partType = ReadString(item, "type");
                if (string.Equals(partType, "thinking", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((partType is null || string.Equals(partType, "text", StringComparison.OrdinalIgnoreCase)) &&
                    item.TryGetProperty("text", out JsonElement t) &&
                    t.ValueKind == JsonValueKind.String)
                {
                    sb.Append(t.GetString());
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        return null;
    }

    private static int? ReadInt(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out int i)) return i;
            if (el.TryGetDouble(out double d)) return (int)Math.Round(d);
        }

        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? ReadString(JsonElement root, string prop)
    {
        if (root.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        return null;
    }

    private static string TruncateError(string err) =>
        err.Length <= 400 ? err : string.Concat(err.AsSpan(0, 400), "…");

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = string.Empty;
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }
}
