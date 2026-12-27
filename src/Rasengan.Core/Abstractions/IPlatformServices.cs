using Rasengan.Core.Models;

namespace Rasengan.Core.Abstractions;

public interface IScreenCapturer : IDisposable
{
    IReadOnlyList<MonitorBounds> GetMonitors();

    ScreenFrame? CaptureFrame(
        int monitorIndex,
        int maxDimension,
        int jpegQuality,
        bool forceKeyframe = false,
        UiSnapshot? visualMarks = null,
        CursorOverlayInfo? cursorInfo = null);

    byte[]? CaptureCroppedRegion(
        int monitorIndex,
        int normX,
        int normY,
        int normWidth,
        int normHeight,
        int jpegQuality);
}

public interface IUiAutomationScanner
{
    UiSnapshot ScanForegroundWindow(MonitorBounds monitor, int maxElements = 80, bool bypassCache = false);

    UiElementNode? FindElementByText(
        MonitorBounds monitor,
        string targetText,
        int? nearPhysicalX = null,
        int? nearPhysicalY = null) => null;

    UiElementNode? FindNearestSmallControl(
        MonitorBounds monitor,
        int physicalX,
        int physicalY,
        int maxSnapRadiusPx = 22) => null;
}

public interface IInputController
{
    Task MoveMouseAsync(int physicalX, int physicalY, bool smoothGlide, CancellationToken ct);

    Task ClickAsync(
        int physicalX,
        int physicalY,
        MouseButtonKind button,
        int clickCount,
        bool smoothGlide,
        CancellationToken ct);

    Task DragAsync(
        int startX,
        int startY,
        int endX,
        int endY,
        bool smoothGlide,
        CancellationToken ct);

    Task DragPathAsync(
        IReadOnlyList<(int X, int Y)> physicalPoints,
        CancellationToken ct) => Task.CompletedTask;

    Task TypeTextAsync(string text, CancellationToken ct);

    Task PressHotkeyAsync(IReadOnlyList<string> keys, CancellationToken ct);

    Task ScrollAsync(int physicalX, int physicalY, int deltaX, int deltaY, CancellationToken ct);

    bool FocusWindow(string query);

    bool IsWindowElevated(nint hwnd) => false;
    bool TryLaunchAppOrUrl(string target) => false;
    bool ControlForegroundWindow(string command) => false;
    bool SendMediaKey(string mediaKey) => false;
    nint GetForegroundWindowHandle() => nint.Zero;

    (int X, int Y)? GetAgentCursorPosition() => null;
    (int X, int Y)? GetUserCursorPosition() => null;
    void InitializeAgentCursor(int physicalX, int physicalY) { }
}

public interface IOverlayPresenter
{
    void SetActiveMonitor(MonitorBounds monitor);
    void SetCaptureExclusion(bool excludeFromCapture);
    void SetAuraState(AgentPhase phase, AgentMode mode, bool showAura);
    void SetAgentCursor(int physicalX, int physicalY, bool visible);
    void TriggerClickRipple(int physicalX, int physicalY, string accentHex = "#FF7000");
    void AddOrUpdateAnnotation(OverlayAnnotation annotation);
    void ClearAnnotations();
}

public interface IAudioEngine : IDisposable
{
    event Action<ReadOnlyMemory<byte>, float>? MicrophoneAudioReady;
    event Action<float>? PlaybackLevelChanged;

    bool IsCapturing { get; }
    bool IsPlayingAudio { get; }

    void StartMicrophone();
    void StopMicrophone();
    void EnqueuePlaybackPcm24k(ReadOnlySpan<byte> pcm24kMono16);
    void FlushPlaybackImmediately();
}

public interface IWakeWordDetector : IDisposable
{
    event Action<string, float>? WakeWordDetected;
    event Action<string>? StatusMessage;

    bool IsListening { get; }
    bool IsAvailable { get; }

    void Start(string wakePhrase);
    void Stop();
}

public interface ISecretStore
{
    string? LoadApiKey();
    void SaveApiKey(string apiKey);
    void ClearApiKey();
}

public interface ISettingsStore
{
    RasenganSettings Load();
    void Save(RasenganSettings settings);
}

public interface IUsageStore
{
    UsageSnapshot Load();
    void Save(UsageSnapshot snapshot);
}

public sealed record ConnectionCheckResult(
    bool Ok,
    string Summary,
    int AvailableModelsCount,
    bool HasRequestedVisionModel,
    bool IsBillingBlocked = false,
    string? RecommendedModel = null);

public sealed record TurnTimingMetrics(
    int PayloadBytes,
    int ImageBytes,
    long UploadAndHeadersMs,
    long TtftMs,
    long FirstVisibleMs,
    long TotalStreamMs);

public sealed record MistralTurnResult(
    string AssistantText,
    IReadOnlyList<AgentAction> ToolCalls,
    string? FinishReason,
    TokenUsage? Usage = null,
    TurnTimingMetrics? Timing = null);

public interface IMistralVisionClient
{
    Task<MistralTurnResult> StreamTurnAsync(
        string apiKey,
        string model,
        AgentMode mode,
        IReadOnlyList<MistralMessage> messages,
        Action<string>? onTextDelta,
        CancellationToken ct,
        string? reasoningEffort = "low",
        string? baseUrlOverride = null);

    Task<ConnectionCheckResult> VerifyConnectionAsync(
        string apiKey,
        string requestedModel,
        CancellationToken ct,
        string? baseUrlOverride = null);
}

public interface IVoxtralSttClient : IAsyncDisposable
{
    event Action? SpeechStarted;
    event Action? SpeechStopped;
    event Action<string>? TranscriptDelta;
    event Action<string>? TranscriptCompleted;
    event Action<string>? ErrorOccurred;
    event Action? Disconnected;

    bool IsConnected { get; }

    Task ConnectAsync(string apiKey, string model, int targetStreamingDelayMs, CancellationToken ct);
    Task SendAudioChunkAsync(ReadOnlyMemory<byte> pcm16kMono16, CancellationToken ct);
    Task CommitAudioAsync(CancellationToken ct);
    Task DisconnectAsync();
}

public interface IVoxtralTtsStreamSession : IAsyncDisposable
{
    Task AppendTextAsync(string textDelta, CancellationToken ct);
    Task FlushAsync(CancellationToken ct);
    Task CompleteAsync(CancellationToken ct);
}

public interface IVoxtralTtsClient
{
    Task<IVoxtralTtsStreamSession> OpenStreamSessionAsync(
        string apiKey,
        string model,
        string voiceId,
        Action<ReadOnlyMemory<byte>> onPcm24kAudio,
        CancellationToken ct);

    Task SpeakAsync(
        string apiKey,
        string model,
        string voiceId,
        string text,
        Action<ReadOnlyMemory<byte>> onPcm24kAudio,
        CancellationToken ct);
}

public sealed record MistralMessage(
    string Role,
    string? Text = null,
    byte[]? ImageJpeg = null,
    string? ImageCaption = null,
    IReadOnlyList<AgentAction>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);
