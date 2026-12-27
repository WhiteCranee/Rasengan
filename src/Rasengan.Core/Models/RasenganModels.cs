using System.Text.Json.Serialization;

namespace Rasengan.Core.Models;

public enum VoiceActivationMode
{
    WakeWordOnly,
    PushToTalkOnly,
    Continuous
}

public enum AgentMode
{
    Act,
    Guide
}

public enum AgentPhase
{
    Idle,
    Listening,
    Thinking,
    Acting,
    AwaitingApproval,
    PausedByUser,
    Error
}

public enum MouseButtonKind
{
    Left,
    Right,
    Middle
}

public enum ActionKind
{
    Click,
    DoubleClick,
    RightClick,
    Move,
    Drag,
    DragPath,
    TypeText,
    PressHotkey,
    Scroll,
    FocusWindow,
    ZoomRegion,
    Look,
    Annotate,
    ClearAnnotations,
    Wait,
    Done
}

public enum AnnotationKind
{
    Box,
    Arrow,
    Callout,
    Ripple,
    Spotlight
}

public enum RiskLevel
{
    Safe,
    NeedsApproval,
    Blocked
}

public sealed record MonitorBounds(
    int Index,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    double DpiScale,
    bool IsPrimary);

public sealed record ScreenFrame(
    byte[] JpegBytes,
    MonitorBounds Monitor,
    int CapturedWidth,
    int CapturedHeight,
    DateTimeOffset CapturedAtUtc,
    ulong ContentHash,
    bool IsKeyframe,
    ulong RawPixelHash = 0);

public sealed record CursorOverlayInfo(
    int? MistralNormX,
    int? MistralNormY,
    int? UserNormX,
    int? UserNormY);

public sealed record UiElementNode(
    int MarkId,
    string Name,
    string ControlType,
    string AutomationId,
    bool IsEnabled,
    bool IsPassword,
    int Left,
    int Top,
    int Width,
    int Height,
    int NormalizedX,
    int NormalizedY,
    string? ValuePreview = null,
    string? State = null,
    bool IsFocused = false,
    string? ContextLabel = null)
{
    public int CenterX => Left + (Width / 2);
    public int CenterY => Top + (Height / 2);
}

public sealed record UiSnapshot(
    string ActiveWindowTitle,
    string ActiveProcessName,
    IReadOnlyList<UiElementNode> Elements,
    ulong StateFingerprint = 0,
    nint WindowHandle = 0,
    bool IsForegroundElevated = false,
    bool IsReadable = true,
    IReadOnlyList<string>? VisibleAlerts = null)
{
    private static readonly HashSet<string> ActionableControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "CheckBox", "ComboBox", "Edit", "Hyperlink", "ListItem",
        "MenuItem", "RadioButton", "Slider", "Spinner", "TabItem", "TreeItem", "SplitButton"
    };

    private static readonly HashSet<string> InputControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "ComboBox", "Document", "Spinner"
    };

    private static readonly HashSet<string> FrameButtonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Minimize", "Minimise", "Maximize", "Maximise", "Restore", "Close",
        "Close window", "Close button", "System", "Help", "Context help"
    };

    public static UiSnapshot Empty { get; } = new(string.Empty, string.Empty, Array.Empty<UiElementNode>(), 0);

    public UiElementNode? FocusedElement
    {
        get
        {
            for (int i = 0; i < Elements.Count; i++)
            {
                if (Elements[i].IsFocused)
                {
                    return Elements[i];
                }
            }

            return null;
        }
    }

    public UiElementNode? FindByMarkId(int markId)
    {
        for (int i = 0; i < Elements.Count; i++)
        {
            if (Elements[i].MarkId == markId)
            {
                return Elements[i];
            }
        }

        return null;
    }

    /// <summary>
    /// True when the foreground window exposes a rich native accessibility tree (&gt;= 8 named non-frame actionable controls),
    /// enabling fast text-first UIA control without uploading a full screenshot on every step.
    /// </summary>
    public bool HasRichActionableTree(int minimumControls = 8)
    {
        if (!IsReadable || IsForegroundElevated || Elements.Count < minimumControls)
        {
            return false;
        }

        int count = 0;
        for (int i = 0; i < Elements.Count; i++)
        {
            UiElementNode el = Elements[i];
            if (!ActionableControlTypes.Contains(el.ControlType))
            {
                continue;
            }

            string trimmed = el.Name.Trim();
            if (trimmed.Length == 0 || FrameButtonNames.Contains(trimmed))
            {
                continue;
            }

            count++;
            if (count >= minimumControls)
            {
                return true;
            }
        }

        return false;
    }

    public ulong ComputeFingerprint()
    {
        if (StateFingerprint != 0)
        {
            return StateFingerprint;
        }

        return ComputeHashInternal(includeNonInputFocus: true);
    }

    /// <summary>
    /// Fingerprint for post-action change verification. Deliberately excludes keyboard focus on buttons/links
    /// (clicking a dead button still focuses it without accomplishing anything), while tracking focus on text inputs,
    /// control values, toggle/selection/expand states, window handle/title, and visible alerts.
    /// </summary>
    public ulong ComputeSubstantiveFingerprint() => ComputeHashInternal(includeNonInputFocus: false);

    private ulong ComputeHashInternal(bool includeNonInputFocus)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offset;

        void MixString(string? s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return;
            }

            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= prime;
            }
        }

        MixString(ActiveProcessName);
        MixString(ActiveWindowTitle);
        h ^= (ulong)WindowHandle.ToInt64();
        h *= prime;
        h ^= IsReadable ? 1UL : 0UL;
        h *= prime;
        h ^= (ulong)Elements.Count;
        h *= prime;

        for (int i = 0; i < Elements.Count; i++)
        {
            UiElementNode el = Elements[i];
            MixString(el.ControlType);
            MixString(el.Name);
            MixString(el.ValuePreview);
            MixString(el.State);
            MixString(el.ContextLabel);
            h ^= el.IsEnabled ? 0x55UL : 0xAAUL;
            h *= prime;
            if (el.IsFocused && (includeNonInputFocus || InputControlTypes.Contains(el.ControlType)))
            {
                h ^= 0xF0C5UL;
                h *= prime;
            }

            h ^= (ulong)((el.NormalizedX << 10) ^ el.NormalizedY);
            h *= prime;
        }

        if (VisibleAlerts is { Count: > 0 })
        {
            for (int i = 0; i < VisibleAlerts.Count; i++)
            {
                MixString(VisibleAlerts[i]);
            }
        }

        return h == 0 ? 1UL : h;
    }
}

public sealed record OverlayAnnotation(
    string Id,
    AnnotationKind Kind,
    int X,
    int Y,
    int Width,
    int Height,
    int? TargetX = null,
    int? TargetY = null,
    string? Label = null,
    int? BadgeNumber = null,
    string AccentHex = "#FF7000",
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record AgentAction(
    string ToolCallId,
    ActionKind Kind,
    int? MarkId = null,
    int? X = null,
    int? Y = null,
    int? EndX = null,
    int? EndY = null,
    int? Width = null,
    int? Height = null,
    string? Text = null,
    IReadOnlyList<string>? Keys = null,
    int? ScrollDeltaX = null,
    int? ScrollDeltaY = null,
    int? DurationMs = null,
    string? WindowQuery = null,
    AnnotationKind? AnnotationKind = null,
    string? Label = null,
    int? BadgeNumber = null,
    string? AccentHex = null,
    string? Summary = null,
    string? Reason = null,
    string? TargetText = null,
    IReadOnlyList<(int X, int Y)>? PathPoints = null);

public sealed record ChatMessageItem(
    string Role,
    string Text,
    DateTimeOffset TimestampUtc);

public sealed record RiskAssessment(
    RiskLevel Level,
    string Category,
    string Reason);

public sealed record ApprovalRequest(
    string RequestId,
    AgentAction Action,
    RiskAssessment Risk,
    string TargetDescription,
    DateTimeOffset CreatedAtUtc);

public sealed record TokenUsage(
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens,
    int CachedTokens = 0);

public sealed class UsageSnapshot
{
    public string MonthKey { get; set; } = DateTime.UtcNow.ToString("yyyy-MM");
    public string DayKey { get; set; } = DateTime.UtcNow.ToString("yyyy-MM-dd");
    public long MonthlyTotalTokens { get; set; }
    public long MonthlyPromptTokens { get; set; }
    public long MonthlyCompletionTokens { get; set; }
    public long DailyTotalTokens { get; set; }
    public int MonthlyApiCalls { get; set; }
    public double MonthlyVoiceInputSeconds { get; set; }
    public long MonthlyVoiceOutputChars { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public UsageSnapshot Clone() => new()
    {
        MonthKey = MonthKey,
        DayKey = DayKey,
        MonthlyTotalTokens = MonthlyTotalTokens,
        MonthlyPromptTokens = MonthlyPromptTokens,
        MonthlyCompletionTokens = MonthlyCompletionTokens,
        DailyTotalTokens = DailyTotalTokens,
        MonthlyApiCalls = MonthlyApiCalls,
        MonthlyVoiceInputSeconds = MonthlyVoiceInputSeconds,
        MonthlyVoiceOutputChars = MonthlyVoiceOutputChars,
        LastUpdatedUtc = LastUpdatedUtc
    };
}

public sealed record AgentStatusUpdate(
    AgentPhase Phase,
    AgentMode Mode,
    string Headline,
    string? LiveTranscript = null,
    string? AssistantSpeech = null,
    bool IsVoiceListening = false,
    bool IsSpeaking = false,
    string? ErrorBanner = null,
    bool IsSubscriptionQuotaError = false,
    bool IsWakeWordArmed = false,
    bool IsPushToTalkActive = false);

public sealed class RasenganSettings
{
    public string ProviderPreset { get; set; } = "Mistral";
    public string ApiBaseUrl { get; set; } = "https://api.mistral.ai";
    public string VisionModel { get; set; } = "mistral-5-flash";
    public string SttModel { get; set; } = "voxtral-mini-transcribe-realtime-3-1";
    public string TtsModel { get; set; } = "voxtral-mini-tts-3-1";
    public string VoiceId { get; set; } = "voice_3150";
    public string ReasoningEffort { get; set; } = "low";
    public string OrbTheme { get; set; } = "RasenganBlue"; // RasenganBlue | MistralFlame
    public AgentMode Mode { get; set; } = AgentMode.Act;
    public VoiceActivationMode ActivationMode { get; set; } = VoiceActivationMode.WakeWordOnly;
    public string WakePhrase { get; set; } = "activate";
    public int SettingsSchemaVersion { get; set; } = 10;
    public bool SubscriptionOnlyMode { get; set; } = true;
    public long LocalMonthlyTokenCap { get; set; } = 0; // 0 = enforce server-side Mistral subscription cap (HTTP 402) only
    public int IdleMicDisconnectSeconds { get; set; } = 12;
    public bool HeadphonesFullDuplex { get; set; } = false;
    public bool VoiceOutputEnabled { get; set; } = false; // Silent by default (no TTS sent back); toggle ON anytime
    public bool ShowShortChat { get; set; } = true;
    public bool HandsFreeVoiceEnabled { get; set; } = false; // Continuous listening DISABLED by default
    public int TargetStreamingDelayMs { get; set; } = 100;
    public int MonitorIndex { get; set; } = 0;
    public int MaxStepsPerTurn { get; set; } = 24;
    public bool RequireApprovalForRiskyActions { get; set; } = false;
    public bool SmartTextFirstVision { get; set; } = true;
    public bool VerifyActionsBeforeDone { get; set; } = true;
    public int CaptureMaxDimension { get; set; } = 1024;
    public int JpegQuality { get; set; } = 64;
    public bool ShowScreenAura { get; set; } = false;
    public bool ShowAgentCursor { get; set; } = true;
    public bool AnimateCursorGlide { get; set; } = false;
    public bool VisibleInObs { get; set; } = true;
    public double? SavedOrbLeft { get; set; }
    public double? SavedOrbTop { get; set; }

    [JsonIgnore]
    public static IReadOnlyList<string> AvailableProviderPresets { get; } =
    [
        "Mistral",
        "OpenRouter",
        "OpenAI",
        "DeepSeek",
        "Groq",
        "Ollama",
        "LM Studio",
        "Custom"
    ];

    public static (string BaseUrl, string DefaultModel) GetProviderPresetDefaults(string preset) =>
        (preset ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "openrouter" => ("https://openrouter.ai/api", "mistralai/mistral-small-3.2-24b-instruct"),
            "openai" => ("https://api.openai.com", "gpt-4o-mini"),
            "deepseek" => ("https://api.deepseek.com", "deepseek-chat"),
            "groq" => ("https://api.groq.com/openai", "meta-llama/llama-4-scout-17b-16e-instruct"),
            "ollama" => ("http://127.0.0.1:11434", "qwen2.5vl:7b"),
            "lm studio" or "lmstudio" => ("http://127.0.0.1:1234", "local-model"),
            _ => ("https://api.mistral.ai", "mistral-5-flash")
        };

    [JsonIgnore]
    public static IReadOnlyList<string> AvailableVisionModels { get; } =
    [
        "mistral-5-flash",
        "mistral-5-nano",
        "mistral-large-4",
        "mistral-small-latest",
        "ministral-8b-latest"
    ];

    [JsonIgnore]
    public static IReadOnlyList<string> AvailableVoices { get; } =
    [
        "voice_3150",
        "voice_447",
        "voice_478",
        "voice_485",
        "en_paul_neutral",
        "gb_jane_neutral",
        "gb_oliver_neutral",
        "fr_marie_neutral"
    ];

    public RasenganSettings Clone() => new()
    {
        ProviderPreset = ProviderPreset,
        ApiBaseUrl = ApiBaseUrl,
        VisionModel = VisionModel,
        SttModel = SttModel,
        TtsModel = TtsModel,
        VoiceId = VoiceId,
        ReasoningEffort = ReasoningEffort,
        OrbTheme = OrbTheme,
        Mode = Mode,
        ActivationMode = ActivationMode,
        WakePhrase = WakePhrase,
        SettingsSchemaVersion = SettingsSchemaVersion,
        SubscriptionOnlyMode = SubscriptionOnlyMode,
        LocalMonthlyTokenCap = LocalMonthlyTokenCap,
        IdleMicDisconnectSeconds = IdleMicDisconnectSeconds,
        HeadphonesFullDuplex = HeadphonesFullDuplex,
        VoiceOutputEnabled = VoiceOutputEnabled,
        ShowShortChat = ShowShortChat,
        HandsFreeVoiceEnabled = HandsFreeVoiceEnabled,
        TargetStreamingDelayMs = TargetStreamingDelayMs,
        MonitorIndex = MonitorIndex,
        MaxStepsPerTurn = MaxStepsPerTurn,
        RequireApprovalForRiskyActions = RequireApprovalForRiskyActions,
        SmartTextFirstVision = SmartTextFirstVision,
        VerifyActionsBeforeDone = VerifyActionsBeforeDone,
        CaptureMaxDimension = CaptureMaxDimension,
        JpegQuality = JpegQuality,
        ShowScreenAura = ShowScreenAura,
        ShowAgentCursor = ShowAgentCursor,
        AnimateCursorGlide = AnimateCursorGlide,
        VisibleInObs = VisibleInObs,
        SavedOrbLeft = SavedOrbLeft,
        SavedOrbTop = SavedOrbTop
    };
}

public static class CoordinateMapper
{
    public const int NormalizedScale = 1000;

    public static (int PhysicalX, int PhysicalY) NormalizedToPhysical(MonitorBounds monitor, int normX, int normY)
    {
        int clampedX = Math.Clamp(normX, 0, NormalizedScale);
        int clampedY = Math.Clamp(normY, 0, NormalizedScale);

        int px = monitor.Left + (int)Math.Round((clampedX / (double)NormalizedScale) * Math.Max(1, monitor.Width - 1));
        int py = monitor.Top + (int)Math.Round((clampedY / (double)NormalizedScale) * Math.Max(1, monitor.Height - 1));
        return (px, py);
    }

    public static (int NormX, int NormY) PhysicalToNormalized(MonitorBounds monitor, int physicalX, int physicalY)
    {
        double nx = ((physicalX - monitor.Left) / (double)Math.Max(1, monitor.Width - 1)) * NormalizedScale;
        double ny = ((physicalY - monitor.Top) / (double)Math.Max(1, monitor.Height - 1)) * NormalizedScale;
        return (
            Math.Clamp((int)Math.Round(nx), 0, NormalizedScale),
            Math.Clamp((int)Math.Round(ny), 0, NormalizedScale));
    }

    public static (int PhysicalX, int PhysicalY, UiElementNode? Element) ResolveTarget(
        MonitorBounds monitor,
        UiSnapshot snapshot,
        int? markId,
        int? normX,
        int? normY)
    {
        if (markId.HasValue)
        {
            UiElementNode? matched = snapshot.FindByMarkId(markId.Value);
            if (matched is not null)
            {
                int cx = Math.Clamp(matched.CenterX, monitor.Left, monitor.Left + Math.Max(0, monitor.Width - 1));
                int cy = Math.Clamp(matched.CenterY, monitor.Top, monitor.Top + Math.Max(0, monitor.Height - 1));
                return (cx, cy, matched);
            }
        }

        if (normX.HasValue && normY.HasValue)
        {
            (int px, int py) = NormalizedToPhysical(monitor, normX.Value, normY.Value);
            return (px, py, null);
        }

        return (monitor.Left + monitor.Width / 2, monitor.Top + monitor.Height / 2, null);
    }

    public static (int Left, int Top, int Width, int Height) NormalizedBoxToPhysical(
        MonitorBounds monitor,
        int normX,
        int normY,
        int normWidth,
        int normHeight)
    {
        (int x1, int y1) = NormalizedToPhysical(monitor, normX, normY);
        (int x2, int y2) = NormalizedToPhysical(monitor, normX + Math.Max(1, normWidth), normY + Math.Max(1, normHeight));
        return (x1, y1, Math.Max(4, x2 - x1), Math.Max(4, y2 - y1));
    }
}
