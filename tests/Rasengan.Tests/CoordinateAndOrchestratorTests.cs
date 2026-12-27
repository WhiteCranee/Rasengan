using Rasengan.Core.Abstractions;
using Rasengan.Core.Mistral;
using Rasengan.Core.Models;
using Rasengan.Core.Orchestration;
using Xunit;

namespace Rasengan.Tests;

public sealed class CoordinateAndOrchestratorTests
{
    [Fact]
    public void CoordinateMapper_HandlesMultiMonitorNegativeOffsetsAndMarkIds()
    {
        // Secondary monitor positioned to the left of primary
        var leftMonitor = new MonitorBounds(1, @"\\.\DISPLAY2", -1920, 0, 1920, 1080, 1.25, false);
        (int px, int py) = CoordinateMapper.NormalizedToPhysical(leftMonitor, 500, 500);
        Assert.InRange(px, -962, -959);
        Assert.InRange(py, 538, 541);

        var el = new UiElementNode(7, "Search", "Edit", "searchBox", true, false, -1700, 100, 200, 40, 166, 111);
        var snap = new UiSnapshot("Browser", "chrome", [el]);

        (int rx, int ry, UiElementNode? matched) = CoordinateMapper.ResolveTarget(leftMonitor, snap, markId: 7, normX: 0, normY: 0);
        Assert.NotNull(matched);
        Assert.Equal(-1600, rx);
        Assert.Equal(120, ry);
    }

    [Fact]
    public async Task Orchestrator_ActMode_ExecutesMarkedClickAndCompletes()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicking Search now.",
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Open search")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Search is open.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Search opened.")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Open search");
        await WaitUntilAsync(() => fx.Input.Clicks.Count == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.Clicks);
        Assert.Equal((200, 120), (fx.Input.Clicks[0].X, fx.Input.Clicks[0].Y));
        Assert.Single(fx.Overlay.Ripples);
    }

    [Fact]
    public async Task Orchestrator_GuideMode_NeverClicksAndDrawsFallbackOverlayInstead()
    {
        var fx = new OrchestratorFixture(AgentMode.Guide);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Click the Search bar highlighted on your screen.",
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Click Search")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Highlighted it for you.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Highlighted Search")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Show me where Search is");
        await WaitUntilAsync(() => fx.Orchestrator.CurrentPhase == AgentPhase.Idle && fx.Overlay.Annotations.Count > 0);

        Assert.Empty(fx.Input.Clicks);
        Assert.NotEmpty(fx.Overlay.Annotations);
    }

    [Fact]
    public async Task Orchestrator_RiskyAction_PausesForApprovalAndRunsAfterVoiceYes()
    {
        var fx = new OrchestratorFixture(AgentMode.Act, requireApprovalForRiskyActions: true);
        fx.Uia.Snapshot = new UiSnapshot(
            "Files",
            "explorer",
            [new UiElementNode(1, "Delete permanently", "Button", "btnDel", true, false, 150, 100, 100, 40, 104, 111)]);

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Ready to delete.",
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Delete item")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Deleted.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Deleted")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Delete that file");
        await WaitUntilAsync(() => fx.Orchestrator.CurrentPhase == AgentPhase.AwaitingApproval);

        Assert.Empty(fx.Input.Clicks);
        Assert.NotNull(fx.Orchestrator.PendingApproval);

        // Simulate user saying "I approve."
        await fx.Orchestrator.SubmitUserPromptAsync("I approve.");
        await WaitUntilAsync(() => fx.Input.Clicks.Count == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.Clicks);
    }

    [Fact]
    public async Task Orchestrator_SpeechStartedBargeIn_FlushesAudioImmediately()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Stt.SimulateSpeechStarted();
        Assert.True(fx.Audio.FlushCount >= 1);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SubscriptionOnlyCap_BlocksRequestsBeforeCallingApi()
    {
        var fx = new OrchestratorFixture(AgentMode.Act, localMonthlyTokenCap: 1000, initialMonthlyTokens: 1200);
        AgentStatusUpdate? lastStatus = null;
        fx.Orchestrator.StatusChanged += s => lastStatus = s;

        await fx.Orchestrator.SubmitUserPromptAsync("Click Chrome");

        Assert.Equal(0, fx.Vision.CallCount);
        Assert.NotNull(lastStatus);
        Assert.Equal(AgentPhase.Error, lastStatus!.Phase);
        Assert.True(lastStatus.IsSubscriptionQuotaError);
    }

    [Fact]
    public async Task Orchestrator_Http402BillingError_HaltsAndSurfacesQuotaBanner()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.ThrowNext = new MistralBillingException(
            System.Net.HttpStatusCode.PaymentRequired,
            "2303",
            "API budget exhausted",
            "Your included Mistral subscription API allowance is 100% used (code 2303).");

        AgentStatusUpdate? quotaStatus = null;
        fx.Orchestrator.StatusChanged += s =>
        {
            if (s.IsSubscriptionQuotaError) quotaStatus = s;
        };

        await fx.Orchestrator.SubmitUserPromptAsync("Open Notepad");
        await WaitUntilAsync(() => quotaStatus is not null);

        Assert.Equal(AgentPhase.Error, quotaStatus!.Phase);
        Assert.True(quotaStatus.IsSubscriptionQuotaError);
        Assert.Contains("2303", quotaStatus.ErrorBanner);
    }

    [Fact]
    public async Task Orchestrator_LocalFastPathVoiceCommand_ExecutesWithZeroApiCalls()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Stt.SimulateTranscriptCompleted("new tab");
        await WaitUntilAsync(() => fx.Input.Hotkeys.Count == 1);

        Assert.Equal(0, fx.Vision.CallCount);
        Assert.Equal(["Ctrl", "T"], fx.Input.Hotkeys[0]);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_HonorsCleanBatchedDoneInOneTurn_AndDefersOnlyOnFailure()
    {
        // Clean batch: click + done executes in ONE single LLM round trip (zero extra round trip!)
        var fxClean = new OrchestratorFixture(AgentMode.Act);
        fxClean.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicking Search.",
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Click Search"),
                new AgentAction("d1", ActionKind.Done, Summary: "Clicked Search")
            ],
            "tool_calls"));

        await fxClean.Orchestrator.SubmitUserPromptAsync("Click search");
        await WaitUntilAsync(() => fxClean.Input.Clicks.Count == 1 && fxClean.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fxClean.Input.Clicks);
        Assert.Equal(1, fxClean.Vision.CallCount);
        await fxClean.Orchestrator.DisposeAsync();

        // Failed/blocked batch in Guide mode: done is deferred so Rasengan inspects updated state cleanly
        var fxBlocked = new OrchestratorFixture(AgentMode.Guide);
        fxBlocked.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicking.",
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Blocked click"),
                new AgentAction("d1", ActionKind.Done, Summary: "Premature")
            ],
            "tool_calls"));
        fxBlocked.Vision.EnqueueTurn(new MistralTurnResult(
            "Highlighted instead.",
            [new AgentAction("d2", ActionKind.Done, Summary: "Done")],
            "tool_calls"));

        await fxBlocked.Orchestrator.SubmitUserPromptAsync("Click search");
        await WaitUntilAsync(() => fxBlocked.Vision.CallCount == 2 && fxBlocked.Orchestrator.CurrentPhase == AgentPhase.Idle);
        Assert.Equal(2, fxBlocked.Vision.CallCount);
        await fxBlocked.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SkipsDuplicateImageAndUiListWhenScreenUnchanged()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult("Hi!", [new AgentAction("d1", ActionKind.Done, Summary: "Hi")], "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult("Still here!", [new AgentAction("d2", ActionKind.Done, Summary: "Still here")], "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("First check");
        await WaitUntilAsync(() => fx.Vision.CallCount == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        await fx.Orchestrator.SubmitUserPromptAsync("Second check");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        // Turn 2's latest user message should omit duplicate JPEG bytes and mark UI unchanged!
        MistralMessage secondUser = fx.Vision.LastMessages!.Last(static m => m.Role == "user");
        Assert.Null(secondUser.ImageJpeg);
        Assert.Contains("UI unchanged", secondUser.Text);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_ZoomRegion_CaptionIncludesGlobalCoordinateBounds()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Zooming in.",
            [new AgentAction("z1", ActionKind.ZoomRegion, X: 540, Y: 140, Width: 120, Height: 120, Reason: "Inspect dots")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicked it.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Done")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click the tiny menu dots");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        MistralMessage zoomMsg = fx.Vision.LastMessages!.Last(static m => m.Role == "user");
        Assert.NotNull(zoomMsg.ImageJpeg);
        Assert.Contains("X=540..660", zoomMsg.Text);
        Assert.Contains("Y=140..260", zoomMsg.Text);
        Assert.Contains("cyan ruler", zoomMsg.Text);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_AfterClickAction_BypassesStaleUiCacheForFreshPopupScan()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicking button.",
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Open dropdown")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Menu opened.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Opened")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Open the menu");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.True(fx.Uia.BypassCacheCallCount >= 1);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_ClickWithTargetText_SnapsToExactLiveElementAndReturnsNormalizedCoords()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Uia.TextMatchResult = new UiElementNode(
            MarkId: 0,
            Name: "Post",
            ControlType: "Button",
            AutomationId: "tweetButton",
            IsEnabled: true,
            IsPassword: false,
            Left: 400,
            Top: 810,
            Width: 96,
            Height: 50,
            NormalizedX: 233,
            NormalizedY: 774);

        // Even if Mistral's approximate (x,y) is 80+ pixels away from Post, target_text snaps dead-center to (448, 835)!
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Posting now.",
            [new AgentAction("c1", ActionKind.Click, X: 260, Y: 740, Reason: "Click Post", TargetText: "Post")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Posted!",
            [new AgentAction("d1", ActionKind.Done, Summary: "Posted")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click Post");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.Clicks);
        Assert.Equal((448, 835), (fx.Input.Clicks[0].X, fx.Input.Clicks[0].Y));

        // Verify tool result returns NORMALIZED 0..1000 coords (233, 774), NEVER raw physical pixels (448, 835)!
        MistralMessage toolMsg = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "c1");
        Assert.Contains("\"x\":233", toolMsg.Text);
        Assert.Contains("\"y\":774", toolMsg.Text);
        Assert.Contains("\"clicked_element\":\"Post\"", toolMsg.Text);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_ClickNearTinyIcon_MagneticallySnapsToExactIconCenter()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Uia.SmallSnapResult = new UiElementNode(
            MarkId: 0,
            Name: "More",
            ControlType: "Button",
            AutomationId: "caret",
            IsEnabled: true,
            IsPassword: false,
            Left: 1126,
            Top: 170,
            Width: 28,
            Height: 28,
            NormalizedX: 594,
            NormalizedY: 170);

        // Mistral clicks 14px off-center; magnetic snap locks onto exact More button center (1140, 184)
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Opening post menu.",
            [new AgentAction("c1", ActionKind.Click, X: 587, Y: 170, Reason: "More options")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Opened.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Opened")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Open post options");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.Clicks);
        Assert.Equal((1140, 184), (fx.Input.Clicks[0].X, fx.Input.Clicks[0].Y));
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public void MistralClient_EnsureBalancedToolHistory_DropsEmptyAssistantMessagePreventing3240()
    {
        var raw = new List<MistralMessage>
        {
            new("system", "sys"),
            new("user", "Paint a sun"),
            new("assistant", "   ", ToolCalls: null),
            new("user", "Keep painting")
        };

        List<MistralMessage> balanced = MistralVisionAgentClient.EnsureBalancedToolHistory(raw);
        Assert.DoesNotContain(balanced, static m => m.Role == "assistant");
        Assert.Equal(2, balanced.Count);
        Assert.Contains("Keep painting", balanced[1].Text);
    }

    [Fact]
    public void MistralClient_BuildPayload_KeepsFullScreenAlongsideZoomCropAndCompactsOldMarks()
    {
        byte[] fakeFull = [0xFF, 0xD8, 0x01, 0xFF, 0xD9];
        byte[] fakeZoom = [0xFF, 0xD8, 0x02, 0xFF, 0xD9];

        var msgs = new List<MistralMessage>
        {
            new("system", "sys"),
            new("user", "User: Start\nWin: \"Paint\"\nMarks:\n#1 Button \"Pencil\" 100,100\n#2 Button \"Fill\" 150,100", fakeFull, "Screen (Paint)"),
            new("assistant", "Checking", ToolCalls: [new AgentAction("z1", ActionKind.ZoomRegion, X: 200, Y: 200, Width: 200, Height: 200, Reason: "Inspect")]),
            new("tool", "{\"ok\":true}", ToolCallId: "z1", ToolName: "zoom_region"),
            new("user", "Zoomed crop", fakeZoom, "Zoom crop"),
            new("assistant", "Got it"),
            new("user", "Next step", fakeFull, "Step 2 (Paint)"),
            new("assistant", "Zooming again", ToolCalls: [new AgentAction("z2", ActionKind.ZoomRegion, X: 300, Y: 300, Width: 150, Height: 150, Reason: "Inspect 2")]),
            new("tool", "{\"ok\":true}", ToolCallId: "z2", ToolName: "zoom_region"),
            new("user", "Zoomed crop 2", fakeZoom, "Zoom crop")
        };

        var payload = MistralVisionAgentClient.BuildChatRequestPayload("mistral-5-flash", AgentMode.Act, msgs, stream: true, "low", out int imgBytes);
        string json = payload.ToJsonString();

        // Both the latest full-screen image AND the latest zoom crop stay attached!
        Assert.Equal(fakeFull.Length + fakeZoom.Length, imgBytes);
        Assert.Equal(4096, payload["max_tokens"]!.GetValue<int>());
        // Stale historical UIA marks on the oldest turn are compacted out!
        Assert.Contains("[Old UI marks omitted]", json);
        Assert.DoesNotContain("#1 Button \\\"Pencil\\\"", json);
    }

    [Fact]
    public async Task Orchestrator_SilentByDefault_NeverCallsTtsAndEmitsShortChatMessages()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        var chatLog = new List<ChatMessageItem>();
        fx.Orchestrator.ChatMessagePosted += m => chatLog.Add(m);

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicked Search.",
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Click Search"),
                new AgentAction("d1", ActionKind.Done, Summary: "Search opened.")
            ],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Open search");
        await WaitUntilAsync(() => fx.Orchestrator.CurrentPhase == AgentPhase.Idle && chatLog.Count >= 2);

        Assert.Equal(0, fx.Tts.TotalCalls);
        Assert.Contains(chatLog, static c => c.Role == "user" && c.Text == "Open search");
        Assert.Contains(chatLog, static c => c.Role == "assistant" && c.Text == "Search opened.");
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_DragPath_ExecutesMultiPointFreehandStroke()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [
                new AgentAction("p1", ActionKind.DragPath, Reason: "Draw curve", PathPoints: [(200, 300), (300, 250), (400, 300)]),
                new AgentAction("d1", ActionKind.Done, Summary: "Drew curve.")
            ],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Draw a curved arc");
        await WaitUntilAsync(() => fx.Input.DragPaths.Count == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.DragPaths);
        Assert.Equal(3, fx.Input.DragPaths[0].Count);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SpeculativeMidSpeech_PreAimsCursor_LaunchesEarly_AndDedupesFinalTranscript()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Click Search"),
                new AgentAction("d1", ActionKind.Done, Summary: "I did it.")
            ],
            "tool_calls"));

        // Activate voice session (just like wake-word / continuous listening) then emit crystal-clear mid-speech delta naming "Search"
        await fx.Orchestrator.TriggerManualListenOnceAsync();
        fx.Stt.SimulateSpeechStarted();
        await WaitUntilAsync(() => fx.Screen.CaptureCount >= 1);
        fx.Stt.SimulateTranscriptDelta("Click Search");

        // Speculative early engine should pre-aim AND launch Mistral BEFORE TranscriptCompleted even arrives!
        await WaitUntilAsync(() => fx.Vision.CallCount == 1 && fx.Input.Clicks.Count == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        // When final transcript arrives with trivial punctuation/filler ("Click Search please."), it MUST NOT double-fire!
        fx.Stt.SimulateTranscriptCompleted("Click Search please.");
        await Task.Delay(80);

        Assert.Equal(1, fx.Vision.CallCount);
        Assert.Single(fx.Input.Clicks);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SpeculativeMidSpeech_ReactsToExtendedSentenceWhenUserAddsMoreInstructions()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d1", ActionKind.Done, Summary: "Focused.")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d2", ActionKind.Done, Summary: "Searched cats.")],
            "tool_calls"));

        await fx.Orchestrator.TriggerManualListenOnceAsync();
        fx.Stt.SimulateSpeechStarted();
        await WaitUntilAsync(() => fx.Screen.CaptureCount >= 1);
        fx.Stt.SimulateTranscriptDelta("Click Search");
        await WaitUntilAsync(() => fx.Vision.CallCount == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        // User kept talking and added a genuinely new instruction — must NOT be deduped!
        fx.Stt.SimulateTranscriptCompleted("Click Search and type cute cats");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Equal(2, fx.Vision.CallCount);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public void SpeculativeIntentClassifier_RejectsDanglingFragmentsAndAcceptsClearCommands()
    {
        var snap = new UiSnapshot("X", "firefox", [new UiElementNode(1, "Post", "Button", "btnPost", true, false, 400, 800, 96, 48, 233, 765)]);

        Assert.False(RasenganOrchestrator.IsCrystalClearActionableIntent("Click the", snap, out _));
        Assert.False(RasenganOrchestrator.IsCrystalClearActionableIntent("Open Paint and", snap, out _));
        Assert.False(RasenganOrchestrator.IsCrystalClearActionableIntent("hello", snap, out _));

        Assert.True(RasenganOrchestrator.IsCrystalClearActionableIntent("Click Post", snap, out bool immediate));
        Assert.True(immediate);

        Assert.True(RasenganOrchestrator.IsCrystalClearActionableIntent("Open Firefox on my screen.", null, out bool punctImmediate));
        Assert.True(punctImmediate);

        Assert.True(RasenganOrchestrator.IsSpeculativeCoveredByFinal("Click Post", "Click Post please."));
        Assert.False(RasenganOrchestrator.IsSpeculativeCoveredByFinal("Click Post", "Click Post and then close tab"));
    }

    [Fact]
    public async Task Orchestrator_AnyUserSpeechStartedDuringActiveAction_ImmediatelyCancelsAction()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        var startedGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Vision.DelayNextTurnMs = 5000;
        fx.Vision.OnTurnStarted = () => startedGate.TrySetResult(true);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Should never run after user speaks")],
            "tool_calls"));

        _ = fx.Orchestrator.SubmitUserPromptAsync("Click Search");
        await startedGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(AgentPhase.Thinking, fx.Orchestrator.CurrentPhase);

        // User starts speaking ANYTHING — active turn must cancel immediately and NEVER execute the click!
        fx.Stt.SimulateSpeechStarted();
        await WaitUntilAsync(() => fx.Vision.WasCancelled && fx.Orchestrator.CurrentPhase != AgentPhase.Thinking);

        Assert.True(fx.Vision.WasCancelled);
        Assert.Empty(fx.Input.Clicks);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_AnySpokenWordsDuringActiveAction_ImmediatelyCancelsAction()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        var startedGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Vision.DelayNextTurnMs = 5000;
        fx.Vision.OnTurnStarted = () => startedGate.TrySetResult(true);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Should never run")],
            "tool_calls"));

        _ = fx.Orchestrator.SubmitUserPromptAsync("Click Search");
        await startedGate.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // User speaks arbitrary words (not even "stop") — must immediately cancel active action!
        fx.Stt.SimulateTranscriptDelta("Hey wait actually");
        await WaitUntilAsync(() => fx.Vision.WasCancelled && fx.Orchestrator.CurrentPhase != AgentPhase.Thinking);

        Assert.True(fx.Vision.WasCancelled);
        Assert.Empty(fx.Input.Clicks);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_AutoHealsOnMistral3230HistoryError_WithoutSurfacingFailure()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.ThrowNext = MistralApiException.FromResponse(
            System.Net.HttpStatusCode.BadRequest,
            "Bad Request",
            """{"object":"error","message":"Not the same number of function calls and responses","type":"invalid_request_message_order","code":"3230"}""");
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "All good!",
            [new AgentAction("d1", ActionKind.Done, Summary: "Recovered cleanly")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("How are you?");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Equal(2, fx.Vision.CallCount);
        Assert.Equal(AgentPhase.Idle, fx.Orchestrator.CurrentPhase);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public void Settings_DefaultsToWakeWordActivateAndNoProceedPrompts()
    {
        var defaults = new RasenganSettings();
        Assert.Equal(VoiceActivationMode.WakeWordOnly, defaults.ActivationMode);
        Assert.Equal("activate", defaults.WakePhrase);
        Assert.False(defaults.HandsFreeVoiceEnabled);
        Assert.False(defaults.RequireApprovalForRiskyActions);
        Assert.True(defaults.ShowAgentCursor);
        Assert.False(defaults.AnimateCursorGlide);
        Assert.Equal(12, defaults.IdleMicDisconnectSeconds);
    }

    [Fact]
    public async Task Orchestrator_DefaultSettings_ExecutesWithoutProceedPrompt()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Uia.Snapshot = new UiSnapshot(
            "Files",
            "explorer",
            [new UiElementNode(1, "Delete permanently", "Button", "btnDel", true, false, 150, 100, 100, 40, 104, 111)]);

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Deleting now.",
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Delete item"),
                new AgentAction("d1", ActionKind.Done, Summary: "Deleted")
            ],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Delete that file");
        await WaitUntilAsync(() => fx.Input.Clicks.Count == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.Clicks);
        Assert.Null(fx.Orchestrator.PendingApproval);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_RejectsClickWithoutCoordinatesOrMarkId_InsteadOfClickingScreenCenter()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicking.",
            [new AgentAction("c1", ActionKind.Click, Reason: "Missing coords")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Found the right button.",
            [
                new AgentAction("c2", ActionKind.Click, MarkId: 1, Reason: "Search"),
                new AgentAction("d1", ActionKind.Done, Summary: "Clicked Search")
            ],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click search");
        await WaitUntilAsync(() => fx.Input.Clicks.Count == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Single(fx.Input.Clicks);
        Assert.Equal((200, 120), (fx.Input.Clicks[0].X, fx.Input.Clicks[0].Y));
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_IgnoresPunctuationOnlyTranscriptNoise()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        await fx.Orchestrator.InitializeVoiceModeAsync();

        fx.Stt.SimulateTranscriptCompleted("...");
        await Task.Delay(80);

        Assert.Equal(0, fx.Vision.CallCount);
        Assert.True(fx.Orchestrator.IsWakeWordArmed);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SendsDistinctMistralAndUserCursorPositionsToVisionAndPrompt()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Input.UserCursorPos = (1440, 810); // (750, 750) in 0..1000 normalized on 1920x1080
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "I see both cursors.",
            [new AgentAction("d1", ActionKind.Done, Summary: "Done")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("What am I pointing at?");
        await WaitUntilAsync(() => fx.Vision.CallCount == 1 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.NotNull(fx.Screen.LastCursorInfo);
        Assert.InRange(fx.Screen.LastCursorInfo!.MistralNormX!.Value, 498, 502);
        Assert.InRange(fx.Screen.LastCursorInfo.UserNormX!.Value, 748, 752);
        Assert.InRange(fx.Screen.LastCursorInfo.UserNormY!.Value, 748, 752);

        MistralMessage userMsg = fx.Vision.LastMessages!.Last(static m => m.Role == "user");
        Assert.Contains("Cursors (0..1000): MISTRAL=", userMsg.Text);
        Assert.Contains($"| USER=({fx.Screen.LastCursorInfo.UserNormX},{fx.Screen.LastCursorInfo.UserNormY})", userMsg.Text);

        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SwitchingBetweenWakeWordPushToTalkAndContinuous_TransitionsCleanly()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        await fx.Orchestrator.InitializeVoiceModeAsync();

        // 1. Starts in WakeWordOnly standby
        Assert.True(fx.WakeWord.IsListening);
        Assert.False(fx.Audio.IsCapturing);
        Assert.False(fx.Stt.IsConnected);

        // 2. Switch to PushToTalkOnly -> stops local wake-word detector cleanly
        RasenganSettings ptt = fx.Orchestrator.CurrentSettings;
        ptt.ActivationMode = VoiceActivationMode.PushToTalkOnly;
        fx.Orchestrator.UpdateSettings(ptt);
        await WaitUntilAsync(() => !fx.WakeWord.IsListening && !fx.Audio.IsCapturing && !fx.Stt.IsConnected);

        // 3. Switch to Continuous -> opens live STT & mic hands-free without wake word
        RasenganSettings cont = fx.Orchestrator.CurrentSettings;
        cont.ActivationMode = VoiceActivationMode.Continuous;
        fx.Orchestrator.UpdateSettings(cont);
        await WaitUntilAsync(() => fx.Orchestrator.IsVoiceListening && fx.Audio.IsCapturing && fx.Stt.IsConnected && !fx.WakeWord.IsListening);

        // 4. Switch back to WakeWordOnly -> closes mic/STT and re-arms local offline wake word
        RasenganSettings wake = fx.Orchestrator.CurrentSettings;
        wake.ActivationMode = VoiceActivationMode.WakeWordOnly;
        fx.Orchestrator.UpdateSettings(wake);
        await WaitUntilAsync(() => fx.WakeWord.IsListening && !fx.Audio.IsCapturing && !fx.Stt.IsConnected);

        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_WakeWordOnlyStandby_BlocksAllAudioAndScreenCaptureBeforeTrigger()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);

        await fx.Orchestrator.InitializeVoiceModeAsync();

        Assert.True(fx.WakeWord.IsListening);
        Assert.Equal("activate", fx.WakeWord.LastStartedPhrase);
        Assert.True(fx.Orchestrator.IsWakeWordArmed);
        Assert.False(fx.Orchestrator.IsVoiceListening);
        Assert.False(fx.Orchestrator.IsActivatedSession);
        Assert.False(fx.Audio.IsCapturing);
        Assert.False(fx.Stt.IsConnected);
        Assert.Equal(0, fx.Screen.CaptureCount);

        // Even if spurious mic frames or STT speech events fire pre-trigger, zero audio/screenshots are transmitted or captured
        fx.Audio.SimulateMicrophoneChunk(new byte[1280], 0.35f);
        fx.Stt.SimulateSpeechStarted();
        await Task.Delay(80);

        Assert.Equal(0, fx.Stt.SentAudioChunkCount);
        Assert.Equal(0, fx.Screen.CaptureCount);
        Assert.Equal(0, fx.Vision.CallCount);

        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_LocalWakeWord_ActivatesListeningExecutesAndReturnsToStandby()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        var statuses = new List<AgentStatusUpdate>();
        fx.Orchestrator.StatusChanged += s =>
        {
            lock (statuses) statuses.Add(s);
        };

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            "Clicking Search.",
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Open search"),
                new AgentAction("d1", ActionKind.Done, Summary: "Search opened")
            ],
            "tool_calls"));

        await fx.Orchestrator.InitializeVoiceModeAsync();
        Assert.Equal(0, fx.Screen.CaptureCount);

        // Trigger local offline wake phrase
        fx.WakeWord.SimulateWakeWord("activate", 0.85f);
        await WaitUntilAsync(() => fx.Orchestrator.IsVoiceListening && fx.Stt.IsConnected && fx.Audio.IsCapturing);

        // Local detector stopped while live STT is active, and clear LISTENING status was emitted
        Assert.False(fx.WakeWord.IsListening);
        lock (statuses)
        {
            Assert.Contains(statuses, s => s.Phase == AgentPhase.Listening && s.IsVoiceListening && !s.IsPushToTalkActive);
        }

        // User speaks command after wake word
        fx.Stt.SimulateTranscriptCompleted("Click search");
        await WaitUntilAsync(() =>
            fx.Input.Clicks.Count == 1 &&
            fx.Orchestrator.CurrentPhase == AgentPhase.Idle &&
            fx.Orchestrator.IsWakeWordArmed &&
            !fx.Orchestrator.IsVoiceListening &&
            !fx.Stt.IsConnected);

        // Screen was captured only AFTER activation, and system cleanly returned to private local standby
        Assert.True(fx.Screen.CaptureCount >= 1);
        Assert.True(fx.WakeWord.IsListening);
        Assert.False(fx.Audio.IsCapturing);
        Assert.False(fx.Stt.IsConnected);

        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_ManualPushToTalkHoldAndListenOnce_WorksAsFallbackAndReturnsToStandby()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        var statuses = new List<AgentStatusUpdate>();
        fx.Orchestrator.StatusChanged += s =>
        {
            lock (statuses) statuses.Add(s);
        };

        await fx.Orchestrator.InitializeVoiceModeAsync();
        Assert.True(fx.WakeWord.IsListening);

        // 1. Hold-to-talk (Ctrl+Alt+Space)
        await fx.Orchestrator.BeginPushToTalkAsync();
        Assert.True(fx.Orchestrator.IsPushToTalkActive);
        Assert.True(fx.Orchestrator.IsVoiceListening);
        Assert.True(fx.Audio.IsCapturing);
        Assert.True(fx.Stt.IsConnected);
        Assert.False(fx.WakeWord.IsListening);

        lock (statuses)
        {
            Assert.Contains(statuses, s => s.Phase == AgentPhase.Listening && s.IsVoiceListening && s.IsPushToTalkActive);
        }

        // Send a voice chunk while holding PTT -> transmitted to STT
        fx.Audio.SimulateMicrophoneChunk(new byte[1280], 0.25f);
        Assert.Equal(1, fx.Stt.SentAudioChunkCount);

        // Release PTT and deliver local fast-path command "new tab"
        Task endTask = fx.Orchestrator.EndPushToTalkAsync();
        await WaitUntilAsync(() => fx.Stt.CommitCount == 1 && !fx.Audio.IsCapturing);
        fx.Stt.SimulateTranscriptCompleted("new tab");
        await endTask;

        await WaitUntilAsync(() => fx.Input.Hotkeys.Count == 1 && fx.Orchestrator.IsWakeWordArmed && !fx.Stt.IsConnected);
        Assert.Equal(["Ctrl", "T"], fx.Input.Hotkeys[0]);
        Assert.True(fx.WakeWord.IsListening);
        Assert.False(fx.Audio.IsCapturing);

        // 2. Manual "Listen Once" fallback button (tray / Settings)
        await fx.Orchestrator.TriggerManualListenOnceAsync();
        Assert.True(fx.Orchestrator.IsVoiceListening);
        Assert.False(fx.Orchestrator.IsPushToTalkActive);
        Assert.True(fx.Stt.IsConnected);
        Assert.False(fx.WakeWord.IsListening);

        await fx.Orchestrator.ArmStandbyAsync();
        Assert.True(fx.WakeWord.IsListening);
        Assert.False(fx.Audio.IsCapturing);
        Assert.False(fx.Stt.IsConnected);

        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_DeadClickWithBatchedDone_DefersDoneAndForcesFreshScreenshot()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        // Simulate a missed/dead click where neither screen pixels nor UI controls change!
        fx.Screen.FreezeHash = true;

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Click Search"),
                new AgentAction("d1", ActionKind.Done, Summary: "Premature done")
            ],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d2", ActionKind.Done, Summary: "Fixed after check.")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click search");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        // Turn 1's batched done MUST have been deferred with verified_change:false, forcing Turn 2 with a fresh screenshot!
        MistralMessage clickRes = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "c1");
        MistralMessage doneRes = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "d1");
        MistralMessage turn2Obs = fx.Vision.LastMessages!.Last(static m => m.Role == "user");

        Assert.Contains("\"verified_change\":false", clickRes.Text);
        Assert.Contains("\"deferred\":true", doneRes.Text);
        Assert.NotNull(turn2Obs.ImageJpeg);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_DeadClickWithCursorMoveChangingCompositeHash_StillUsesRawPixelHashToCatchDeadClick()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        // Simulate real desktop behavior: cursor overlay moves so composite ContentHash changes,
        // while actual desktop pixels (RawPixelHash) stay identical (dead click on whitespace)!
        fx.Screen.UseSeparateRawPixelHash = true;
        fx.Screen.FreezeRawPixelHash = true;

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [
                new AgentAction("c1", ActionKind.Click, X: 700, Y: 700, Reason: "Click empty spot"),
                new AgentAction("d1", ActionKind.Done, Summary: "Premature")
            ],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d2", ActionKind.Done, Summary: "Retried cleanly.")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click the option");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        MistralMessage clickRes = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "c1");
        MistralMessage doneRes = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "d1");
        Assert.Contains("\"verified_change\":false", clickRes.Text);
        Assert.Contains("\"deferred\":true", doneRes.Text);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_UnexpectedPopupMidBatch_HaltsRemainingActionsAndAlertsModel()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Uia.Snapshot = new UiSnapshot(
            "Document.txt - Notepad",
            "notepad",
            [new UiElementNode(1, "Save", "Button", "btnSave", true, false, 100, 100, 80, 32, 80, 100)],
            WindowHandle: new nint(1001));

        // When Save is clicked, simulate a surprise modal popup dialog appearing!
        fx.Input.OnMutate = () =>
        {
            fx.Screen.BumpHash();
            fx.Uia.Snapshot = new UiSnapshot(
                "Confirm Save As",
                "notepad",
                [
                    new UiElementNode(1, "Yes", "Button", "btnYes", true, false, 400, 400, 80, 32, 230, 380),
                    new UiElementNode(2, "No", "Button", "btnNo", true, false, 500, 400, 80, 32, 280, 380)
                ],
                WindowHandle: new nint(2002),
                VisibleAlerts: ["Document.txt already exists. Are you sure you want to replace it?"]);
        };

        // Model batched Click Save + TypeText + Done
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [
                new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "Click Save"),
                new AgentAction("t1", ActionKind.TypeText, Text: "extra text", Reason: "Keep typing"),
                new AgentAction("d1", ActionKind.Done, Summary: "Saved")
            ],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d2", ActionKind.Done, Summary: "Handled popup.")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Save document and type extra text");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        // Watcher MUST have halted TypeText and Done so text never typed blindly into the dialog!
        Assert.Single(fx.Input.Clicks);
        Assert.Empty(fx.Input.TypedTexts);

        MistralMessage abortedType = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "t1");
        MistralMessage turn2Obs = fx.Vision.LastMessages!.Last(static m => m.Role == "user");
        Assert.Contains("\"aborted_by_watcher\":true", abortedType.Text);
        Assert.Contains("[WATCHER ALERT]", turn2Obs.Text);
        Assert.NotNull(turn2Obs.ImageJpeg);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_ElevatedAdminWindow_BlocksWin32InputAndReportsUipiError()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        fx.Uia.Snapshot = new UiSnapshot(
            "Administrator: Task Manager",
            "Taskmgr",
            [new UiElementNode(1, "End task", "Button", "btnEnd", true, false, 800, 900, 100, 36, 440, 850)],
            WindowHandle: new nint(5555),
            IsForegroundElevated: true);

        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("c1", ActionKind.Click, MarkId: 1, Reason: "End task")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d1", ActionKind.Done, Summary: "Needs Admin.")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click End task");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        Assert.Empty(fx.Input.Clicks);
        MistralMessage clickRes = fx.Vision.LastMessages!.First(static m => m.Role == "tool" && m.ToolCallId == "c1");
        Assert.Contains("\"elevated_window\":true", clickRes.Text);
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_SmartTextFirstVision_SkipsScreenshotOnRichUiAndAttachesOnLookOrVisualPrompt()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);
        var richElements = Enumerable.Range(1, 10)
            .Select(i => new UiElementNode(i, $"Item {i}", "Button", $"btn{i}", true, false, 100, i * 40, 120, 30, 80, i * 35))
            .ToList();
        fx.Uia.Snapshot = new UiSnapshot("Account Settings", "chrome", richElements);

        // Turn 1: non-visual command on rich 10-control UI -> screenshot omitted! Model calls look() -> Turn 2 attaches screenshot!
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("l1", ActionKind.Look, Reason: "Inspect layout")],
            "tool_calls"));
        fx.Vision.EnqueueTurn(new MistralTurnResult(
            string.Empty,
            [new AgentAction("d1", ActionKind.Done, Summary: "Checked.")],
            "tool_calls"));

        await fx.Orchestrator.SubmitUserPromptAsync("Click Item 3");
        await WaitUntilAsync(() => fx.Vision.CallCount == 2 && fx.Orchestrator.CurrentPhase == AgentPhase.Idle);

        List<MistralMessage> userMsgs = fx.Vision.LastMessages!.Where(static m => m.Role == "user").ToList();
        Assert.Equal(2, userMsgs.Count);
        Assert.Null(userMsgs[0].ImageJpeg);
        Assert.Contains("Text-first UIA mode", userMsgs[0].Text);
        Assert.NotNull(userMsgs[1].ImageJpeg);

        // Visual prompt on same rich UI MUST attach screenshot immediately!
        Assert.True(RasenganOrchestrator.ShouldAttachScreenshot(true, fx.Uia.Snapshot, "Draw a blue circle here", false));
        Assert.False(RasenganOrchestrator.ShouldAttachScreenshot(true, fx.Uia.Snapshot, "Click Item 3", false));
        await fx.Orchestrator.DisposeAsync();
    }

    [Fact]
    public async Task Orchestrator_ExpandedLocalFastPathReflexes_LaunchAppsControlWindowsAndMediaWithZeroApiCalls()
    {
        var fx = new OrchestratorFixture(AgentMode.Act);

        fx.Stt.SimulateTranscriptCompleted("open calculator");
        await WaitUntilAsync(() => fx.Input.LaunchedTargets.Count == 1);

        fx.Stt.SimulateTranscriptCompleted("minimize window");
        await WaitUntilAsync(() => fx.Input.WindowCommands.Count == 1);

        fx.Stt.SimulateTranscriptCompleted("volume up");
        await WaitUntilAsync(() => fx.Input.MediaKeys.Count == 1);

        fx.Stt.SimulateTranscriptCompleted("redo");
        await WaitUntilAsync(() => fx.Input.Hotkeys.Count == 1);

        Assert.Equal(0, fx.Vision.CallCount);
        Assert.Equal("calculator", fx.Input.LaunchedTargets[0]);
        Assert.Equal("minimize", fx.Input.WindowCommands[0]);
        Assert.Equal("volume_up", fx.Input.MediaKeys[0]);
        Assert.Equal(["Ctrl", "Y"], fx.Input.Hotkeys[0]);
        await fx.Orchestrator.DisposeAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(predicate(), "Timed out waiting for orchestrator condition.");
    }

    private sealed class OrchestratorFixture
    {
        public FakeScreenCapturer Screen { get; } = new();
        public FakeUiaScanner Uia { get; } = new();
        public FakeInputController Input { get; } = new();
        public FakeOverlayPresenter Overlay { get; } = new();
        public FakeAudioEngine Audio { get; } = new();
        public FakeVisionClient Vision { get; } = new();
        public FakeSttClient Stt { get; } = new();
        public FakeTtsClient Tts { get; } = new();
        public FakeWakeWordDetector WakeWord { get; } = new();
        public RasenganOrchestrator Orchestrator { get; }

        public OrchestratorFixture(
            AgentMode mode,
            long localMonthlyTokenCap = 0,
            long initialMonthlyTokens = 0,
            bool requireApprovalForRiskyActions = false)
        {
            var settingsStore = new InMemorySettingsStore(new RasenganSettings
            {
                Mode = mode,
                VoiceOutputEnabled = false,
                RequireApprovalForRiskyActions = requireApprovalForRiskyActions,
                SubscriptionOnlyMode = true,
                LocalMonthlyTokenCap = localMonthlyTokenCap
            });
            var secretStore = new InMemorySecretStore("test-mistral-key");
            var usageStore = new InMemoryUsageStore(new UsageSnapshot
            {
                MonthlyTotalTokens = initialMonthlyTokens
            });

            Orchestrator = new RasenganOrchestrator(
                Screen, Uia, Input, Overlay, Audio, Vision, Stt, Tts, secretStore, settingsStore, usageStore: usageStore, wakeWordDetector: WakeWord);

            // Model realistic desktop screen mutations when input actions fire (unless a test sets Screen.FreezeHash = true)
            Input.OnMutate = () => Screen.BumpHash();
        }
    }

    private sealed class FakeScreenCapturer : IScreenCapturer
    {
        private readonly MonitorBounds _mon = new(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true);
        private ulong _currentHash = 12345UL;
        private ulong _rawPixelHash = 999001UL;
        public bool FreezeHash { get; set; }
        public bool UseSeparateRawPixelHash { get; set; }
        public bool FreezeRawPixelHash { get; set; }
        public int CaptureCount { get; private set; }
        public CursorOverlayInfo? LastCursorInfo { get; private set; }
        public void BumpHash()
        {
            if (!FreezeHash)
            {
                _currentHash++;
            }

            if (!FreezeRawPixelHash)
            {
                _rawPixelHash++;
            }
        }
        public IReadOnlyList<MonitorBounds> GetMonitors() => [_mon];
        public ScreenFrame? CaptureFrame(int monitorIndex, int maxDimension, int jpegQuality, bool forceKeyframe = false, UiSnapshot? visualMarks = null, CursorOverlayInfo? cursorInfo = null)
        {
            CaptureCount++;
            LastCursorInfo = cursorInfo;
            return new([0xFF, 0xD8, 0xFF, 0xD9], _mon, 1280, 720, DateTimeOffset.UtcNow, _currentHash, forceKeyframe, RawPixelHash: UseSeparateRawPixelHash ? _rawPixelHash : 0UL);
        }
        public byte[]? CaptureCroppedRegion(int monitorIndex, int normX, int normY, int normWidth, int normHeight, int jpegQuality) =>
            [0xFF, 0xD8, 0xFF, 0xD9];
        public void Dispose() { }
    }

    private sealed class FakeUiaScanner : IUiAutomationScanner
    {
        public int BypassCacheCallCount { get; private set; }
        public UiElementNode? TextMatchResult { get; set; }
        public UiElementNode? SmallSnapResult { get; set; }
        public UiSnapshot Snapshot { get; set; } = new(
            "Home",
            "chrome",
            [new UiElementNode(1, "Search", "Edit", "search", true, false, 150, 100, 100, 40, 104, 111)]);

        public UiSnapshot ScanForegroundWindow(MonitorBounds monitor, int maxElements = 80, bool bypassCache = false)
        {
            if (bypassCache)
            {
                BypassCacheCallCount++;
            }

            return Snapshot;
        }

        public UiElementNode? FindElementByText(MonitorBounds monitor, string targetText, int? nearPhysicalX = null, int? nearPhysicalY = null) =>
            TextMatchResult;

        public UiElementNode? FindNearestSmallControl(MonitorBounds monitor, int physicalX, int physicalY, int maxSnapRadiusPx = 22) =>
            SmallSnapResult;
    }

    private sealed class FakeInputController : IInputController
    {
        public List<(int X, int Y, MouseButtonKind Button, int Count)> Clicks { get; } = new();
        public List<IReadOnlyList<string>> Hotkeys { get; } = new();
        public List<IReadOnlyList<(int X, int Y)>> DragPaths { get; } = new();
        public List<string> TypedTexts { get; } = new();
        public List<string> LaunchedTargets { get; } = new();
        public List<string> WindowCommands { get; } = new();
        public List<string> MediaKeys { get; } = new();
        public Action? OnMutate { get; set; }
        public (int X, int Y)? AgentCursorPos { get; set; }
        public (int X, int Y)? UserCursorPos { get; set; } = (384, 216);

        public (int X, int Y)? GetAgentCursorPosition() => AgentCursorPos;
        public (int X, int Y)? GetUserCursorPosition() => UserCursorPos;
        public void InitializeAgentCursor(int physicalX, int physicalY) => AgentCursorPos = (physicalX, physicalY);

        public Task MoveMouseAsync(int physicalX, int physicalY, bool smoothGlide, CancellationToken ct) => Task.CompletedTask;
        public Task ClickAsync(int physicalX, int physicalY, MouseButtonKind button, int clickCount, bool smoothGlide, CancellationToken ct)
        {
            Clicks.Add((physicalX, physicalY, button, clickCount));
            OnMutate?.Invoke();
            return Task.CompletedTask;
        }
        public Task DragAsync(int startX, int startY, int endX, int endY, bool smoothGlide, CancellationToken ct)
        {
            OnMutate?.Invoke();
            return Task.CompletedTask;
        }
        public Task DragPathAsync(IReadOnlyList<(int X, int Y)> physicalPoints, CancellationToken ct)
        {
            DragPaths.Add(physicalPoints);
            OnMutate?.Invoke();
            return Task.CompletedTask;
        }
        public Task TypeTextAsync(string text, CancellationToken ct)
        {
            TypedTexts.Add(text);
            OnMutate?.Invoke();
            return Task.CompletedTask;
        }
        public Task PressHotkeyAsync(IReadOnlyList<string> keys, CancellationToken ct)
        {
            Hotkeys.Add(keys);
            OnMutate?.Invoke();
            return Task.CompletedTask;
        }
        public Task ScrollAsync(int physicalX, int physicalY, int deltaX, int deltaY, CancellationToken ct)
        {
            OnMutate?.Invoke();
            return Task.CompletedTask;
        }
        public bool FocusWindow(string query) => true;
        public bool TryLaunchAppOrUrl(string target) { LaunchedTargets.Add(target); return true; }
        public bool ControlForegroundWindow(string command) { WindowCommands.Add(command); return true; }
        public bool SendMediaKey(string mediaKey) { MediaKeys.Add(mediaKey); return true; }
    }

    private sealed class FakeOverlayPresenter : IOverlayPresenter
    {
        public List<(int X, int Y)> Ripples { get; } = new();
        public List<OverlayAnnotation> Annotations { get; } = new();

        public void SetActiveMonitor(MonitorBounds monitor) { }
        public void SetCaptureExclusion(bool excludeFromCapture) { }
        public void SetAuraState(AgentPhase phase, AgentMode mode, bool showAura) { }
        public void SetAgentCursor(int physicalX, int physicalY, bool visible) { }
        public void TriggerClickRipple(int physicalX, int physicalY, string accentHex = "#FF7000") => Ripples.Add((physicalX, physicalY));
        public void AddOrUpdateAnnotation(OverlayAnnotation annotation) => Annotations.Add(annotation);
        public void ClearAnnotations() => Annotations.Clear();
    }

    private sealed class FakeAudioEngine : IAudioEngine
    {
        public event Action<ReadOnlyMemory<byte>, float>? MicrophoneAudioReady;
        public event Action<float>? PlaybackLevelChanged;
        public bool IsCapturing { get; private set; }
        public bool IsPlayingAudio => false;
        public int FlushCount { get; private set; }

        public void StartMicrophone() => IsCapturing = true;
        public void StopMicrophone() => IsCapturing = false;
        public void SimulateMicrophoneChunk(byte[] pcm, float rms) => MicrophoneAudioReady?.Invoke(pcm, rms);
        public void EnqueuePlaybackPcm24k(ReadOnlySpan<byte> pcm24kMono16) => PlaybackLevelChanged?.Invoke(0.5f);
        public void FlushPlaybackImmediately() => FlushCount++;
        public void Dispose() { }
    }

    private sealed class FakeWakeWordDetector : IWakeWordDetector
    {
        public event Action<string, float>? WakeWordDetected;
        public event Action<string>? StatusMessage;

        public bool IsListening { get; private set; }
        public bool IsAvailable => true;
        public string? LastStartedPhrase { get; private set; }

        public void Start(string wakePhrase)
        {
            LastStartedPhrase = wakePhrase;
            IsListening = true;
        }

        public void Stop() => IsListening = false;

        public void SimulateWakeWord(string matchedText, float confidence = 0.9f) =>
            WakeWordDetected?.Invoke(matchedText, confidence);

        public void Dispose()
        {
            IsListening = false;
            _ = StatusMessage;
        }
    }

    private sealed class FakeVisionClient : IMistralVisionClient
    {
        private readonly Queue<MistralTurnResult> _turns = new();
        public int CallCount { get; private set; }
        public Exception? ThrowNext { get; set; }
        public int DelayNextTurnMs { get; set; }
        public Action? OnTurnStarted { get; set; }
        public bool WasCancelled { get; private set; }
        public IReadOnlyList<MistralMessage>? LastMessages { get; private set; }

        public void EnqueueTurn(MistralTurnResult turn) => _turns.Enqueue(turn);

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
            CallCount++;
            LastMessages = messages;
            OnTurnStarted?.Invoke();
            if (DelayNextTurnMs > 0)
            {
                int delay = DelayNextTurnMs;
                DelayNextTurnMs = 0;
                try
                {
                    await Task.Delay(delay, ct);
                }
                catch (OperationCanceledException)
                {
                    WasCancelled = true;
                    throw;
                }
            }

            if (ThrowNext is not null)
            {
                Exception ex = ThrowNext;
                ThrowNext = null;
                throw ex;
            }

            MistralTurnResult next = _turns.Count > 0
                ? _turns.Dequeue()
                : new MistralTurnResult("Done.", [new AgentAction("done_auto", ActionKind.Done, Summary: "Done")], "stop");
            if (!string.IsNullOrEmpty(next.AssistantText))
            {
                onTextDelta?.Invoke(next.AssistantText);
            }

            return next;
        }

        public Task<ConnectionCheckResult> VerifyConnectionAsync(string apiKey, string requestedModel, CancellationToken ct, string? baseUrlOverride = null) =>
            Task.FromResult(new ConnectionCheckResult(true, "Connected", 50, true));
    }

    private sealed class FakeSttClient : IVoxtralSttClient
    {
        public event Action? SpeechStarted;
        public event Action? SpeechStopped;
        public event Action<string>? TranscriptDelta;
        public event Action<string>? TranscriptCompleted;
        public event Action<string>? ErrorOccurred;
        public event Action? Disconnected;

        public bool IsConnected { get; private set; }
        public int SentAudioChunkCount { get; private set; }
        public int CommitCount { get; private set; }
        public void SimulateSpeechStarted() => SpeechStarted?.Invoke();
        public void SimulateTranscriptDelta(string partial) => TranscriptDelta?.Invoke(partial);
        public void SimulateTranscriptCompleted(string text) => TranscriptCompleted?.Invoke(text);
        public Task ConnectAsync(string apiKey, string model, int targetStreamingDelayMs, CancellationToken ct) { IsConnected = true; return Task.CompletedTask; }
        public Task SendAudioChunkAsync(ReadOnlyMemory<byte> pcm16kMono16, CancellationToken ct) { SentAudioChunkCount++; return Task.CompletedTask; }
        public Task CommitAudioAsync(CancellationToken ct) { CommitCount++; return Task.CompletedTask; }
        public Task DisconnectAsync() { IsConnected = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync()
        {
            _ = SpeechStopped;
            _ = TranscriptDelta;
            _ = TranscriptCompleted;
            _ = ErrorOccurred;
            _ = Disconnected;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeTtsClient : IVoxtralTtsClient
    {
        public int TotalCalls { get; private set; }

        public Task<IVoxtralTtsStreamSession> OpenStreamSessionAsync(string apiKey, string model, string voiceId, Action<ReadOnlyMemory<byte>> onPcm24kAudio, CancellationToken ct)
        {
            TotalCalls++;
            return Task.FromResult<IVoxtralTtsStreamSession>(new DummyTtsSession());
        }

        public Task SpeakAsync(string apiKey, string model, string voiceId, string text, Action<ReadOnlyMemory<byte>> onPcm24kAudio, CancellationToken ct)
        {
            TotalCalls++;
            return Task.CompletedTask;
        }

        private sealed class DummyTtsSession : IVoxtralTtsStreamSession
        {
            public Task AppendTextAsync(string textDelta, CancellationToken ct) => Task.CompletedTask;
            public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
            public Task CompleteAsync(CancellationToken ct) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class InMemorySecretStore(string key) : ISecretStore
    {
        private string? _key = key;
        public string? LoadApiKey() => _key;
        public void SaveApiKey(string apiKey) => _key = apiKey;
        public void ClearApiKey() => _key = null;
    }

    private sealed class InMemorySettingsStore(RasenganSettings initial) : ISettingsStore
    {
        private RasenganSettings _settings = initial;
        public RasenganSettings Load() => _settings.Clone();
        public void Save(RasenganSettings settings) => _settings = settings.Clone();
    }

    private sealed class InMemoryUsageStore(UsageSnapshot initial) : IUsageStore
    {
        private UsageSnapshot _usage = initial;
        public UsageSnapshot Load() => _usage.Clone();
        public void Save(UsageSnapshot snapshot) => _usage = snapshot.Clone();
    }
}
