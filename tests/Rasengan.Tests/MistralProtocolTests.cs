using System.Net;
using System.Text.Json.Nodes;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Mistral;
using Rasengan.Core.Models;
using Xunit;

namespace Rasengan.Tests;

public sealed class MistralProtocolTests
{
    [Fact]
    public async Task ParseSseStream_SkipsThinkingBlocks_StreamsVisibleText_ReassemblesTools_AndReadsUsage()
    {
        string sse = """
            data: {"choices":[{"delta":{"content":[{"type":"thinking","thinking":[{"type":"text","text":"Let me inspect this"}]}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"content":[{"type":"thinking","thinking":[{"type":"text","text":" done."}]},{"type":"text","text":"Opening "}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"content":"Settings now."},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"9Mq6PkcHd","type":"function","function":{"name":"cli","arguments":"{\"mark_"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ck","arguments":"id\":4,\"reason\":\"Open Settings\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":120,"completion_tokens":45,"total_tokens":165,"prompt_tokens_details":{"cached_tokens":20}}}

            data: [DONE]
            """;

        var streamedChunks = new List<string>();
        using var reader = new StringReader(sse);
        MistralTurnResult result = await MistralVisionAgentClient.ParseSseStreamAsync(
            reader,
            chunk => streamedChunks.Add(chunk),
            CancellationToken.None);

        Assert.Equal(["Opening ", "Settings now."], streamedChunks);
        Assert.Equal("Opening Settings now.", result.AssistantText);
        Assert.Equal("tool_calls", result.FinishReason);
        Assert.NotNull(result.Usage);
        Assert.Equal(165, result.Usage!.TotalTokens);
        Assert.Equal(20, result.Usage.CachedTokens);
        Assert.Single(result.ToolCalls);
        Assert.Equal(ActionKind.Click, result.ToolCalls[0].Kind);
        Assert.Equal("9Mq6PkcHd", result.ToolCalls[0].ToolCallId);
        Assert.Equal(4, result.ToolCalls[0].MarkId);
    }

    [Fact]
    public void BuildChatRequestPayload_SetsReasoningEffortLow_PrunesOldImages_AndFiltersGuideTools()
    {
        byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        var messages = new List<MistralMessage>
        {
            new("system", "System prompt"),
            new("user", "Frame 1", ImageJpeg: fakeJpeg, ImageCaption: "Frame 1"),
            new("assistant", "Seen 1"),
            new("user", "Frame 2", ImageJpeg: fakeJpeg, ImageCaption: "Frame 2"),
            new("assistant", "Seen 2"),
            new("user", "Frame 3", ImageJpeg: fakeJpeg, ImageCaption: "Frame 3")
        };

        JsonObject payload = MistralVisionAgentClient.BuildChatRequestPayload(
            "mistral-5-flash",
            AgentMode.Guide,
            messages,
            stream: true,
            reasoningEffort: "low");

        Assert.Equal("low", payload["reasoning_effort"]?.GetValue<string>());
        Assert.Null(payload["temperature"]);

        JsonObject nonReasoningPayload = MistralVisionAgentClient.BuildChatRequestPayload(
            "mistral-small-latest",
            AgentMode.Act,
            messages,
            stream: true);
        Assert.Null(nonReasoningPayload["reasoning_effort"]);
        Assert.NotNull(nonReasoningPayload["temperature"]);

        JsonArray msgArr = payload["messages"]!.AsArray();
        // Single-image rolling cap: Frames 1 & 2 (indices 1 & 3) have images pruned; only latest Frame 3 (index 5) retains image_url
        Assert.Equal(System.Text.Json.JsonValueKind.String, msgArr[1]!["content"]!.GetValueKind());
        Assert.Equal(System.Text.Json.JsonValueKind.String, msgArr[3]!["content"]!.GetValueKind());
        Assert.Equal(System.Text.Json.JsonValueKind.Array, msgArr[5]!["content"]!.GetValueKind());

        JsonArray tools = payload["tools"]!.AsArray();
        string[] toolNames = tools.Select(t => t!["function"]!["name"]!.GetValue<string>()).ToArray();
        Assert.DoesNotContain("click", toolNames);
        Assert.DoesNotContain("type_text", toolNames);
        Assert.Contains("annotate", toolNames);
        Assert.Contains("done", toolNames);
    }

    [Fact]
    public void VoxtralSttClient_NormalizesLegacyModelId_AndHandlesTurnStartEndEvents()
    {
        Assert.Equal("voxtral-mini-transcribe-realtime-3-1", VoxtralRealtimeSttClient.NormalizeSttModelId("voxtral-mini-transcribe-realtime-3.1"));

        string updateJson = VoxtralRealtimeSttClient.BuildSessionUpdatePayload(280);
        Assert.Contains("\"pcm_s16le\"", updateJson);
        Assert.Contains("16000", updateJson);
        Assert.Contains("\"language\":\"en\"", updateJson);
        Assert.Contains("\"turn_detection\"", updateJson);
        Assert.Contains("\"min_silence_ms\":260", updateJson);

        // Enforce Voxtral Realtime invariant: start_threshold >= eager_end_threshold > end_threshold
        JsonObject parsedUpdate = JsonNode.Parse(updateJson)!.AsObject();
        JsonObject td = parsedUpdate["session"]!["turn_detection"]!.AsObject();
        double startT = td["start_threshold"]!.GetValue<double>();
        double eagerT = td["eager_end_threshold"]!.GetValue<double>();
        double endT = td["end_threshold"]!.GetValue<double>();
        Assert.True(startT >= eagerT && eagerT > endT);

        var stt = new VoxtralRealtimeSttClient();
        bool started = false;
        bool stopped = false;
        var deltas = new List<string>();
        string? completed = null;

        stt.SpeechStarted += () => started = true;
        stt.SpeechStopped += () => stopped = true;
        stt.TranscriptDelta += text => deltas.Add(text);
        stt.TranscriptCompleted += text => completed = text;

        stt.ProcessServerEventJson("""{"type":"turn.start"}""", turnEndDrainMs: 0);
        stt.ProcessServerEventJson("""{"type":"transcription.text.delta","text":"Open "}""", turnEndDrainMs: 0);
        stt.ProcessServerEventJson("""{"type":"transcription.text.delta","text":"Chrome"}""", turnEndDrainMs: 0);
        stt.ProcessServerEventJson("""{"type":"turn.end","end_reason":"threshold"}""", turnEndDrainMs: 0);

        Assert.True(started);
        Assert.True(stopped);
        Assert.Equal(["Open ", "Open Chrome"], deltas);
        Assert.Equal("Open Chrome", completed);
    }

    [Fact]
    public void VoxtralTtsClient_BuildsRealtimePayloads_DecodesDelta_AndStripsWavHeaderCleanly()
    {
        string sessionJson = VoxtralRealtimeTtsClient.BuildSessionUpdatePayload("voice_3150");
        Assert.Contains("\"voice\":\"voice_3150\"", sessionJson);
        Assert.Contains("\"response_format\":\"wav\"", sessionJson);

        byte[] samplePcm = [1, 2, 3, 4, 5, 6];
        string deltaJson = $"{{\"type\":\"speech.audio.delta\",\"audio_data\":\"{Convert.ToBase64String(samplePcm)}\"}}";

        bool ok = VoxtralRealtimeTtsClient.TryExtractAudioDeltaBytes(deltaJson, out byte[]? decoded);
        Assert.True(ok);
        Assert.Equal(samplePcm, decoded);

        // Verify 44-byte RIFF/WAVE header is stripped cleanly leaving exact PCM payload
        byte[] wavChunk = new byte[44 + samplePcm.Length];
        "RIFF"u8.CopyTo(wavChunk.AsSpan(0, 4));
        "WAVE"u8.CopyTo(wavChunk.AsSpan(8, 4));
        "data"u8.CopyTo(wavChunk.AsSpan(36, 4));
        samplePcm.CopyTo(wavChunk.AsSpan(44));

        ReadOnlyMemory<byte> stripped = VoxtralRealtimeTtsClient.StripWavHeaderIfPresent(wavChunk);
        Assert.Equal(samplePcm, stripped.ToArray());
    }

    [Fact]
    public void EnsureBalancedToolHistory_SynthesizesInterruptedToolResults_PreventingCode3230()
    {
        var messages = new List<MistralMessage>
        {
            new("system", "System"),
            new("user", "Click Show 26 posts"),
            new("assistant", "Clicking now", ToolCalls:
            [
                new AgentAction("HirUxWVKj", ActionKind.Click, X: 500, Y: 200, Reason: "Click"),
                new AgentAction("1io9txICJ", ActionKind.Done, Summary: "Done")
            ]),
            // User interrupts before tool results were appended!
            new("user", "How are you?")
        };

        List<MistralMessage> balanced = MistralVisionAgentClient.EnsureBalancedToolHistory(messages);

        Assert.Equal(6, balanced.Count);
        Assert.Equal("assistant", balanced[2].Role);
        Assert.Equal("tool", balanced[3].Role);
        Assert.Equal("HirUxWVKj", balanced[3].ToolCallId);
        Assert.Equal("tool", balanced[4].Role);
        Assert.Equal("1io9txICJ", balanced[4].ToolCallId);
        Assert.Equal("user", balanced[5].Role);
    }

    [Fact]
    public void EnsureBalancedToolHistory_CoalescesConsecutiveUsers_AndDropsOrphanLeadingMessages()
    {
        var messages = new List<MistralMessage>
        {
            new("system", "System"),
            new("tool", "{}", ToolCallId: "orphan1", ToolName: "click"),
            new("assistant", "Orphan before user"),
            new("user", "First attempt"),
            new("user", "Second attempt after drop")
        };

        List<MistralMessage> balanced = MistralVisionAgentClient.EnsureBalancedToolHistory(messages);

        Assert.Equal(2, balanced.Count);
        Assert.Equal("system", balanced[0].Role);
        Assert.Equal("user", balanced[1].Role);
        Assert.Contains("First attempt", balanced[1].Text);
        Assert.Contains("Second attempt after drop", balanced[1].Text);
    }

    [Fact]
    public void SystemPrompt_IdentifiesAssistantAsRasengan()
    {
        var mon = new MonitorBounds(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true);
        string prompt = MistralToolSchemas.BuildSystemPrompt(AgentMode.Act, mon);

        Assert.Contains("You are Rasengan", prompt);
        Assert.Contains("Naruto", prompt);
        Assert.Contains("English", prompt);
    }

    [Theory]
    [InlineData("2303", "subscription API allowance")]
    [InlineData("2314", "Free mode")]
    [InlineData("2300", "overage spending cap")]
    public void MistralBillingException_ParsesSubscription402CodesCleanly(string code, string expectedPhrase)
    {
        string body = $"{{\"object\":\"error\",\"code\":\"{code}\",\"message\":\"Budget limit\"}}";
        bool parsed = MistralBillingException.TryParse(HttpStatusCode.PaymentRequired, body, out MistralBillingException? ex);

        Assert.True(parsed);
        Assert.NotNull(ex);
        Assert.Equal(code, ex!.ErrorCode);
        Assert.Contains(expectedPhrase, ex.UserFriendlyMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MultiProviderSupport_DetectsEndpoints_OmitsReasoningEffortOffMistral_AndParsesLookTool()
    {
        Assert.True(MistralVisionAgentClient.IsLocalEndpoint("http://127.0.0.1:11434"));
        Assert.True(MistralVisionAgentClient.IsLocalEndpoint("http://localhost:1234/v1"));
        Assert.False(MistralVisionAgentClient.IsLocalEndpoint("https://openrouter.ai/api"));

        Assert.True(MistralVisionAgentClient.IsMistralEndpoint("https://api.mistral.ai"));
        Assert.False(MistralVisionAgentClient.IsMistralEndpoint("https://api.openai.com"));

        (string orUrl, string orModel) = RasenganSettings.GetProviderPresetDefaults("OpenRouter");
        Assert.Equal("https://openrouter.ai/api", orUrl);
        Assert.False(string.IsNullOrWhiteSpace(orModel));

        (string ollamaUrl, _) = RasenganSettings.GetProviderPresetDefaults("Ollama");
        Assert.Contains("11434", ollamaUrl);

        JsonObject offMistralPayload = MistralVisionAgentClient.BuildChatRequestPayload(
            "mistral-5-flash",
            AgentMode.Act,
            [new MistralMessage("user", "Hello")],
            stream: true,
            reasoningEffort: "low",
            out _,
            allowReasoningEffort: false);
        Assert.Null(offMistralPayload["reasoning_effort"]);
        Assert.NotNull(offMistralPayload["temperature"]);

        AgentAction? lookAction = MistralVisionAgentClient.ParseToolCall("lk1", "look", """{"reason":"Check button color"}""");
        Assert.NotNull(lookAction);
        Assert.Equal(ActionKind.Look, lookAction!.Kind);
        Assert.Equal("look", MistralVisionAgentClient.ToolNameForKind(ActionKind.Look));
    }
}
