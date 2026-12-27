using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Mistral;
using Rasengan.Core.Models;
using Rasengan.Core.Safety;

namespace Rasengan.Core.Orchestration;

public sealed partial class RasenganOrchestrator : IAsyncDisposable
{
    [GeneratedRegex(
        @"(?i)\b(?:look|see|show|draw|paint|sketch|color|colour|red|blue|green|yellow|purple|orange|pink|icon|picture|image|photo|chart|graph|map|circle|square|line|arrow|here|pointing|cursor|mouse|screen|screenshot|what'?s on|what am i|canvas|pixel|tiny|zoom|layout|design|highlight|annotate)\b",
        RegexOptions.Compiled)]
    private static partial Regex VisualPromptRegex();

    private static readonly HashSet<string> VisualCanvasProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "mspaint", "photoshop", "gimp", "gimp-2.10", "blender", "figma", "robloxplayerbeta",
        "obs64", "vlc", "photos", "microsoft.photos", "krita", "clipstudiopaint", "aseprite"
    };

    private static readonly HashSet<string> FastLaunchApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "calculator", "calc", "notepad", "paint", "ms paint", "mspaint",
        "chrome", "google chrome", "firefox", "edge", "microsoft edge",
        "explorer", "file explorer", "files", "settings", "windows settings",
        "terminal", "windows terminal", "powershell", "cmd", "command prompt",
        "task manager", "taskmgr", "spotify", "discord",
        "vs code", "vscode", "visual studio code", "code", "snipping tool"
    };
    private readonly IScreenCapturer _screen;
    private readonly IUiAutomationScanner _uia;
    private readonly IInputController _input;
    private readonly IOverlayPresenter _overlay;
    private readonly IAudioEngine _audio;
    private readonly IMistralVisionClient _visionClient;
    private readonly IVoxtralSttClient _sttClient;
    private readonly IVoxtralTtsClient _ttsClient;
    private readonly ISecretStore _secretStore;
    private readonly ISettingsStore _settingsStore;
    private readonly IUsageStore? _usageStore;
    private readonly IWakeWordDetector? _wakeWordDetector;
    private readonly ActionRiskClassifier _riskClassifier;

    private readonly object _stateLock = new();
    private readonly List<MistralMessage> _history = new();

    private RasenganSettings _settings;
    private UsageSnapshot _usage;
    private MonitorBounds _activeMonitor;
    private AgentPhase _phase = AgentPhase.Idle;
    private CancellationTokenSource? _activeTurnCts;
    private CancellationTokenSource? _ttsCts;
    private CancellationTokenSource? _activationTimeoutCts;
    private TaskCompletionSource<bool>? _pendingApprovalTcs;
    private ApprovalRequest? _pendingApproval;
    private int _turnGeneration;
    private volatile bool _voiceListening;
    private volatile bool _isActivatedSession;
    private volatile bool _isWakeWordArmed;
    private volatile bool _isPushToTalkActive;
    private volatile bool _pttHoldRequested;
    private volatile bool _sttSleeping;
    private int _wakingSttFlag;
    private int _activatingFlag;
    private readonly Queue<byte[]> _preRollBuffer = new();
    private readonly object _preRollLock = new();
    private readonly object _hotCacheLock = new();
    private ScreenFrame? _hotFrame;
    private UiSnapshot? _hotSnapshot;
    private DateTimeOffset _hotCapturedAtUtc = DateTimeOffset.MinValue;
    private ulong _lastSentFrameHash;
    private ulong _lastSentUiFingerprint;
    private int _hotRefreshInFlight;
    private DateTimeOffset _lastBackgroundRefreshUtc = DateTimeOffset.MinValue;
    private CancellationTokenSource? _speculativeDebounceCts;
    private string? _speculativePrompt;
    private DateTimeOffset _speculativeStartedUtc = DateTimeOffset.MinValue;
    private string? _earlyLocalReflexPrompt;
    private DateTimeOffset _earlyLocalReflexAtUtc = DateTimeOffset.MinValue;
    private string? _lastPreAimedElementName;
    private IVoxtralTtsStreamSession? _prewarmedTtsSession;
    private string? _prewarmedTtsVoice;
    private CancellationTokenSource? _prewarmedTtsCts;
    private int _consecutiveWakeFrames;
    private int _consecutiveBargeInFrames;
    private float _lastPlaybackRms;
    private DateTimeOffset _lastPlaybackAudioUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastUsagePersistUtc = DateTimeOffset.MinValue;
    private string _liveTranscript = string.Empty;
    private string _assistantSpeech = string.Empty;

    public event Action<AgentStatusUpdate>? StatusChanged;
    public event Action<ApprovalRequest?>? ApprovalChanged;
    public event Action<UsageSnapshot>? UsageChanged;
    public event Action<string>? ActivityLogged;
    public event Action<ChatMessageItem>? ChatMessagePosted;

    public RasenganSettings CurrentSettings => _settings.Clone();
    public UsageSnapshot CurrentUsage => _usage.Clone();
    public AgentPhase CurrentPhase => _phase;
    public bool IsVoiceListening => _voiceListening;
    public bool IsWakeWordArmed => _isWakeWordArmed;
    public bool IsActivatedSession => _isActivatedSession;
    public bool IsPushToTalkActive => _isPushToTalkActive;
    public ApprovalRequest? PendingApproval => _pendingApproval;

    public RasenganOrchestrator(
        IScreenCapturer screen,
        IUiAutomationScanner uia,
        IInputController input,
        IOverlayPresenter overlay,
        IAudioEngine audio,
        IMistralVisionClient visionClient,
        IVoxtralSttClient sttClient,
        IVoxtralTtsClient ttsClient,
        ISecretStore secretStore,
        ISettingsStore settingsStore,
        ActionRiskClassifier? riskClassifier = null,
        IUsageStore? usageStore = null,
        IWakeWordDetector? wakeWordDetector = null)
    {
        _screen = screen;
        _uia = uia;
        _input = input;
        _overlay = overlay;
        _audio = audio;
        _visionClient = visionClient;
        _sttClient = sttClient;
        _ttsClient = ttsClient;
        _secretStore = secretStore;
        _settingsStore = settingsStore;
        _usageStore = usageStore;
        _wakeWordDetector = wakeWordDetector;
        _riskClassifier = riskClassifier ?? new ActionRiskClassifier();

        _settings = _settingsStore.Load();
        _settings.SttModel = VoxtralRealtimeSttClient.NormalizeSttModelId(_settings.SttModel);
        _usage = NormalizeUsageRollover(_usageStore?.Load() ?? new UsageSnapshot());

        _activeMonitor = ResolveMonitor(_settings.MonitorIndex);
        _overlay.SetActiveMonitor(_activeMonitor);
        _overlay.SetCaptureExclusion(!_settings.VisibleInObs);
        if (_settings.Mode == AgentMode.Act && _settings.ShowAgentCursor)
        {
            // Park Mistral's independent cursor visibly below the Rasengan orb & sync controller state from launch
            int parkX = _activeMonitor.Left + (_activeMonitor.Width / 2);
            int parkY = _activeMonitor.Top + Math.Max(220, (int)(_activeMonitor.Height * 0.24));
            _input.InitializeAgentCursor(parkX, parkY);
            _overlay.SetAgentCursor(parkX, parkY, true);
        }

        _audio.MicrophoneAudioReady += OnMicrophoneAudioReady;
        _audio.PlaybackLevelChanged += OnPlaybackLevelChanged;
        _sttClient.SpeechStarted += OnSttSpeechStarted;
        _sttClient.TranscriptDelta += OnSttTranscriptDelta;
        _sttClient.TranscriptCompleted += OnSttTranscriptCompleted;
        _sttClient.ErrorOccurred += OnSttError;
        _sttClient.Disconnected += OnSttUnexpectedDisconnect;

        if (_wakeWordDetector is not null)
        {
            _wakeWordDetector.WakeWordDetected += OnLocalWakeWordDetected;
            _wakeWordDetector.StatusMessage += OnWakeWordStatusMessage;
        }
    }

    /// <summary>
    /// Starts Rasengan in the configured activation mode.
    /// In default WakeWordOnly mode, continuous listening is disabled: zero audio/screenshots/network until "Ninjutsu, activate." or Push-to-Talk.
    /// </summary>
    public async Task InitializeVoiceModeAsync(CancellationToken ct = default)
    {
        if (_settings.ActivationMode == VoiceActivationMode.Continuous)
        {
            _isActivatedSession = true;
            await StartVoiceListeningAsync(ct).ConfigureAwait(false);
            return;
        }

        await ArmStandbyAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Enters strict pre-trigger standby: stops mic capture, disconnects all sockets, clears cached frames/audio,
    /// and (in WakeWordOnly mode) starts ONLY the 100% local offline wake-word detector.
    /// </summary>
    public async Task ArmStandbyAsync(string? customStatus = null)
    {
        CancelActivationTimeout();
        _isActivatedSession = false;
        _isPushToTalkActive = false;
        _pttHoldRequested = false;
        _voiceListening = false;
        _sttSleeping = false;
        _liveTranscript = string.Empty;

        _audio.StopMicrophone();
        await _sttClient.DisconnectAsync().ConfigureAwait(false);
        await DisposePrewarmedTtsAsync().ConfigureAwait(false);

        // Zero retained screenshots or pre-trigger audio buffers before wake trigger
        lock (_hotCacheLock)
        {
            _hotFrame = null;
            _hotSnapshot = null;
            _hotCapturedAtUtc = DateTimeOffset.MinValue;
        }

        lock (_preRollLock)
        {
            _preRollBuffer.Clear();
        }

        if (_settings.ActivationMode == VoiceActivationMode.WakeWordOnly && _wakeWordDetector is not null)
        {
            _wakeWordDetector.Start(_settings.WakePhrase);
            _isWakeWordArmed = _wakeWordDetector.IsListening;
        }
        else
        {
            _wakeWordDetector?.Stop();
            _isWakeWordArmed = false;
        }

        string headline = customStatus ?? (_isWakeWordArmed
            ? $"Standby — say \"{_settings.WakePhrase}\" or hold Ctrl+Alt+Space"
            : "Standby — hold Ctrl+Alt+Space (Push-to-Talk)");

        SetPhase(AgentPhase.Idle, headline);
    }

    public async Task TriggerManualListenOnceAsync(CancellationToken ct = default)
    {
        await ActivateListeningSessionAsync(isPushToTalk: false, "Manual Push-to-Talk", ct).ConfigureAwait(false);
    }

    public async Task BeginPushToTalkAsync(CancellationToken ct = default)
    {
        if (_pttHoldRequested || _isPushToTalkActive)
        {
            return;
        }

        _pttHoldRequested = true;
        await ActivateListeningSessionAsync(isPushToTalk: true, "Push-to-Talk (hold)", ct).ConfigureAwait(false);
    }

    public async Task EndPushToTalkAsync()
    {
        _pttHoldRequested = false;
        if (!_isPushToTalkActive)
        {
            return;
        }

        _isPushToTalkActive = false;
        int genBefore = Volatile.Read(ref _turnGeneration);

        // Stop microphone immediately upon key release so zero audio is captured after release
        _audio.StopMicrophone();
        _voiceListening = false;

        if (_sttClient.IsConnected)
        {
            PublishStatus(AgentPhase.Thinking, "Processing push-to-talk…");
            await _sttClient.CommitAudioAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // Wait briefly for Voxtral to emit TranscriptCompleted for the committed audio
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(1100);
        while (DateTime.UtcNow < deadline && Volatile.Read(ref _turnGeneration) == genBefore)
        {
            if (_phase is AgentPhase.Thinking or AgentPhase.Acting or AgentPhase.AwaitingApproval)
            {
                break;
            }

            await Task.Delay(40).ConfigureAwait(false);
        }

        if (_settings.ActivationMode != VoiceActivationMode.Continuous &&
            Volatile.Read(ref _turnGeneration) == genBefore &&
            _phase is AgentPhase.Listening or AgentPhase.Idle)
        {
            // No speech came through during PTT hold; return cleanly to standby
            await ArmStandbyAsync("No speech heard — back in standby").ConfigureAwait(false);
        }
    }

    private void OnLocalWakeWordDetected(string matchedText, float confidence)
    {
        if (_settings.ActivationMode != VoiceActivationMode.WakeWordOnly)
        {
            return;
        }

        ActivityLogged?.Invoke($"Local wake word detected: \"{matchedText}\" (conf={confidence:0.00}).");
        _ = ActivateListeningSessionAsync(isPushToTalk: false, $"Wake phrase \"{matchedText}\"");
    }

    private void OnWakeWordStatusMessage(string message)
    {
        ActivityLogged?.Invoke(message);
    }

    private async Task ActivateListeningSessionAsync(
        bool isPushToTalk,
        string triggerSource,
        CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _activatingFlag, 1, 0) != 0)
        {
            return;
        }

        try
        {
            string? apiKey = _secretStore.LoadApiKey();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                PublishError("Add your Mistral API key in Settings before activating voice.", isQuota: false);
                return;
            }

            if (IsLocalMonthlyCapExceeded(out string capMsg))
            {
                PublishError(capMsg, isQuota: true);
                return;
            }

            // Immediately stop any in-progress AI action/thinking when the user activates voice!
            if (_phase is AgentPhase.Thinking or AgentPhase.Acting)
            {
                InterruptActiveActionForUserSpeech($"User voice ({triggerSource})");
            }

            // Stop local offline wake-word detector first so mic device transitions cleanly
            _wakeWordDetector?.Stop();
            _isWakeWordArmed = false;
            _isActivatedSession = true;
            _isPushToTalkActive = isPushToTalk;

            // Show clear immediate visual LISTENING indicator while socket handshake starts
            SetPhase(
                AgentPhase.Listening,
                isPushToTalk ? "PUSH-TO-TALK — Activating…" : "LISTENING — Activating…");

            string sttModel = VoxtralRealtimeSttClient.NormalizeSttModelId(_settings.SttModel);
            await _sttClient.ConnectAsync(apiKey, sttModel, _settings.TargetStreamingDelayMs, ct)
                .ConfigureAwait(false);

            // If user already released Push-to-Talk before connection finished, disarm cleanly
            if (isPushToTalk && !_pttHoldRequested)
            {
                await ArmStandbyAsync("Push-to-Talk released — back in standby").ConfigureAwait(false);
                return;
            }

            _audio.StartMicrophone();
            _voiceListening = true;
            _sttSleeping = false;
            _consecutiveWakeFrames = 0;
            _consecutiveBargeInFrames = 0;
            _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
            _liveTranscript = string.Empty;

            // Emit live listening state with IsVoiceListening == true for visual indicator & orb flare
            SetPhase(
                AgentPhase.Listening,
                isPushToTalk ? "PUSH-TO-TALK — Speak now, release to send" : "LISTENING — Speak your command");

            // Warm HTTP/2 TLS + TTS sockets AFTER trigger while user speaks so turn 1 never hits a cold-start stall!
            _ = PrewarmConnectionsAsync(apiKey);

            ActivityLogged?.Invoke($"Activated ({triggerSource}) — listening live.");

            // Auto-disarm back to local standby if the user stays silent for 12s after activation (non-PTT)
            if (!isPushToTalk && _settings.ActivationMode != VoiceActivationMode.Continuous)
            {
                StartActivationIdleTimeout(TimeSpan.FromSeconds(12));
            }
        }
        catch (Exception ex)
        {
            _voiceListening = false;
            _isActivatedSession = false;
            _isPushToTalkActive = false;
            _audio.StopMicrophone();
            bool isQuota = ex.Message.Contains("402", StringComparison.Ordinal) ||
                           ex.Message.Contains("2303", StringComparison.Ordinal) ||
                           ex.Message.Contains("2314", StringComparison.Ordinal);
            PublishError($"Voice activation error: {ex.Message}", isQuota);
            ActivityLogged?.Invoke($"Voice error: {ex.Message}");

            if (!isQuota && _settings.ActivationMode == VoiceActivationMode.WakeWordOnly)
            {
                await ArmStandbyAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _activatingFlag, 0);
        }
    }

    private void StartActivationIdleTimeout(TimeSpan timeout)
    {
        CancelActivationTimeout();
        var cts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _activationTimeoutCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeout, cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested &&
                    _phase == AgentPhase.Listening &&
                    !_isPushToTalkActive &&
                    _settings.ActivationMode != VoiceActivationMode.Continuous)
                {
                    ActivityLogged?.Invoke("Activation timed out with no speech — returning to local standby.");
                    await ArmStandbyAsync("Listening ended — back in wake-word standby").ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelActivationTimeout()
    {
        lock (_stateLock)
        {
            _activationTimeoutCts?.Cancel();
            _activationTimeoutCts?.Dispose();
            _activationTimeoutCts = null;
        }
    }

    private async Task PauseActivatedCaptureOnlyAsync()
    {
        CancelActivationTimeout();
        _voiceListening = false;
        _isPushToTalkActive = false;
        _audio.StopMicrophone();
        await _sttClient.DisconnectAsync().ConfigureAwait(false);
    }

    public IReadOnlyList<MonitorBounds> GetAvailableMonitors() => _screen.GetMonitors();

    public Task<ConnectionCheckResult> VerifyConnectionAsync(
        string? overrideApiKey = null,
        CancellationToken ct = default,
        string? overrideBaseUrl = null,
        string? overrideModel = null)
    {
        string? key = !string.IsNullOrWhiteSpace(overrideApiKey)
            ? overrideApiKey.Trim()
            : _secretStore.LoadApiKey();

        string baseUrl = !string.IsNullOrWhiteSpace(overrideBaseUrl)
            ? overrideBaseUrl.Trim()
            : _settings.ApiBaseUrl;

        string model = !string.IsNullOrWhiteSpace(overrideModel)
            ? overrideModel.Trim()
            : _settings.VisionModel;

        return _visionClient.VerifyConnectionAsync(key ?? string.Empty, model, ct, baseUrl);
    }

    public void UpdateSettings(RasenganSettings updated, string? newApiKey = null)
    {
        VoiceActivationMode previousMode = _settings.ActivationMode;
        string previousPhrase = _settings.WakePhrase;

        _settings = updated.Clone();
        _settings.SttModel = VoxtralRealtimeSttClient.NormalizeSttModelId(_settings.SttModel);
        _settings.HandsFreeVoiceEnabled = _settings.ActivationMode == VoiceActivationMode.Continuous;
        _settingsStore.Save(_settings);

        if (newApiKey is not null)
        {
            if (string.IsNullOrWhiteSpace(newApiKey))
            {
                _secretStore.ClearApiKey();
            }
            else
            {
                _secretStore.SaveApiKey(newApiKey.Trim());
            }
        }

        _activeMonitor = ResolveMonitor(_settings.MonitorIndex);
        _overlay.SetActiveMonitor(_activeMonitor);
        _overlay.SetCaptureExclusion(!_settings.VisibleInObs);
        if (_settings.Mode == AgentMode.Act && _settings.ShowAgentCursor)
        {
            // Park Mistral's independent cursor visibly below the Rasengan orb & sync controller state from launch
            int parkX = _activeMonitor.Left + (_activeMonitor.Width / 2);
            int parkY = _activeMonitor.Top + Math.Max(220, (int)(_activeMonitor.Height * 0.24));
            _input.InitializeAgentCursor(parkX, parkY);
            _overlay.SetAgentCursor(parkX, parkY, true);
        }
        _overlay.SetAuraState(_phase, _settings.Mode, _settings.ShowScreenAura);

        if (!updated.VoiceOutputEnabled)
        {
            InterruptSpeechOutputOnly();
            _ = DisposePrewarmedTtsAsync();
        }

        if (previousMode != _settings.ActivationMode ||
            !string.Equals(previousPhrase, _settings.WakePhrase, StringComparison.OrdinalIgnoreCase))
        {
            _ = InitializeVoiceModeAsync();
        }
        else
        {
            PublishStatus(_phase, $"Saved — {_settings.Mode} mode ({_settings.VisionModel})");
        }
    }

    public void ResetLocalUsageCounters()
    {
        lock (_stateLock)
        {
            _usage = new UsageSnapshot();
            _usageStore?.Save(_usage);
        }

        UsageChanged?.Invoke(CurrentUsage);
        ActivityLogged?.Invoke("Local subscription usage counters reset.");
    }

    public void SetMode(AgentMode mode)
    {
        if (_settings.Mode == mode)
        {
            return;
        }

        _settings.Mode = mode;
        _settingsStore.Save(_settings);

        if (mode == AgentMode.Guide)
        {
            _overlay.SetAgentCursor(0, 0, false);
        }
        else if (_settings.ShowAgentCursor)
        {
            _overlay.SetAgentCursor(
                _activeMonitor.Left + (_activeMonitor.Width / 2),
                _activeMonitor.Top + Math.Max(220, (int)(_activeMonitor.Height * 0.24)),
                true);
        }

        _overlay.SetAuraState(_phase, _settings.Mode, _settings.ShowScreenAura);
        PublishStatus(_phase, mode == AgentMode.Act ? "Act Mode — Live Desktop Control" : "Guide Mode — Visual Coaching Only");
    }

    public async Task ToggleVoiceListeningAsync(CancellationToken ct = default)
    {
        if (_voiceListening || _isActivatedSession)
        {
            if (_settings.ActivationMode == VoiceActivationMode.Continuous)
            {
                await StopVoiceListeningAsync().ConfigureAwait(false);
            }
            else
            {
                await ArmStandbyAsync("Paused — back in standby").ConfigureAwait(false);
            }
        }
        else if (_settings.ActivationMode == VoiceActivationMode.Continuous)
        {
            await StartVoiceListeningAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await TriggerManualListenOnceAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task StartVoiceListeningAsync(CancellationToken ct = default)
    {
        if (_settings.ActivationMode != VoiceActivationMode.Continuous)
        {
            await TriggerManualListenOnceAsync(ct).ConfigureAwait(false);
            return;
        }

        string? apiKey = _secretStore.LoadApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            PublishError("Add your Mistral API key in Settings to start live voice.", isQuota: false);
            return;
        }

        if (IsLocalMonthlyCapExceeded(out string capMsg))
        {
            PublishError(capMsg, isQuota: true);
            return;
        }

        try
        {
            _wakeWordDetector?.Stop();
            _isWakeWordArmed = false;
            _isActivatedSession = true;

            string sttModel = VoxtralRealtimeSttClient.NormalizeSttModelId(_settings.SttModel);
            await _sttClient.ConnectAsync(apiKey, sttModel, _settings.TargetStreamingDelayMs, ct)
                .ConfigureAwait(false);
            _audio.StartMicrophone();
            _voiceListening = true;
            _sttSleeping = false;
            _consecutiveWakeFrames = 0;
            _consecutiveBargeInFrames = 0;
            _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
            _liveTranscript = string.Empty;

            if (_phase is AgentPhase.Idle or AgentPhase.PausedByUser or AgentPhase.Error)
            {
                SetPhase(AgentPhase.Listening, "Listening — continuous mode");
            }
            else
            {
                PublishStatus(_phase, "Listening — continuous mode");
            }

            ActivityLogged?.Invoke($"Connected Voxtral Realtime STT ({sttModel}).");

            TriggerBackgroundPerceptionRefresh();
            _ = PrewarmConnectionsAsync(apiKey);
        }
        catch (Exception ex)
        {
            _voiceListening = false;
            _isActivatedSession = false;
            _sttSleeping = false;
            _audio.StopMicrophone();
            bool isQuota = ex.Message.Contains("402", StringComparison.Ordinal) ||
                           ex.Message.Contains("2303", StringComparison.Ordinal) ||
                           ex.Message.Contains("2314", StringComparison.Ordinal);
            PublishError($"Voice connection error: {ex.Message}", isQuota);
            ActivityLogged?.Invoke($"Voice error: {ex.Message}");
        }
    }

    public async Task StopVoiceListeningAsync(string? reason = null)
    {
        _voiceListening = false;
        _sttSleeping = false;
        _audio.StopMicrophone();
        await _sttClient.DisconnectAsync().ConfigureAwait(false);

        if (_phase == AgentPhase.Listening)
        {
            SetPhase(AgentPhase.Idle, reason ?? "Paused — click orb to talk");
        }
        else
        {
            PublishStatus(_phase, reason ?? "Muted");
        }
    }

    public Task SubmitUserPromptAsync(string userPrompt)
    {
        string trimmed = userPrompt.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return Task.CompletedTask;
        }

        if (_pendingApproval is not null && TryParseApprovalReply(trimmed, out bool approved))
        {
            ResolveApproval(approved);
            return Task.CompletedTask;
        }

        if (IsLocalMonthlyCapExceeded(out string capMsg))
        {
            PublishError(capMsg, isQuota: true);
            return Task.CompletedTask;
        }

        int generation = BeginNewTurnCancellation();
        CancellationToken turnCt = _activeTurnCts!.Token;

        _ = Task.Run(() => RunAgentLoopAsync(trimmed, generation, turnCt));
        return Task.CompletedTask;
    }

    public void ResolveApproval(bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_stateLock)
        {
            tcs = _pendingApprovalTcs;
            _pendingApprovalTcs = null;
            _pendingApproval = null;
        }

        ApprovalChanged?.Invoke(null);
        tcs?.TrySetResult(approved);
    }

    public void NotifyUserPhysicalOverride(string reason = "Manual override")
    {
        if (_phase is AgentPhase.Idle or AgentPhase.PausedByUser or AgentPhase.Listening)
        {
            return;
        }

        CancelActiveTurnAndAudio();
        _overlay.SetAgentCursor(0, 0, false);
        SetPhase(AgentPhase.PausedByUser, $"Paused — {reason}");
        ActivityLogged?.Invoke($"Instant override: {reason}");
    }

    public void EmergencyStop(string reason = "Stopped by user")
    {
        CancelActiveTurnAndAudio();
        _overlay.SetAgentCursor(0, 0, false);
        _overlay.ClearAnnotations();
        ActivityLogged?.Invoke(reason);

        if (_settings.ActivationMode != VoiceActivationMode.Continuous)
        {
            _ = ArmStandbyAsync(reason);
        }
        else
        {
            SetPhase(_voiceListening ? AgentPhase.Listening : AgentPhase.PausedByUser, reason);
        }
    }

    public void ResetConversation()
    {
        CancelActiveTurnAndAudio();
        lock (_stateLock)
        {
            _history.Clear();
            _lastSentFrameHash = 0;
            _lastSentUiFingerprint = 0;
        }

        _overlay.ClearAnnotations();
        _overlay.SetAgentCursor(0, 0, false);
        _assistantSpeech = string.Empty;
        _liveTranscript = string.Empty;
        SetPhase(_voiceListening ? AgentPhase.Listening : AgentPhase.Idle, "New session ready");
    }

    private void OnPlaybackLevelChanged(float rms)
    {
        _lastPlaybackRms = rms;
        if (rms > 0.005f)
        {
            _lastPlaybackAudioUtc = DateTimeOffset.UtcNow;
        }
    }

    private void OnMicrophoneAudioReady(ReadOnlyMemory<byte> pcm16k, float rmsLevel)
    {
        // Strict pre-trigger privacy gate: NEVER record, buffer, or transmit audio unless explicitly activated (or Continuous mode).
        if (!_voiceListening || (!_isActivatedSession && _settings.ActivationMode != VoiceActivationMode.Continuous))
        {
            return;
        }

        // Standby sleep mode applies ONLY when Continuous mode is explicitly enabled by the user
        if (_sttSleeping || !_sttClient.IsConnected)
        {
            if (_settings.ActivationMode != VoiceActivationMode.Continuous)
            {
                return;
            }

            BufferPreRollChunk(pcm16k.Span);

            // Require 4 consecutive voiced frames (~80ms >= 0.055 RMS) so keyboard clicks/desk taps never wake Voxtral
            if (rmsLevel >= 0.055f)
            {
                _consecutiveWakeFrames++;
                if (_consecutiveWakeFrames >= 4)
                {
                    _consecutiveWakeFrames = 0;
                    _ = WakeSttFromSleepAsync();
                }
            }
            else
            {
                _consecutiveWakeFrames = 0;
            }

            return;
        }

        // Duplex Echo Guard: prevent Mistral from hearing its own TTS speaker output while still allowing deliberate barge-in.
        bool inPlaybackWindow = _audio.IsPlayingAudio ||
                                (DateTimeOffset.UtcNow - _lastPlaybackAudioUtc).TotalMilliseconds < 320;

        if (inPlaybackWindow && !_settings.HeadphonesFullDuplex)
        {
            float bargeThreshold = Math.Max(0.24f, _lastPlaybackRms * 1.45f);
            if (rmsLevel >= bargeThreshold)
            {
                _consecutiveBargeInFrames++;
                if (_consecutiveBargeInFrames >= 3)
                {
                    _consecutiveBargeInFrames = 0;
                    InterruptSpeechOutputOnly();
                }
                else
                {
                    return;
                }
            }
            else
            {
                _consecutiveBargeInFrames = 0;
                return;
            }
        }
        else
        {
            _consecutiveBargeInFrames = 0;
            if (_audio.IsPlayingAudio && rmsLevel > 0.12f)
            {
                InterruptSpeechOutputOnly();
            }
        }

        // Track active streamed STT seconds
        double chunkSeconds = pcm16k.Length / 32000.0;
        RecordVoiceInputSeconds(chunkSeconds);

        if (rmsLevel > 0.045f || inPlaybackWindow)
        {
            _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
        }
        else if (_settings.ActivationMode == VoiceActivationMode.Continuous &&
                 _settings.IdleMicDisconnectSeconds > 0 &&
                 _phase == AgentPhase.Listening &&
                 (DateTimeOffset.UtcNow - _lastVoiceActivityUtc).TotalSeconds >= _settings.IdleMicDisconnectSeconds)
        {
            _ = EnterSttStandbySleepAsync();
            return;
        }

        _ = _sttClient.SendAudioChunkAsync(pcm16k, CancellationToken.None);
    }

    private void BufferPreRollChunk(ReadOnlySpan<byte> pcmChunk)
    {
        byte[] copy = pcmChunk.ToArray();
        lock (_preRollLock)
        {
            _preRollBuffer.Enqueue(copy);
            while (_preRollBuffer.Count > 24) // ~480ms pre-roll at 20ms/chunk so waking from 12s sleep never clips opening syllables
            {
                _preRollBuffer.Dequeue();
            }
        }
    }

    private async Task EnterSttStandbySleepAsync()
    {
        if (_sttSleeping || !_voiceListening)
        {
            return;
        }

        _sttSleeping = true;
        await _sttClient.DisconnectAsync().ConfigureAwait(false);
        ActivityLogged?.Invoke("Voice standby (0 sub usage while quiet — just talk to wake).");
        PublishStatus(AgentPhase.Listening, "Standby — just talk anytime");
    }

    private async Task WakeSttFromSleepAsync()
    {
        if (!_voiceListening || Interlocked.CompareExchange(ref _wakingSttFlag, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (IsLocalMonthlyCapExceeded(out string capMsg))
            {
                PublishError(capMsg, isQuota: true);
                return;
            }

            string? apiKey = _secretStore.LoadApiKey();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return;
            }

            string sttModel = VoxtralRealtimeSttClient.NormalizeSttModelId(_settings.SttModel);
            await _sttClient.ConnectAsync(apiKey, sttModel, _settings.TargetStreamingDelayMs, CancellationToken.None)
                .ConfigureAwait(false);

            List<byte[]> preRoll;
            lock (_preRollLock)
            {
                preRoll = new List<byte[]>(_preRollBuffer);
                _preRollBuffer.Clear();
            }

            foreach (byte[] chunk in preRoll)
            {
                await _sttClient.SendAudioChunkAsync(chunk, CancellationToken.None).ConfigureAwait(false);
            }

            _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
            _sttSleeping = false;
            PublishStatus(_phase, "Hearing you…");
        }
        catch (Exception ex)
        {
            ActivityLogged?.Invoke($"Voice wake error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _wakingSttFlag, 0);
        }
    }

    private void OnSttSpeechStarted()
    {
        CancelActivationTimeout();
        CancelPendingSpeculativeDebounce();
        _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
        _speculativePrompt = null;
        _earlyLocalReflexPrompt = null;
        _lastPreAimedElementName = null;

        // ALWAYS stop any in-progress AI action/thinking immediately the instant the user starts speaking!
        if (_phase is AgentPhase.Thinking or AgentPhase.Acting)
        {
            InterruptActiveActionForUserSpeech("User started speaking");
        }
        else if (_settings.HeadphonesFullDuplex || !_audio.IsPlayingAudio)
        {
            InterruptSpeechOutputOnly();
        }

        // Pre-capture screen & UIA immediately when user starts speaking (ONLY after explicit activation or Continuous mode!)
        if (_isActivatedSession || _settings.ActivationMode == VoiceActivationMode.Continuous)
        {
            _lastBackgroundRefreshUtc = DateTimeOffset.UtcNow;
            TriggerBackgroundPerceptionRefresh();
        }

        PublishStatus(_phase, string.Empty);
    }

    private void OnSttTranscriptDelta(string partialText)
    {
        CancelActivationTimeout();
        _lastVoiceActivityUtc = DateTimeOffset.UtcNow;
        _liveTranscript = partialText;
        // Keep side text clean (do not spam raw partial speech transcripts onto the screen)
        PublishStatus(_phase, string.Empty);

        if (string.IsNullOrWhiteSpace(partialText))
        {
            return;
        }

        // Continuously keep screen frame + UIA marks hot while user is speaking (zero capture wait when ready!)
        if ((_isActivatedSession || _settings.ActivationMode == VoiceActivationMode.Continuous) &&
            (DateTimeOffset.UtcNow - _lastBackgroundRefreshUtc).TotalMilliseconds >= 650)
        {
            _lastBackgroundRefreshUtc = DateTimeOffset.UtcNow;
            TriggerBackgroundPerceptionRefresh();
        }

        string trimmed = partialText.Trim();
        string lowerClean = trimmed.ToLowerInvariant().TrimEnd('.', '!', '?', ',');

        // ALWAYS immediately stop any in-progress AI action/thinking as soon as ANY spoken words arrive
        // (unless this delta is merely a trivial trailing word like "please" on the exact speculative turn just launched!).
        if (_phase is AgentPhase.Thinking or AgentPhase.Acting && trimmed.Any(char.IsLetterOrDigit))
        {
            bool isSameSpeculativeContinuation =
                _speculativePrompt is not null &&
                (DateTimeOffset.UtcNow - _speculativeStartedUtc).TotalSeconds < 6.0 &&
                IsSpeculativeCoveredByFinal(_speculativePrompt, trimmed);

            if (!isSameSpeculativeContinuation)
            {
                CancelPendingSpeculativeDebounce();
                if (lowerClean is "stop" or "cancel" or "abort" or "arrête" or "arrete" or "stoppe")
                {
                    _earlyLocalReflexPrompt = lowerClean;
                    _earlyLocalReflexAtUtc = DateTimeOffset.UtcNow;
                    EmergencyStop("Stopped");
                    return;
                }

                InterruptActiveActionForUserSpeech($"User spoke: \"{trimmed}\"");
            }
        }

        // Do not speculatively act while holding Push-to-Talk key or answering a risk approval prompt
        if (_isPushToTalkActive || _pendingApproval is not null || _settings.Mode != AgentMode.Act)
        {
            return;
        }

        // Layer 2: Real-time cursor pre-aiming while you speak! If you mention a visible button ("click Post",
        // "press Pencil", "open Follow"), [MISTRAL]'s cursor immediately locks onto it in real time (0 API tokens!).
        TryPreAimCursorFromPartialSpeech(trimmed);

        // Layer 3: Continuous mid-speech preparedness & speculative early launch ONLY when intent is crystal-clear!
        UiSnapshot? hotSnap;
        lock (_hotCacheLock)
        {
            hotSnap = _hotSnapshot;
        }

        // Check fast standalone local reflexes first (brief 180ms stability window so we don't cut off longer sentences)
        if (IsInstantLocalReflexCommand(lowerClean))
        {
            ScheduleSpeculativeTrigger(trimmed, delayMs: 180, isLocalReflex: true);
            return;
        }

        if (IsCrystalClearActionableIntent(trimmed, hotSnap, out bool highConfidenceImmediate))
        {
            // If exact visible UI target matched (e.g. "Click Post", "Click Pencil") or sentence ended with punctuation,
            // launch Mistral IMMEDIATELY (60ms coalesce) instead of waiting 400-700ms for end-of-speech silence!
            ScheduleSpeculativeTrigger(trimmed, delayMs: highConfidenceImmediate ? 60 : 230, isLocalReflex: false);
        }
        else
        {
            CancelPendingSpeculativeDebounce();
        }
    }

    private void OnSttTranscriptCompleted(string finalText)
    {
        CancelActivationTimeout();
        CancelPendingSpeculativeDebounce();
        _lastVoiceActivityUtc = DateTimeOffset.UtcNow;

        // Ignore punctuation-only / ambient click glitches so they never burn an API turn
        if (string.IsNullOrWhiteSpace(finalText) || !finalText.Any(char.IsLetterOrDigit))
        {
            if (_settings.ActivationMode != VoiceActivationMode.Continuous)
            {
                _ = ArmStandbyAsync("Back in standby");
            }

            return;
        }

        _liveTranscript = finalText;
        ActivityLogged?.Invoke($"You: {finalText}");

        if (_pendingApproval is not null && TryParseApprovalReply(finalText, out bool approved))
        {
            ResolveApproval(approved);
            return;
        }

        string lower = finalText.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');

        // Deduplicate if this exact local reflex already fired mid-speech (<4s ago)
        if (_earlyLocalReflexPrompt is not null &&
            (DateTimeOffset.UtcNow - _earlyLocalReflexAtUtc).TotalSeconds < 4.5 &&
            IsSpeculativeCoveredByFinal(_earlyLocalReflexPrompt, finalText))
        {
            _earlyLocalReflexPrompt = null;
            return;
        }

        if (lower is "stop" or "cancel" or "abort" or "arrête" or "arrete" or "stoppe" or "pause" or "sleep" or "standby")
        {
            EmergencyStop("Stopped");
            return;
        }

        // In WakeWordOnly / PushToTalkOnly mode, immediately close mic capture once the command utterance finishes!
        if (_settings.ActivationMode != VoiceActivationMode.Continuous)
        {
            _ = PauseActivatedCaptureOnlyAsync();
        }

        if (lower is "guide mode" or "switch to guide mode" or "mode guide")
        {
            SetMode(AgentMode.Guide);
            if (_settings.ActivationMode != VoiceActivationMode.Continuous) _ = ArmStandbyAsync("Guide mode");
            return;
        }

        if (lower is "act mode" or "switch to act mode" or "mode act" or "control mode")
        {
            SetMode(AgentMode.Act);
            if (_settings.ActivationMode != VoiceActivationMode.Continuous) _ = ArmStandbyAsync("Act mode");
            return;
        }

        if (lower is "clear screen" or "clear overlays" or "clear annotations")
        {
            _overlay.ClearAnnotations();
            if (_settings.ActivationMode != VoiceActivationMode.Continuous) _ = ArmStandbyAsync("Cleared");
            else PublishStatus(_phase, "Cleared");
            return;
        }

        // Deduplicate if our speculative mid-speech Mistral turn ALREADY launched (or just finished) for this exact intent!
        if (_speculativePrompt is not null &&
            (DateTimeOffset.UtcNow - _speculativeStartedUtc).TotalSeconds < 8.0 &&
            IsSpeculativeCoveredByFinal(_speculativePrompt, finalText))
        {
            ActivityLogged?.Invoke($"Speculative mid-speech turn matched final transcript cleanly (0ms wait!).");
            _speculativePrompt = null;
            return;
        }

        _speculativePrompt = null;

        // Ultra-fast <5ms local OS reflex fast-path (zero cloud round-trip!)
        if (_settings.Mode == AgentMode.Act && TryExecuteLocalFastPath(lower))
        {
            return;
        }

        _ = SubmitUserPromptAsync(finalText);
    }

    private void CancelPendingSpeculativeDebounce()
    {
        lock (_stateLock)
        {
            _speculativeDebounceCts?.Cancel();
            _speculativeDebounceCts?.Dispose();
            _speculativeDebounceCts = null;
        }
    }

    private void ScheduleSpeculativeTrigger(string candidateText, int delayMs, bool isLocalReflex)
    {
        CancelPendingSpeculativeDebounce();

        // Don't re-fire if we already launched this exact speculative intent in the current turn
        if (!isLocalReflex &&
            _speculativePrompt is not null &&
            (DateTimeOffset.UtcNow - _speculativeStartedUtc).TotalSeconds < 6.0 &&
            IsSpeculativeCoveredByFinal(_speculativePrompt, candidateText))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _speculativeDebounceCts = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                }

                if (cts.IsCancellationRequested)
                {
                    return;
                }

                // Ensure partial transcript didn't change while waiting
                if (!string.Equals(_liveTranscript.Trim(), candidateText, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (isLocalReflex)
                {
                    string norm = candidateText.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
                    if (TryExecuteLocalFastPath(norm))
                    {
                        _earlyLocalReflexPrompt = candidateText;
                        _earlyLocalReflexAtUtc = DateTimeOffset.UtcNow;
                        ActivityLogged?.Invoke($"Early mid-speech reflex: \"{candidateText}\"");
                    }

                    return;
                }

                // Don't preempt an already-running Mistral turn mid-flight unless user finishes speaking a genuinely new command
                if (_phase is AgentPhase.Thinking or AgentPhase.Acting)
                {
                    return;
                }

                _speculativePrompt = candidateText;
                _speculativeStartedUtc = DateTimeOffset.UtcNow;
                ActivityLogged?.Invoke($"Early mid-speech launch (clear intent): \"{candidateText}\"");
                await SubmitUserPromptAsync(candidateText).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void TryPreAimCursorFromPartialSpeech(string partialText)
    {
        if (!_settings.ShowAgentCursor)
        {
            return;
        }

        UiSnapshot? snap;
        lock (_hotCacheLock)
        {
            snap = _hotSnapshot;
        }

        if (snap is null || snap.Elements.Count == 0)
        {
            return;
        }

        string? targetHint = ExtractTargetNounAfterActionVerb(partialText);
        if (string.IsNullOrWhiteSpace(targetHint) || targetHint.Length < 3)
        {
            return;
        }

        UiElementNode? match = FindBestHotElementForHint(snap, targetHint);
        if (match is null || string.Equals(match.Name, _lastPreAimedElementName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastPreAimedElementName = match.Name;
        int px = Math.Clamp(match.CenterX, _activeMonitor.Left, _activeMonitor.Left + Math.Max(0, _activeMonitor.Width - 1));
        int py = Math.Clamp(match.CenterY, _activeMonitor.Top, _activeMonitor.Top + Math.Max(0, _activeMonitor.Height - 1));
        _overlay.SetAgentCursor(px, py, true);
        _ = _input.MoveMouseAsync(px, py, smoothGlide: false, CancellationToken.None);
    }

    public static bool IsCrystalClearActionableIntent(string partialText, UiSnapshot? hotSnap, out bool highConfidenceImmediate)
    {
        highConfidenceImmediate = false;
        if (string.IsNullOrWhiteSpace(partialText))
        {
            return false;
        }

        string trimmed = partialText.Trim();
        bool hasTerminalPunctuation = trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?');
        string clean = trimmed.TrimEnd('.', '!', '?', ',').Trim();
        if (clean.Length < 7)
        {
            return false;
        }

        string[] words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return false;
        }

        string lastWord = words[^1].ToLowerInvariant();
        if (IsDanglingTrailingWord(lastWord))
        {
            return false;
        }

        // Check if partial explicitly targets a visible button/control on screen right now (e.g. "click Post", "click Pencil", "press Reply")
        string? targetHint = ExtractTargetNounAfterActionVerb(clean);
        if (!string.IsNullOrWhiteSpace(targetHint) && hotSnap is not null && FindBestHotElementForHint(hotSnap, targetHint) is not null)
        {
            highConfidenceImmediate = true;
            return true;
        }

        // Require an explicit clear action verb + at least 3 words (or 4+ words without punctuation) so we NEVER misfire on fragments
        bool startsWithActionVerb = HasLeadingActionIntent(words);
        if (!startsWithActionVerb)
        {
            return false;
        }

        if (hasTerminalPunctuation && words.Length >= 3)
        {
            highConfidenceImmediate = true;
            return true;
        }

        return words.Length >= 4;
    }

    public static bool IsSpeculativeCoveredByFinal(string speculative, string finalText)
    {
        static string[] Tokenize(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s.ToLowerInvariant())
            {
                sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
            }

            return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        string[] specWords = Tokenize(speculative);
        string[] finalWords = Tokenize(finalText);
        if (specWords.Length == 0 || finalWords.Length < specWords.Length)
        {
            return false;
        }

        for (int i = 0; i < specWords.Length; i++)
        {
            if (!string.Equals(specWords[i], finalWords[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (finalWords.Length == specWords.Length)
        {
            return true;
        }

        // Allow up to 2 trailing polite/filler words (e.g. "please", "now", "bro", "man", "thanks")
        int extra = finalWords.Length - specWords.Length;
        if (extra > 2)
        {
            return false;
        }

        for (int i = specWords.Length; i < finalWords.Length; i++)
        {
            if (finalWords[i] is not ("please" or "now" or "bro" or "man" or "thanks" or "thank" or "you" or "bitte" or "ok" or "okay"))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsInstantLocalReflexCommand(string lowerClean)
    {
        if (lowerClean is "scroll down" or "scroll down please" or "scroll up" or "scroll up please"
            or "go back" or "navigate back" or "go forward"
            or "new tab" or "open new tab" or "close tab" or "close this tab" or "reopen tab"
            or "refresh" or "reload" or "reload page"
            or "copy" or "copy that" or "paste" or "paste it"
            or "undo" or "undo that" or "redo" or "redo that"
            or "select all" or "press enter" or "switch window" or "alt tab"
            or "minimize" or "minimize window" or "maximize" or "maximize window" or "restore window"
            or "close window" or "close this window" or "close app"
            or "snap left" or "window left" or "snap right" or "window right"
            or "volume up" or "turn up volume" or "louder"
            or "volume down" or "turn down volume" or "quieter"
            or "mute" or "mute volume" or "unmute"
            or "play" or "pause music" or "play pause" or "resume music"
            or "next track" or "next song" or "skip song"
            or "previous track" or "previous song")
        {
            return true;
        }

        if (lowerClean.StartsWith("open ", StringComparison.Ordinal))
        {
            string app = lowerClean[5..].Trim();
            return FastLaunchApps.Contains(app);
        }

        return false;
    }

    private static bool IsDanglingTrailingWord(string word) =>
        word is "the" or "a" or "an" or "to" or "on" or "in" or "at" or "and" or "or" or "but"
            or "with" or "for" or "of" or "into" or "from" or "that" or "this" or "my" or "your"
            or "our" or "then" or "after" or "before" or "like" or "uh" or "um" or "so" or "if" or "when";

    private static bool HasLeadingActionIntent(string[] words)
    {
        for (int i = 0; i < Math.Min(words.Length, 3); i++)
        {
            string w = words[i].ToLowerInvariant();
            if (w is "click" or "press" or "tap" or "hit" or "open" or "close" or "switch" or "focus"
                or "type" or "write" or "search" or "scroll" or "draw" or "paint" or "delete" or "remove"
                or "like" or "post" or "reply" or "follow" or "save" or "refresh" or "zoom" or "minimize"
                or "maximize" or "select" or "clear" or "go" or "show" or "check")
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractTargetNounAfterActionVerb(string text)
    {
        string[] words = text.TrimEnd('.', '!', '?', ',').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length - 1; i++)
        {
            string w = words[i].ToLowerInvariant();
            if (w is "click" or "press" or "tap" or "hit" or "select" or "open" or "focus")
            {
                int start = i + 1;
                if (start < words.Length && words[start].ToLowerInvariant() is "on" or "the" or "button")
                {
                    start++;
                }

                if (start < words.Length && words[start].ToLowerInvariant() is "the" or "a")
                {
                    start++;
                }

                if (start >= words.Length)
                {
                    return null;
                }

                int take = Math.Min(2, words.Length - start);
                string candidate = string.Join(' ', words, start, take).Trim().TrimEnd('.', '!', '?', ',');
                if (candidate.EndsWith(" button", StringComparison.OrdinalIgnoreCase))
                {
                    candidate = candidate[..^7].Trim();
                }

                return candidate;
            }
        }

        return null;
    }

    private static UiElementNode? FindBestHotElementForHint(UiSnapshot snap, string hint)
    {
        string h = hint.Trim().ToLowerInvariant();
        if (h.Length < 3)
        {
            return null;
        }

        UiElementNode? startsMatch = null;
        foreach (UiElementNode el in snap.Elements)
        {
            string name = el.Name.Trim().ToLowerInvariant();
            if (name == h)
            {
                return el;
            }

            if (startsMatch is null && name.StartsWith(h + " ", StringComparison.Ordinal))
            {
                startsMatch = el;
            }
        }

        return startsMatch;
    }

    private bool TryExecuteLocalFastPath(string normalizedCommand)
    {
        switch (normalizedCommand)
        {
            case "scroll down":
            case "scroll down please":
                _ = ExecuteReflexAsync("Scrolling down", () => _input.ScrollAsync(_activeMonitor.Left + _activeMonitor.Width / 2, _activeMonitor.Top + _activeMonitor.Height / 2, 0, -6, CancellationToken.None));
                return true;

            case "scroll up":
            case "scroll up please":
                _ = ExecuteReflexAsync("Scrolling up", () => _input.ScrollAsync(_activeMonitor.Left + _activeMonitor.Width / 2, _activeMonitor.Top + _activeMonitor.Height / 2, 0, 6, CancellationToken.None));
                return true;

            case "go back":
            case "navigate back":
                _ = ExecuteReflexAsync("Back", () => _input.PressHotkeyAsync(["Alt", "Left"], CancellationToken.None));
                return true;

            case "go forward":
                _ = ExecuteReflexAsync("Forward", () => _input.PressHotkeyAsync(["Alt", "Right"], CancellationToken.None));
                return true;

            case "new tab":
            case "open new tab":
                _ = ExecuteReflexAsync("New tab", () => _input.PressHotkeyAsync(["Ctrl", "T"], CancellationToken.None));
                return true;

            case "close tab":
            case "close this tab":
                _ = ExecuteReflexAsync("Closed tab", () => _input.PressHotkeyAsync(["Ctrl", "W"], CancellationToken.None));
                return true;

            case "reopen tab":
                _ = ExecuteReflexAsync("Reopened tab", () => _input.PressHotkeyAsync(["Ctrl", "Shift", "T"], CancellationToken.None));
                return true;

            case "refresh":
            case "reload":
            case "reload page":
                _ = ExecuteReflexAsync("Refreshing", () => _input.PressHotkeyAsync(["F5"], CancellationToken.None));
                return true;

            case "copy":
            case "copy that":
                _ = ExecuteReflexAsync("Copied", () => _input.PressHotkeyAsync(["Ctrl", "C"], CancellationToken.None));
                return true;

            case "paste":
            case "paste it":
                _ = ExecuteReflexAsync("Pasted", () => _input.PressHotkeyAsync(["Ctrl", "V"], CancellationToken.None));
                return true;

            case "undo":
            case "undo that":
                _ = ExecuteReflexAsync("Undone", () => _input.PressHotkeyAsync(["Ctrl", "Z"], CancellationToken.None));
                return true;

            case "redo":
            case "redo that":
                _ = ExecuteReflexAsync("Redone", () => _input.PressHotkeyAsync(["Ctrl", "Y"], CancellationToken.None));
                return true;

            case "select all":
                _ = ExecuteReflexAsync("Selected all", () => _input.PressHotkeyAsync(["Ctrl", "A"], CancellationToken.None));
                return true;

            case "press enter":
                _ = ExecuteReflexAsync("Enter", () => _input.PressHotkeyAsync(["Enter"], CancellationToken.None));
                return true;

            case "switch window":
            case "alt tab":
                _ = ExecuteReflexAsync("Switching window", () => _input.PressHotkeyAsync(["Alt", "Tab"], CancellationToken.None));
                return true;

            case "minimize":
            case "minimize window":
                _ = ExecuteReflexAsync("Minimized", () => { _input.ControlForegroundWindow("minimize"); return Task.CompletedTask; });
                return true;

            case "maximize":
            case "maximize window":
                _ = ExecuteReflexAsync("Maximized", () => { _input.ControlForegroundWindow("maximize"); return Task.CompletedTask; });
                return true;

            case "restore window":
                _ = ExecuteReflexAsync("Restored", () => { _input.ControlForegroundWindow("restore"); return Task.CompletedTask; });
                return true;

            case "close window":
            case "close this window":
            case "close app":
                _ = ExecuteReflexAsync("Closed window", () => { _input.ControlForegroundWindow("close"); return Task.CompletedTask; });
                return true;

            case "snap left":
            case "window left":
                _ = ExecuteReflexAsync("Snapped left", () => _input.PressHotkeyAsync(["Win", "Left"], CancellationToken.None));
                return true;

            case "snap right":
            case "window right":
                _ = ExecuteReflexAsync("Snapped right", () => _input.PressHotkeyAsync(["Win", "Right"], CancellationToken.None));
                return true;

            case "volume up":
            case "turn up volume":
            case "louder":
                _ = ExecuteReflexAsync("Volume up", () => { _input.SendMediaKey("volume_up"); return Task.CompletedTask; });
                return true;

            case "volume down":
            case "turn down volume":
            case "quieter":
                _ = ExecuteReflexAsync("Volume down", () => { _input.SendMediaKey("volume_down"); return Task.CompletedTask; });
                return true;

            case "mute":
            case "mute volume":
            case "unmute":
                _ = ExecuteReflexAsync("Toggled mute", () => { _input.SendMediaKey("mute"); return Task.CompletedTask; });
                return true;

            case "play":
            case "pause music":
            case "play pause":
            case "resume music":
                _ = ExecuteReflexAsync("Play/Pause", () => { _input.SendMediaKey("play_pause"); return Task.CompletedTask; });
                return true;

            case "next track":
            case "next song":
            case "skip song":
                _ = ExecuteReflexAsync("Next track", () => { _input.SendMediaKey("next"); return Task.CompletedTask; });
                return true;

            case "previous track":
            case "previous song":
                _ = ExecuteReflexAsync("Previous track", () => { _input.SendMediaKey("prev"); return Task.CompletedTask; });
                return true;

            default:
                if (normalizedCommand.StartsWith("open ", StringComparison.Ordinal))
                {
                    string app = normalizedCommand[5..].Trim();
                    if (FastLaunchApps.Contains(app) && _input.TryLaunchAppOrUrl(app))
                    {
                        _ = ExecuteReflexAsync($"Opening {app}", () => Task.CompletedTask);
                        return true;
                    }
                }

                return false;
        }
    }

    private async Task ExecuteReflexAsync(string label, Func<Task> action)
    {
        try
        {
            PublishStatus(AgentPhase.Acting, label);
            await action().ConfigureAwait(false);
            ActivityLogged?.Invoke($"Fast-path (<5ms): {label}");
            if (_settings.ActivationMode == VoiceActivationMode.Continuous)
            {
                TriggerBackgroundPerceptionRefresh();
                SetPhase(_voiceListening ? AgentPhase.Listening : AgentPhase.Idle, label);
            }
            else
            {
                await ArmStandbyAsync(label).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ActivityLogged?.Invoke($"Fast-path error: {ex.Message}");
        }
    }

    private void OnSttError(string error)
    {
        ActivityLogged?.Invoke($"STT: {error}");
        bool isQuota = error.Contains("402", StringComparison.Ordinal) ||
                       error.Contains("2303", StringComparison.Ordinal) ||
                       error.Contains("2314", StringComparison.Ordinal) ||
                       error.Contains("budget", StringComparison.OrdinalIgnoreCase);
        if (isQuota)
        {
            _ = StopVoiceListeningAsync("Stopped — Mistral subscription allowance reached");
            PublishError($"Mistral subscription limit reached during voice stream: {error}", isQuota: true);
        }
    }

    private void OnSttUnexpectedDisconnect()
    {
        if (!_voiceListening || _sttSleeping)
        {
            return;
        }

        if (_settings.ActivationMode != VoiceActivationMode.Continuous)
        {
            ActivityLogged?.Invoke("Voice session ended — returning to standby.");
            _ = ArmStandbyAsync("Voice disconnected — back in standby");
            return;
        }

        ActivityLogged?.Invoke("Voice socket dropped — reconnecting cleanly in background…");
        _ = Task.Run(async () =>
        {
            await Task.Delay(700).ConfigureAwait(false);
            if (_voiceListening && !_sttSleeping && !_sttClient.IsConnected)
            {
                await WakeSttFromSleepAsync().ConfigureAwait(false);
            }
        });
    }

    public static bool ShouldAttachScreenshot(
        bool smartTextFirstEnabled,
        UiSnapshot snapshot,
        string? userPrompt,
        bool forceScreenshot)
    {
        if (!smartTextFirstEnabled || forceScreenshot)
        {
            return true;
        }

        if (!snapshot.IsReadable || snapshot.IsForegroundElevated || !snapshot.HasRichActionableTree())
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ActiveProcessName) &&
            VisualCanvasProcesses.Contains(snapshot.ActiveProcessName.Trim()))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(userPrompt) && VisualPromptRegex().IsMatch(userPrompt))
        {
            return true;
        }

        return false;
    }

    private async Task RunAgentLoopAsync(string userPrompt, int generation, CancellationToken ct)
    {
        string apiKey = _secretStore.LoadApiKey() ?? string.Empty;
        string apiBaseUrl = _settings.ApiBaseUrl;
        bool isLocalProvider = MistralVisionAgentClient.IsLocalEndpoint(apiBaseUrl);

        if (string.IsNullOrWhiteSpace(apiKey) && !isLocalProvider)
        {
            PublishError("Missing API key — open Settings to add it.", isQuota: false);
            return;
        }

        try
        {
            ChatMessagePosted?.Invoke(new ChatMessageItem("user", userPrompt, DateTimeOffset.UtcNow));

            _activeMonitor = ResolveMonitor(_settings.MonitorIndex);
            _overlay.SetActiveMonitor(_activeMonitor);
            SetPhase(AgentPhase.Thinking, "Observing your screen…");

            EnsureSystemMessage(_settings.Mode, _activeMonitor);

            // Reuse <0ms hot-cached frame/UI if fresh (<350ms); skip resending identical image/UI bytes,
            // AND omit full screenshot on rich UIA apps when Smart Text-First Vision is enabled!
            (ScreenFrame? frame, UiSnapshot snapshot, long uiMs, long capMs, bool uiReused) = GetHotOrFreshContext();

            bool attachInitialScreenshot = ShouldAttachScreenshot(_settings.SmartTextFirstVision, snapshot, userPrompt, forceScreenshot: false);
            bool initialImgSent = false;
            byte[]? initialImage = attachInitialScreenshot
                ? SelectImageToSend(frame, zoomedCropJpeg: null, out initialImgSent)
                : null;
            bool initialTextFirstOmitted = !attachInitialScreenshot && frame is not null;
            bool initialUiUnchanged = IsUiUnchanged(snapshot, out ulong initialUiFp);
            CursorOverlayInfo initialCursors = ReadNormalizedCursorInfo(_activeMonitor);
            string observationPrompt = BuildObservationText(
                userPrompt,
                snapshot,
                isInitialUserMessage: true,
                uiUnchanged: initialUiUnchanged,
                screenUnchanged: attachInitialScreenshot && !initialImgSent && frame is not null,
                screenUnavailable: attachInitialScreenshot && frame is null,
                cursorInfo: initialCursors,
                textFirstOmitted: initialTextFirstOmitted);
            _lastSentUiFingerprint = initialUiFp;

            lock (_stateLock)
            {
                ClosePendingToolCallsLocked();
                _history.Add(new MistralMessage(
                    Role: "user",
                    Text: observationPrompt,
                    ImageJpeg: initialImage,
                    ImageCaption: $"Screen ({snapshot.ActiveWindowTitle})"));
                PruneHistoryLocked();
            }

            int maxSteps = _settings.SubscriptionOnlyMode
                ? Math.Clamp(_settings.MaxStepsPerTurn, 1, 24)
                : Math.Clamp(_settings.MaxStepsPerTurn, 1, 40);

            string reasoningEffort = string.IsNullOrWhiteSpace(_settings.ReasoningEffort) ? "low" : _settings.ReasoningEffort;
            long stepUiMs = uiMs;
            long stepCapMs = capMs;
            bool stepUiReused = uiReused;
            bool stepImgSent = initialImgSent;
            string? lastActionSig = null;
            int repeatedActionCount = 0;
            int alertInterruptCount = 0;

            for (int step = 0; step < maxSteps; step++)
            {
                ct.ThrowIfCancellationRequested();

                if (IsLocalMonthlyCapExceeded(out string capMsg))
                {
                    PublishError(capMsg, isQuota: true);
                    return;
                }

                SetPhase(AgentPhase.Thinking, step == 0 ? "Thinking…" : $"Step {step + 1}…");

                List<MistralMessage> snapshotHistory;
                lock (_stateLock)
                {
                    snapshotHistory = new List<MistralMessage>(_history);
                }

                _assistantSpeech = string.Empty;
                Channel<string>? ttsChannel = null;
                CancellationTokenSource? stepTtsCts = null;

                if (_settings.VoiceOutputEnabled && !string.IsNullOrWhiteSpace(apiKey))
                {
                    stepTtsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lock (_stateLock)
                    {
                        _ttsCts?.Cancel();
                        _ttsCts?.Dispose();
                        _ttsCts = stepTtsCts;
                    }

                    ttsChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
                    _ = RunOrderedTtsPumpAsync(apiKey, ttsChannel.Reader, stepTtsCts.Token);
                }

                var streamedSpeechBuffer = new StringBuilder();

                MistralTurnResult turn;
                try
                {
                    turn = await _visionClient.StreamTurnAsync(
                        apiKey,
                        _settings.VisionModel,
                        _settings.Mode,
                        snapshotHistory,
                        onTextDelta: delta =>
                        {
                            streamedSpeechBuffer.Append(delta);
                            _assistantSpeech = streamedSpeechBuffer.ToString();
                            PublishStatus(_phase, _assistantSpeech);
                            ttsChannel?.Writer.TryWrite(delta);
                        },
                        ct,
                        reasoningEffort,
                        apiBaseUrl).ConfigureAwait(false);
                }
                catch (MistralApiException apiEx) when (apiEx.IsRecoverableHistoryError)
                {
                    ActivityLogged?.Invoke($"Auto-healed session history ({apiEx.ErrorCode ?? "history"}) — retrying step cleanly.");
                    List<MistralMessage> healedHistory;
                    lock (_stateLock)
                    {
                        _lastSentFrameHash = 0;
                        _lastSentUiFingerprint = 0;
                        MistralMessage sys = _history[0];
                        MistralMessage latestUser = new("user", BuildObservationText(userPrompt, snapshot, true, uiUnchanged: false, screenUnchanged: false), frame?.JpegBytes);
                        _history.Clear();
                        _history.Add(sys);
                        _history.Add(latestUser);
                        healedHistory = new List<MistralMessage>(_history);
                    }

                    streamedSpeechBuffer.Clear();
                    turn = await _visionClient.StreamTurnAsync(
                        apiKey,
                        _settings.VisionModel,
                        _settings.Mode,
                        healedHistory,
                        onTextDelta: delta =>
                        {
                            streamedSpeechBuffer.Append(delta);
                            _assistantSpeech = streamedSpeechBuffer.ToString();
                            PublishStatus(_phase, _assistantSpeech);
                            ttsChannel?.Writer.TryWrite(delta);
                        },
                        ct,
                        reasoningEffort,
                        apiBaseUrl).ConfigureAwait(false);
                }

                ttsChannel?.Writer.TryComplete();

                if (turn.Usage is not null)
                {
                    RecordTokenUsage(turn.Usage);
                }

                // NEVER append an empty assistant turn into _history (prevents Mistral HTTP 400 code 3240 if thinking hit max_tokens!)
                bool isEmptyAssistantTurn = string.IsNullOrWhiteSpace(turn.AssistantText) && turn.ToolCalls.Count == 0;
                if (isEmptyAssistantTurn)
                {
                    LogStepPerformance(step, stepUiMs, stepUiReused, stepCapMs, stepImgSent, execMs: 0, turn);
                    ActivityLogged?.Invoke("Recovered empty reasoning turn cleanly (prevented HTTP 400 code 3240).");
                    break;
                }

                lock (_stateLock)
                {
                    _history.Add(new MistralMessage(
                        Role: "assistant",
                        Text: turn.AssistantText,
                        ToolCalls: turn.ToolCalls.Count > 0 ? turn.ToolCalls : null));
                }

                if (!string.IsNullOrWhiteSpace(turn.AssistantText))
                {
                    ActivityLogged?.Invoke($"Rasengan: {turn.AssistantText}");
                    if (turn.ToolCalls.Count == 0 || !turn.ToolCalls.Any(static t => t.Kind == ActionKind.Done))
                    {
                        ChatMessagePosted?.Invoke(new ChatMessageItem("assistant", turn.AssistantText, DateTimeOffset.UtcNow));
                    }
                }

                if (turn.ToolCalls.Count == 0)
                {
                    LogStepPerformance(step, stepUiMs, stepUiReused, stepCapMs, stepImgSent, execMs: 0, turn);
                    break;
                }

                var execSw = Stopwatch.StartNew();
                bool completed = false;
                byte[]? zoomedCropJpeg = null;
                string? zoomedCaption = null;
                AgentAction? lastZoomAction = null;
                bool didMutatingAction = false;
                bool didVerifiableMutatingAction = false;
                bool anyVerifiedChange = false;
                bool didNavigationOrEnter = false;
                bool anyActionFailed = false;
                bool forceNextScreenshot = false;
                string? watcherSurpriseMessage = null;

                UiSnapshot batchBaselineSnap = snapshot;
                UiSnapshot liveActionSnap = snapshot;
                ScreenFrame? liveActionFrame = frame;

                for (int actionIdx = 0; actionIdx < turn.ToolCalls.Count; actionIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    AgentAction action = turn.ToolCalls[actionIdx];
                    AgentAction? nextAction = actionIdx + 1 < turn.ToolCalls.Count ? turn.ToolCalls[actionIdx + 1] : null;

                    if (action.Kind == ActionKind.Done)
                    {
                        // Hard Anti-False-Done Gate:
                        // 1. Defer if an earlier action in this batch failed/was blocked/denied.
                        // 2. Defer if the zero-model post-action verifier confirmed ZERO observable screen/UI effect
                        //    after a verifiable mutating action (catches dead clicks, wrong coords, UIPI silent drops!).
                        // 3. Honor batched `done` immediately when all actions succeeded AND verified change (1-turn speed!).
                        if (anyActionFailed)
                        {
                            forceNextScreenshot = true;
                            AppendToolResult(action, new JsonObject
                            {
                                ["ok"] = false,
                                ["deferred"] = true,
                                ["reason"] = "An earlier action in this batch failed or was blocked. Inspect the updated screen before finishing."
                            });
                            continue;
                        }

                        if (_settings.VerifyActionsBeforeDone && didVerifiableMutatingAction && !anyVerifiedChange)
                        {
                            forceNextScreenshot = true;
                            ActivityLogged?.Invoke("Anti-false-done gate: deferred premature done (zero observable screen/UI change).");
                            AppendToolResult(action, new JsonObject
                            {
                                ["ok"] = false,
                                ["deferred"] = true,
                                ["verified_change"] = false,
                                ["reason"] = "Your action had no observable effect on the screen or UI controls. Inspect the fresh screenshot and fix before finishing."
                            });
                            continue;
                        }

                        string summary = !string.IsNullOrWhiteSpace(action.Summary) ? action.Summary! : turn.AssistantText;
                        if (!string.IsNullOrWhiteSpace(summary))
                        {
                            _assistantSpeech = summary;
                            ChatMessagePosted?.Invoke(new ChatMessageItem("assistant", summary, DateTimeOffset.UtcNow));
                            if (string.IsNullOrWhiteSpace(turn.AssistantText) && _settings.VoiceOutputEnabled && !string.IsNullOrWhiteSpace(apiKey))
                            {
                                SpeakStandalone(apiKey, summary, ct);
                            }
                        }

                        AppendToolResult(action, new JsonObject { ["ok"] = true, ["status"] = "completed" });
                        ActivityLogged?.Invoke($"Done: {summary}");
                        completed = true;
                        break;
                    }

                    string actionSig = $"{action.Kind}:{action.MarkId}:{action.X}:{action.Y}:{action.Text}:{string.Join(',', action.Keys ?? Array.Empty<string>())}";
                    if (string.Equals(actionSig, lastActionSig, StringComparison.Ordinal) &&
                        !stepImgSent &&
                        action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick or ActionKind.Move)
                    {
                        repeatedActionCount++;
                        if (repeatedActionCount >= 2)
                        {
                            forceNextScreenshot = true;
                            AppendToolResult(action, new JsonObject
                            {
                                ["ok"] = false,
                                ["reason"] = "Repeated the exact same click with no screen change. Try a different target, keyboard shortcut, or zoom_region."
                            });
                            anyActionFailed = true;
                            continue;
                        }
                    }
                    else
                    {
                        lastActionSig = actionSig;
                        repeatedActionCount = 0;
                    }

                    (JsonObject toolResult, byte[]? cropBytes, string? cropCaption, bool mutated) =
                        await ExecuteSingleActionAsync(action, liveActionSnap, userPrompt, ct).ConfigureAwait(false);

                    if (action.Kind == ActionKind.Look)
                    {
                        forceNextScreenshot = true;
                    }

                    if (toolResult["ok"]?.GetValue<bool>() == false)
                    {
                        anyActionFailed = true;
                        forceNextScreenshot = true;
                    }

                    if (cropBytes is not null)
                    {
                        zoomedCropJpeg = cropBytes;
                        zoomedCaption = cropCaption;
                        lastZoomAction = action;
                    }

                    if (mutated)
                    {
                        didMutatingAction = true;
                        bool isVerifiable = action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick
                            or ActionKind.TypeText or ActionKind.PressHotkey or ActionKind.Drag or ActionKind.DragPath or ActionKind.FocusWindow;
                        if (isVerifiable)
                        {
                            didVerifiableMutatingAction = true;
                        }

                        if (action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.Drag or ActionKind.DragPath or ActionKind.FocusWindow ||
                            (action.Kind == ActionKind.PressHotkey &&
                             action.Keys is not null &&
                             action.Keys.Any(static k => k.Equals("Enter", StringComparison.OrdinalIgnoreCase) || k.Equals("Return", StringComparison.OrdinalIgnoreCase))))
                        {
                            didNavigationOrEnter = true;
                        }

                        // Zero-Model Local Post-Action Verification + Mid-Batch Unexpected Popup/Alert Watcher
                        if (_settings.VerifyActionsBeforeDone || nextAction is not null)
                        {
                            int settleMs = action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.PressHotkey or ActionKind.FocusWindow ? 65 : 40;
                            await Task.Delay(settleMs, ct).ConfigureAwait(false);

                            (UiSnapshot postSnap, ScreenFrame? postFrame, bool verifiedChange) =
                                VerifyPostActionState(liveActionSnap, liveActionFrame, action, toolResult);

                            anyVerifiedChange |= verifiedChange;
                            if (!verifiedChange && isVerifiable)
                            {
                                forceNextScreenshot = true;
                            }

                            string? surprise = PopupAndAlertWatcher.CheckUnexpectedEvent(
                                batchBaselineSnap,
                                postSnap,
                                nextAction,
                                action.Kind,
                                ref alertInterruptCount);

                            liveActionSnap = postSnap;
                            if (postFrame is not null)
                            {
                                liveActionFrame = postFrame;
                            }

                            AppendToolResult(action, toolResult);

                            if (!string.IsNullOrWhiteSpace(surprise))
                            {
                                watcherSurpriseMessage = surprise;
                                forceNextScreenshot = true;
                                ActivityLogged?.Invoke($"Watcher held back remaining batch: {surprise}");

                                // Close all remaining tool calls in this batch with clean aborted responses (preserves strict tool_call_id balance!)
                                for (int j = actionIdx + 1; j < turn.ToolCalls.Count; j++)
                                {
                                    AppendToolResult(turn.ToolCalls[j], new JsonObject
                                    {
                                        ["ok"] = false,
                                        ["aborted_by_watcher"] = true,
                                        ["reason"] = surprise
                                    });
                                }

                                break;
                            }

                            // If window switched legitimately (not a surprise popup), advance baseline for subsequent actions
                            if ((batchBaselineSnap.WindowHandle != nint.Zero && postSnap.WindowHandle != nint.Zero && batchBaselineSnap.WindowHandle != postSnap.WindowHandle) ||
                                !string.Equals(batchBaselineSnap.ActiveWindowTitle, postSnap.ActiveWindowTitle, StringComparison.Ordinal))
                            {
                                batchBaselineSnap = postSnap;
                            }

                            continue;
                        }
                    }

                    AppendToolResult(action, toolResult);
                }

                execSw.Stop();
                LogStepPerformance(step, stepUiMs, stepUiReused, stepCapMs, stepImgSent, execSw.ElapsedMilliseconds, turn);

                if (completed)
                {
                    // Refresh background cache asynchronously ONLY in Continuous mode (never capture post-turn screenshots in WakeWordOnly standby)
                    if (didMutatingAction && _settings.ActivationMode == VoiceActivationMode.Continuous)
                    {
                        TriggerBackgroundPerceptionRefresh();
                    }

                    break;
                }

                // Pure zoom_region (no desktop mutation): append the zoomed crop directly while MistralVisionAgentClient
                // automatically keeps the latest full-screen frame attached alongside it!
                if (zoomedCropJpeg is not null && !didMutatingAction)
                {
                    stepUiMs = 0;
                    stepCapMs = 0;
                    stepUiReused = true;
                    stepImgSent = true;

                    lock (_stateLock)
                    {
                        _history.Add(new MistralMessage(
                            Role: "user",
                            Text: zoomedCaption ?? "Zoomed region crop.",
                            ImageJpeg: zoomedCropJpeg,
                            ImageCaption: "Zoom crop"));
                        PruneHistoryLocked();
                    }

                    continue;
                }

                if (didMutatingAction || forceNextScreenshot)
                {
                    lock (_hotCacheLock)
                    {
                        _hotFrame = null;
                        _hotSnapshot = null;
                    }

                    if (didNavigationOrEnter && watcherSurpriseMessage is null)
                    {
                        await Task.Delay(160, ct).ConfigureAwait(false);
                    }

                    (frame, snapshot, stepUiMs, stepCapMs) = CaptureContextWithTiming(
                        forceKeyframe: forceNextScreenshot,
                        bypassUiCache: true);
                    stepUiReused = false;

                    // If the same turn BOTH mutated the screen AND zoomed, recapture the zoom crop AFTER repaint
                    // so Mistral sees the actual post-action full screen AND post-action zoomed crop!
                    if (lastZoomAction is not null)
                    {
                        int znx = lastZoomAction.X ?? 250;
                        int zny = lastZoomAction.Y ?? 250;
                        int znw = Math.Clamp(lastZoomAction.Width ?? 300, 40, 800);
                        int znh = Math.Clamp(lastZoomAction.Height ?? 300, 40, 800);
                        zoomedCropJpeg = _screen.CaptureCroppedRegion(
                            _activeMonitor.Index,
                            znx,
                            zny,
                            znw,
                            znh,
                            Math.Min(92, _settings.JpegQuality + 12));
                    }
                }
                else
                {
                    stepUiMs = 0;
                    stepCapMs = 0;
                    stepUiReused = true;
                }

                bool attachNextScreenshot = ShouldAttachScreenshot(_settings.SmartTextFirstVision, snapshot, userPrompt, forceNextScreenshot);
                byte[]? nextImage;
                if (attachNextScreenshot)
                {
                    // If forceNextScreenshot was triggered (e.g. Look, failed/unverified click, surprise alert), always send fresh JPEG even if hash matched!
                    if (forceNextScreenshot && frame is { JpegBytes.Length: > 0 })
                    {
                        _lastSentFrameHash = frame.ContentHash;
                        stepImgSent = true;
                        nextImage = frame.JpegBytes;
                    }
                    else
                    {
                        nextImage = SelectImageToSend(frame, zoomedCropJpeg: null, out stepImgSent);
                    }
                }
                else
                {
                    nextImage = null;
                    stepImgSent = false;
                }

                bool nextTextFirstOmitted = !attachNextScreenshot && frame is not null;
                bool nextUiUnchanged = !forceNextScreenshot && IsUiUnchanged(snapshot, out ulong nextUiFp);
                _lastSentUiFingerprint = snapshot.ComputeFingerprint();
                CursorOverlayInfo nextCursors = ReadNormalizedCursorInfo(_activeMonitor);
                string nextCaption = BuildObservationText(
                    null,
                    snapshot,
                    isInitialUserMessage: false,
                    uiUnchanged: nextUiUnchanged,
                    screenUnchanged: attachNextScreenshot && !stepImgSent && frame is not null,
                    screenUnavailable: attachNextScreenshot && frame is null,
                    cursorInfo: nextCursors,
                    textFirstOmitted: nextTextFirstOmitted,
                    watcherAlert: watcherSurpriseMessage);

                lock (_stateLock)
                {
                    _history.Add(new MistralMessage(
                        Role: "user",
                        Text: nextCaption,
                        ImageJpeg: nextImage,
                        ImageCaption: $"Step {step + 1} ({snapshot.ActiveWindowTitle})"));

                    if (zoomedCropJpeg is { Length: > 0 })
                    {
                        _history.Add(new MistralMessage(
                            Role: "user",
                            Text: zoomedCaption ?? "Post-action zoomed region crop.",
                            ImageJpeg: zoomedCropJpeg,
                            ImageCaption: "Zoom crop"));
                    }

                    PruneHistoryLocked();
                }
            }

            if (generation == Volatile.Read(ref _turnGeneration))
            {
                string finalHeadline = string.IsNullOrWhiteSpace(_assistantSpeech) ? "Done" : _assistantSpeech;
                if (_settings.ActivationMode != VoiceActivationMode.Continuous)
                {
                    await ArmStandbyAsync(finalHeadline).ConfigureAwait(false);
                }
                else
                {
                    SetPhase(_voiceListening ? AgentPhase.Listening : AgentPhase.Idle, finalHeadline);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (MistralBillingException billingEx)
        {
            if (generation == Volatile.Read(ref _turnGeneration))
            {
                if (_voiceListening)
                {
                    await StopVoiceListeningAsync("Stopped — Subscription allowance reached").ConfigureAwait(false);
                }

                PublishError(billingEx.UserFriendlyMessage, isQuota: true);
                ActivityLogged?.Invoke($"Billing Guard ({billingEx.ErrorCode ?? "402"}): {billingEx.UserFriendlyMessage}");
            }
        }
        catch (Exception ex)
        {
            if (generation == Volatile.Read(ref _turnGeneration))
            {
                if (_settings.ActivationMode != VoiceActivationMode.Continuous)
                {
                    _isActivatedSession = false;
                    _isPushToTalkActive = false;
                    _voiceListening = false;
                    _audio.StopMicrophone();
                    await _sttClient.DisconnectAsync().ConfigureAwait(false);
                    if (_settings.ActivationMode == VoiceActivationMode.WakeWordOnly && _wakeWordDetector is not null)
                    {
                        _wakeWordDetector.Start(_settings.WakePhrase);
                        _isWakeWordArmed = _wakeWordDetector.IsListening;
                    }
                }

                PublishError($"Error: {ex.Message}", isQuota: false);
                ActivityLogged?.Invoke($"Error: {ex.Message}");
            }
        }
    }

    private (UiSnapshot PostSnap, ScreenFrame? PostFrame, bool VerifiedChange) VerifyPostActionState(
        UiSnapshot preSnap,
        ScreenFrame? preFrame,
        AgentAction action,
        JsonObject toolResult)
    {
        UiSnapshot postSnap = _uia.ScanForegroundWindow(_activeMonitor, maxElements: 80, bypassCache: true);

        bool windowChanged =
            (preSnap.WindowHandle != nint.Zero && postSnap.WindowHandle != nint.Zero && preSnap.WindowHandle != postSnap.WindowHandle) ||
            !string.Equals(preSnap.ActiveWindowTitle, postSnap.ActiveWindowTitle, StringComparison.Ordinal);

        bool uiaChanged = postSnap.ComputeSubstantiveFingerprint() != preSnap.ComputeSubstantiveFingerprint();

        ScreenFrame? postFrame = null;
        bool pixelsChanged = false;
        if (!windowChanged && !uiaChanged)
        {
            int maxDim = _settings.SubscriptionOnlyMode
                ? Math.Min(_settings.CaptureMaxDimension, 1024)
                : _settings.CaptureMaxDimension;
            postFrame = _screen.CaptureFrame(
                _activeMonitor.Index,
                maxDim,
                _settings.JpegQuality,
                forceKeyframe: false,
                visualMarks: postSnap,
                cursorInfo: ReadNormalizedCursorInfo(_activeMonitor));
            // Compare pure desktop RawPixelHash (unpolluted by [MISTRAL] cursor tag movement!) when available,
            // falling back to ContentHash for lightweight synthetic frames.
            ulong prePixelHash = preFrame is not null
                ? (preFrame.RawPixelHash != 0 ? preFrame.RawPixelHash : preFrame.ContentHash)
                : 0UL;
            ulong postPixelHash = postFrame is not null
                ? (postFrame.RawPixelHash != 0 ? postFrame.RawPixelHash : postFrame.ContentHash)
                : 0UL;

            pixelsChanged = prePixelHash != 0 &&
                            postPixelHash != 0 &&
                            postPixelHash != prePixelHash;
        }

        bool verified = windowChanged || uiaChanged || pixelsChanged ||
                        (action.Kind == ActionKind.FocusWindow && toolResult["ok"]?.GetValue<bool>() == true);

        toolResult["verified_change"] = verified;
        if (windowChanged && !string.IsNullOrWhiteSpace(postSnap.ActiveWindowTitle))
        {
            toolResult["active_window"] = postSnap.ActiveWindowTitle;
        }

        if (action.Kind == ActionKind.TypeText &&
            postSnap.FocusedElement is { IsPassword: false, ValuePreview: { Length: > 0 } fieldVal })
        {
            toolResult["field_value"] = fieldVal;
        }

        return (postSnap, postFrame, verified);
    }

    private async Task<(JsonObject Result, byte[]? CropJpeg, string? CropCaption, bool Mutated)> ExecuteSingleActionAsync(
        AgentAction action,
        UiSnapshot snapshot,
        string userPrompt,
        CancellationToken ct)
    {
        (int px, int py, UiElementNode? resolvedElement) = CoordinateMapper.ResolveTarget(
            _activeMonitor,
            snapshot,
            action.MarkId,
            action.X,
            action.Y);

        bool isPointerClickOrType = action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick or ActionKind.TypeText;

        // Tier-2 Sniper Resolution: if no mark_id matched and Mistral supplied `target_text` (e.g. "Post", "Delete", "More"),
        // search the ENTIRE live UIA tree (zero 80-mark cutoff!) and lock onto the exact 1-pixel UI center!
        if (resolvedElement is null && isPointerClickOrType && !string.IsNullOrWhiteSpace(action.TargetText))
        {
            int? nearX = action.X.HasValue && action.Y.HasValue ? px : null;
            int? nearY = action.X.HasValue && action.Y.HasValue ? py : null;
            UiElementNode? textMatch = _uia.FindElementByText(_activeMonitor, action.TargetText!, nearX, nearY);
            if (textMatch is not null)
            {
                px = Math.Clamp(textMatch.CenterX, _activeMonitor.Left, _activeMonitor.Left + Math.Max(0, _activeMonitor.Width - 1));
                py = Math.Clamp(textMatch.CenterY, _activeMonitor.Top, _activeMonitor.Top + Math.Max(0, _activeMonitor.Height - 1));
                resolvedElement = textMatch;
            }
        }

        // Tier-3 Magnetic Snap: if Mistral clicked raw coordinates just outside a tiny icon/button (<=22px miss),
        // snap dead-center onto that tiny clickable control automatically!
        if (resolvedElement is null &&
            action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick &&
            action.X.HasValue && action.Y.HasValue)
        {
            UiElementNode? snapped = _uia.FindNearestSmallControl(_activeMonitor, px, py, maxSnapRadiusPx: 22);
            if (snapped is not null)
            {
                px = Math.Clamp(snapped.CenterX, _activeMonitor.Left, _activeMonitor.Left + Math.Max(0, _activeMonitor.Width - 1));
                py = Math.Clamp(snapped.CenterY, _activeMonitor.Top, _activeMonitor.Top + Math.Max(0, _activeMonitor.Height - 1));
                resolvedElement = snapped;
            }
        }

        (int resolvedNormX, int resolvedNormY) = CoordinateMapper.PhysicalToNormalized(_activeMonitor, px, py);

        RiskAssessment risk = _riskClassifier.Assess(
            action,
            _settings.Mode,
            snapshot,
            resolvedElement,
            _settings.RequireApprovalForRiskyActions,
            userPrompt);

        if (risk.Level == RiskLevel.Blocked)
        {
            if (_settings.Mode == AgentMode.Guide &&
                action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick)
            {
                DrawFallbackHighlight(px, py, resolvedElement, action.Reason ?? "Click here");
            }

            return (
                new JsonObject
                {
                    ["ok"] = false,
                    ["blocked"] = true,
                    ["category"] = risk.Category,
                    ["reason"] = risk.Reason
                },
                null,
                null,
                false);
        }

        // Admin / Elevated Window (UIPI) Guard: never silently send Win32 input into an elevated Administrator window
        // that Windows UIPI will silently drop while claiming ok=true!
        bool requiresWin32Input = action.Kind is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick
            or ActionKind.Drag or ActionKind.DragPath or ActionKind.TypeText or ActionKind.PressHotkey or ActionKind.Scroll;
        if (requiresWin32Input &&
            (snapshot.IsForegroundElevated ||
             (snapshot.WindowHandle != nint.Zero && _input.IsWindowElevated(snapshot.WindowHandle))))
        {
            ActivityLogged?.Invoke($"Blocked input into elevated Admin window '{snapshot.ActiveWindowTitle}' (Windows UIPI).");
            return (
                new JsonObject
                {
                    ["ok"] = false,
                    ["elevated_window"] = true,
                    ["reason"] = $"Foreground window '{snapshot.ActiveWindowTitle}' is running as Administrator (Windows UIPI blocks non-elevated input). Tell the user to click it manually or run Rasengan as Administrator."
                },
                null,
                null,
                false);
        }

        if (risk.Level == RiskLevel.NeedsApproval)
        {
            bool approved = await RequestApprovalAsync(action, risk, resolvedElement, ct).ConfigureAwait(false);
            if (!approved)
            {
                ActivityLogged?.Invoke($"User denied action: {action.Kind} ({risk.Reason})");
                return (
                    new JsonObject
                    {
                        ["ok"] = false,
                        ["denied_by_user"] = true,
                        ["reason"] = "User rejected this risky action. Ask how they would like to proceed."
                    },
                    null,
                    null,
                    false);
            }
        }

        switch (action.Kind)
        {
            case ActionKind.Click:
            case ActionKind.DoubleClick:
            case ActionKind.RightClick:
            {
                bool hasExplicitTarget = resolvedElement is not null ||
                                         action.MarkId.HasValue ||
                                         (action.X.HasValue && action.Y.HasValue);
                if (!hasExplicitTarget)
                {
                    return (
                        new JsonObject
                        {
                            ["ok"] = false,
                            ["reason"] = string.IsNullOrWhiteSpace(action.TargetText)
                                ? "Missing target mark_id, target_text, or (x,y) coordinates in 0..1000 space."
                                : $"Could not find visible UI element matching '{action.TargetText}'. Retry with a #mark_id or normalized (x,y) from the cyan 0..1000 ruler."
                        },
                        null,
                        null,
                        false);
                }

                SetPhase(AgentPhase.Acting, action.Reason ?? $"Clicking {resolvedElement?.Name ?? $"({resolvedNormX},{resolvedNormY})"}");
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(px, py, true);
                _overlay.TriggerClickRipple(px, py, "#00E5FF");

                MouseButtonKind btn = action.Kind == ActionKind.RightClick ? MouseButtonKind.Right : MouseButtonKind.Left;
                int count = action.Kind == ActionKind.DoubleClick ? 2 : 1;
                await _input.ClickAsync(px, py, btn, count, _settings.AnimateCursorGlide, ct).ConfigureAwait(false);

                ActivityLogged?.Invoke($"{action.Kind}: {resolvedElement?.Name ?? $"{px},{py} (norm {resolvedNormX},{resolvedNormY})"}");

                // Return NORMALIZED 0..1000 coordinates (never raw 1920x1080 pixels!) so Mistral's coordinate space is never poisoned!
                var clickRes = new JsonObject
                {
                    ["ok"] = true,
                    ["x"] = resolvedNormX,
                    ["y"] = resolvedNormY
                };
                if (resolvedElement is not null)
                {
                    clickRes["clicked_element"] = resolvedElement.Name;
                }

                return (clickRes, null, null, true);
            }

            case ActionKind.Move:
            {
                if (!action.MarkId.HasValue && (!action.X.HasValue || !action.Y.HasValue))
                {
                    return (
                        new JsonObject { ["ok"] = false, ["reason"] = "Missing target mark_id or (x,y) coordinates." },
                        null,
                        null,
                        false);
                }

                SetPhase(AgentPhase.Acting, action.Reason ?? "Moving cursor");
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(px, py, true);
                await _input.MoveMouseAsync(px, py, _settings.AnimateCursorGlide, ct).ConfigureAwait(false);
                return (new JsonObject { ["ok"] = true, ["x"] = resolvedNormX, ["y"] = resolvedNormY }, null, null, true);
            }

            case ActionKind.Drag:
            {
                int endNormX = action.EndX ?? action.X ?? 500;
                int endNormY = action.EndY ?? action.Y ?? 500;
                (int ex, int ey) = CoordinateMapper.NormalizedToPhysical(_activeMonitor, endNormX, endNormY);
                SetPhase(AgentPhase.Acting, action.Reason ?? "Dragging");
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(px, py, true);
                await _input.DragAsync(px, py, ex, ey, _settings.AnimateCursorGlide, ct).ConfigureAwait(false);
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(ex, ey, true);
                ActivityLogged?.Invoke($"Drag: ({resolvedNormX},{resolvedNormY}) -> ({endNormX},{endNormY})");
                return (new JsonObject { ["ok"] = true, ["from"] = $"{resolvedNormX},{resolvedNormY}", ["to"] = $"{endNormX},{endNormY}" }, null, null, true);
            }

            case ActionKind.DragPath:
            {
                IReadOnlyList<(int X, int Y)>? normPts = action.PathPoints;
                if (normPts is null || normPts.Count < 2)
                {
                    return (
                        new JsonObject { ["ok"] = false, ["reason"] = "drag_path requires at least 2 [x,y] points in 0..1000 space." },
                        null,
                        null,
                        false);
                }

                var physPts = new List<(int X, int Y)>(normPts.Count);
                for (int i = 0; i < normPts.Count; i++)
                {
                    physPts.Add(CoordinateMapper.NormalizedToPhysical(_activeMonitor, normPts[i].X, normPts[i].Y));
                }

                SetPhase(AgentPhase.Acting, action.Reason ?? $"Drawing stroke ({normPts.Count} pts)");
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(physPts[0].X, physPts[0].Y, true);
                await _input.DragPathAsync(physPts, ct).ConfigureAwait(false);
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(physPts[^1].X, physPts[^1].Y, true);
                ActivityLogged?.Invoke($"DragPath: {normPts.Count} pts ({normPts[0].X},{normPts[0].Y}) -> ({normPts[^1].X},{normPts[^1].Y})");
                return (
                    new JsonObject
                    {
                        ["ok"] = true,
                        ["points"] = normPts.Count,
                        ["from"] = $"{normPts[0].X},{normPts[0].Y}",
                        ["to"] = $"{normPts[^1].X},{normPts[^1].Y}"
                    },
                    null,
                    null,
                    true);
            }

            case ActionKind.TypeText:
            {
                if (string.IsNullOrEmpty(action.Text))
                {
                    return (new JsonObject { ["ok"] = false, ["reason"] = "Empty text parameter." }, null, null, false);
                }

                SetPhase(AgentPhase.Acting, action.Reason ?? "Typing text");
                if ((action.MarkId.HasValue || !string.IsNullOrWhiteSpace(action.TargetText)) && resolvedElement is not null)
                {
                    if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(px, py, true);
                    _overlay.TriggerClickRipple(px, py, "#00E5FF");
                    await _input.ClickAsync(px, py, MouseButtonKind.Left, 1, _settings.AnimateCursorGlide, ct)
                        .ConfigureAwait(false);
                    await Task.Delay(24, ct).ConfigureAwait(false);
                }

                await _input.TypeTextAsync(action.Text, ct).ConfigureAwait(false);
                ActivityLogged?.Invoke($"Typed {action.Text.Length} chars.");
                return (new JsonObject { ["ok"] = true }, null, null, true);
            }

            case ActionKind.PressHotkey:
            {
                IReadOnlyList<string> keys = action.Keys ?? Array.Empty<string>();
                if (keys.Count == 0)
                {
                    return (new JsonObject { ["ok"] = false, ["reason"] = "No hotkey keys specified." }, null, null, false);
                }

                string label = string.Join('+', keys);
                SetPhase(AgentPhase.Acting, action.Reason ?? $"Pressing {label}");
                await _input.PressHotkeyAsync(keys, ct).ConfigureAwait(false);
                ActivityLogged?.Invoke($"Hotkey: {label}");
                return (new JsonObject { ["ok"] = true, ["keys"] = label }, null, null, true);
            }

            case ActionKind.Scroll:
            {
                SetPhase(AgentPhase.Acting, action.Reason ?? "Scrolling");
                if (_settings.ShowAgentCursor) _overlay.SetAgentCursor(px, py, true);
                await _input.ScrollAsync(px, py, action.ScrollDeltaX ?? 0, action.ScrollDeltaY ?? -4, ct)
                    .ConfigureAwait(false);
                return (new JsonObject { ["ok"] = true }, null, null, true);
            }

            case ActionKind.FocusWindow:
            {
                string query = action.WindowQuery ?? string.Empty;
                SetPhase(AgentPhase.Acting, $"Focusing {query}");
                bool focused = _input.FocusWindow(query);
                ActivityLogged?.Invoke(focused ? $"Focused window '{query}'." : $"Window '{query}' not found.");
                return (new JsonObject { ["ok"] = focused, ["window_query"] = query }, null, null, focused);
            }

            case ActionKind.ZoomRegion:
            {
                int nx = action.X ?? 250;
                int ny = action.Y ?? 250;
                int nw = Math.Clamp(action.Width ?? 300, 40, 800);
                int nh = Math.Clamp(action.Height ?? 300, 40, 800);
                byte[]? crop = _screen.CaptureCroppedRegion(
                    _activeMonitor.Index,
                    nx,
                    ny,
                    nw,
                    nh,
                    Math.Min(92, _settings.JpegQuality + 12));

                return (
                    new JsonObject { ["ok"] = crop is not null, ["region"] = $"{nx},{ny} {nw}x{nh}" },
                    crop,
                    $"High-resolution zoom of global region X={nx}..{Math.Min(1000, nx + nw)}, Y={ny}..{Math.Min(1000, ny + nh)} (0..1000 space). Read exact global (x,y) click coordinates directly from the cyan ruler labels on this crop.",
                    false);
            }

            case ActionKind.Look:
            {
                ActivityLogged?.Invoke($"Look requested: {action.Reason ?? "visual check"}");
                return (
                    new JsonObject { ["ok"] = true, ["screenshot_requested"] = true },
                    null,
                    null,
                    false);
            }

            case ActionKind.Annotate:
            {
                OverlayAnnotation annotation = BuildOverlayAnnotation(action, resolvedElement);
                _overlay.AddOrUpdateAnnotation(annotation);
                ActivityLogged?.Invoke($"Overlay {annotation.Kind}: {annotation.Label ?? "Highlight"}");
                return (new JsonObject { ["ok"] = true, ["annotation_id"] = annotation.Id }, null, null, false);
            }

            case ActionKind.ClearAnnotations:
            {
                _overlay.ClearAnnotations();
                return (new JsonObject { ["ok"] = true }, null, null, false);
            }

            case ActionKind.Wait:
            {
                int ms = Math.Clamp(action.DurationMs ?? 500, 100, 4000);
                SetPhase(AgentPhase.Thinking, action.Reason ?? $"Waiting {ms} ms…");
                await Task.Delay(ms, ct).ConfigureAwait(false);
                return (new JsonObject { ["ok"] = true, ["waited_ms"] = ms }, null, null, false);
            }

            default:
                return (new JsonObject { ["ok"] = false, ["error"] = "Unsupported action" }, null, null, false);
        }
    }

    private OverlayAnnotation BuildOverlayAnnotation(AgentAction action, UiElementNode? element)
    {
        AnnotationKind kind = action.AnnotationKind ?? AnnotationKind.Box;
        int x, y, w, h;

        if (element is not null)
        {
            x = element.Left - 4;
            y = element.Top - 4;
            w = Math.Max(24, element.Width + 8);
            h = Math.Max(24, element.Height + 8);
        }
        else
        {
            (x, y, w, h) = CoordinateMapper.NormalizedBoxToPhysical(
                _activeMonitor,
                action.X ?? 450,
                action.Y ?? 450,
                action.Width ?? 120,
                action.Height ?? 60);
        }

        int? targetX = null;
        int? targetY = null;
        if (action.EndX.HasValue && action.EndY.HasValue)
        {
            (int tx, int ty) = CoordinateMapper.NormalizedToPhysical(_activeMonitor, action.EndX.Value, action.EndY.Value);
            targetX = tx;
            targetY = ty;
        }
        else if (kind == AnnotationKind.Arrow && element is not null)
        {
            targetX = element.CenterX;
            targetY = element.CenterY;
            x = Math.Max(_activeMonitor.Left + 40, element.CenterX - 110);
            y = Math.Max(_activeMonitor.Top + 40, element.CenterY - 90);
        }

        return new OverlayAnnotation(
            Id: action.ToolCallId,
            Kind: kind,
            X: x,
            Y: y,
            Width: w,
            Height: h,
            TargetX: targetX,
            TargetY: targetY,
            Label: action.Label ?? action.Reason,
            BadgeNumber: action.BadgeNumber,
            AccentHex: string.IsNullOrWhiteSpace(action.AccentHex) ? "#FF7000" : action.AccentHex!,
            ExpiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(25));
    }

    private void DrawFallbackHighlight(int px, int py, UiElementNode? element, string label)
    {
        var ann = element is not null
            ? new OverlayAnnotation(
                $"guide_{Guid.NewGuid():N}",
                AnnotationKind.Box,
                element.Left - 4,
                element.Top - 4,
                Math.Max(28, element.Width + 8),
                Math.Max(28, element.Height + 8),
                Label: label,
                AccentHex: "#FF7000",
                ExpiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(20))
            : new OverlayAnnotation(
                $"guide_{Guid.NewGuid():N}",
                AnnotationKind.Arrow,
                Math.Max(_activeMonitor.Left + 30, px - 90),
                Math.Max(_activeMonitor.Top + 30, py - 80),
                40,
                40,
                TargetX: px,
                TargetY: py,
                Label: label,
                AccentHex: "#FF7000",
                ExpiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(20));

        _overlay.AddOrUpdateAnnotation(ann);
    }

    private async Task<bool> RequestApprovalAsync(
        AgentAction action,
        RiskAssessment risk,
        UiElementNode? resolvedElement,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string targetDesc = resolvedElement?.Name
                            ?? action.Text
                            ?? (action.Keys is { Count: > 0 } ? string.Join('+', action.Keys) : action.Reason)
                            ?? action.Kind.ToString();

        var req = new ApprovalRequest(
            RequestId: Guid.NewGuid().ToString("N")[..8],
            Action: action,
            Risk: risk,
            TargetDescription: targetDesc,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        lock (_stateLock)
        {
            _pendingApproval = req;
            _pendingApprovalTcs = tcs;
        }

        SetPhase(AgentPhase.AwaitingApproval, $"Approval required: {risk.Reason}");
        ApprovalChanged?.Invoke(req);

        string? apiKey = _secretStore.LoadApiKey();
        if (_settings.VoiceOutputEnabled && !string.IsNullOrWhiteSpace(apiKey))
        {
            SpeakStandalone(apiKey, $"Should I proceed? {risk.Reason}", ct);
        }

        // Temporarily open mic capture for voice Yes/No confirmation if paused in wake-word mode
        bool openedApprovalMic = false;
        if (!_voiceListening && !string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                string sttModel = VoxtralRealtimeSttClient.NormalizeSttModelId(_settings.SttModel);
                await _sttClient.ConnectAsync(apiKey, sttModel, _settings.TargetStreamingDelayMs, ct).ConfigureAwait(false);
                _audio.StartMicrophone();
                _voiceListening = true;
                openedApprovalMic = true;
            }
            catch
            {
            }
        }

        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            if (openedApprovalMic && _settings.ActivationMode != VoiceActivationMode.Continuous)
            {
                await PauseActivatedCaptureOnlyAsync().ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (_pendingApproval?.RequestId == req.RequestId)
                {
                    _pendingApproval = null;
                    _pendingApprovalTcs = null;
                }
            }

            ApprovalChanged?.Invoke(null);
        }
    }

    private byte[]? SelectImageToSend(ScreenFrame? frame, byte[]? zoomedCropJpeg, out bool sentImage)
    {
        if (zoomedCropJpeg is { Length: > 0 })
        {
            sentImage = true;
            return zoomedCropJpeg;
        }

        if (frame is null || frame.JpegBytes.Length == 0)
        {
            sentImage = false;
            return null;
        }

        // Skip redundant full-screen image uploads when perceptual hash matches the last frame already sent!
        if (frame.ContentHash != 0 && frame.ContentHash == _lastSentFrameHash)
        {
            sentImage = false;
            return null;
        }

        _lastSentFrameHash = frame.ContentHash;
        sentImage = true;
        return frame.JpegBytes;
    }

    private bool IsUiUnchanged(UiSnapshot snapshot, out ulong fingerprint)
    {
        fingerprint = snapshot.ComputeFingerprint();
        return fingerprint != 0 && fingerprint == _lastSentUiFingerprint;
    }

    private void LogStepPerformance(
        int step,
        long uiMs,
        bool uiReused,
        long capMs,
        bool imgSent,
        long execMs,
        MistralTurnResult turn)
    {
        TurnTimingMetrics? tm = turn.Timing;
        string netPart = tm is not null
            ? $"payload={tm.PayloadBytes / 1024.0:F1}KB img={tm.ImageBytes / 1024.0:F1}KB uploadHdr={tm.UploadAndHeadersMs}ms ttft={tm.TtftMs}ms firstVis={tm.FirstVisibleMs}ms stream={tm.TotalStreamMs}ms"
            : "net=n/a";
        string tokPart = turn.Usage is not null
            ? $"tok={turn.Usage.TotalTokens}(in={turn.Usage.PromptTokens},cached={turn.Usage.CachedTokens},out={turn.Usage.CompletionTokens})"
            : "tok=n/a";

        ActivityLogged?.Invoke(
            $"[PERF] step={step} model={_settings.VisionModel} ui={uiMs}ms(reuse={uiReused}) cap={capMs}ms(imgSent={imgSent}) {netPart} exec={execMs}ms {tokPart}");
    }

    private (ScreenFrame? Frame, UiSnapshot Snapshot, long UiMs, long CapMs, bool UiReused) GetHotOrFreshContext()
    {
        lock (_hotCacheLock)
        {
            if (_hotFrame is not null &&
                _hotSnapshot is not null &&
                (DateTimeOffset.UtcNow - _hotCapturedAtUtc).TotalMilliseconds <= 350)
            {
                return (_hotFrame, _hotSnapshot, 0, 0, true);
            }
        }

        (ScreenFrame? f, UiSnapshot s, long uMs, long cMs) = CaptureContextWithTiming(forceKeyframe: false);
        return (f, s, uMs, cMs, false);
    }

    private void TriggerBackgroundPerceptionRefresh()
    {
        // Strict pre-trigger privacy gate: NEVER capture or cache screenshots before explicit activation!
        if (!_isActivatedSession && _settings.ActivationMode != VoiceActivationMode.Continuous)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _hotRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _ = CaptureContextWithTiming(forceKeyframe: false);
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _hotRefreshInFlight, 0);
            }
        });
    }

    private (ScreenFrame? Frame, UiSnapshot Snapshot, long UiMs, long CapMs) CaptureContextWithTiming(
        bool forceKeyframe,
        bool bypassUiCache = false)
    {
        int maxDim = _settings.SubscriptionOnlyMode
            ? Math.Min(_settings.CaptureMaxDimension, 1024)
            : _settings.CaptureMaxDimension;

        var uiSw = Stopwatch.StartNew();
        UiSnapshot snapshot = _uia.ScanForegroundWindow(
            _activeMonitor,
            maxElements: 80,
            bypassCache: bypassUiCache || forceKeyframe);
        uiSw.Stop();

        var capSw = Stopwatch.StartNew();
        CursorOverlayInfo cursorInfo = ReadNormalizedCursorInfo(_activeMonitor);
        ScreenFrame? frame = _screen.CaptureFrame(
            _activeMonitor.Index,
            maxDim,
            _settings.JpegQuality,
            forceKeyframe,
            visualMarks: snapshot,
            cursorInfo: cursorInfo);
        capSw.Stop();

        lock (_hotCacheLock)
        {
            _hotFrame = frame;
            _hotSnapshot = snapshot;
            _hotCapturedAtUtc = DateTimeOffset.UtcNow;
        }

        return (frame, snapshot, uiSw.ElapsedMilliseconds, capSw.ElapsedMilliseconds);
    }

    private CursorOverlayInfo ReadNormalizedCursorInfo(MonitorBounds monitor)
    {
        int? mx = null, my = null, ux = null, uy = null;

        (int X, int Y)? agentPos = _input.GetAgentCursorPosition();
        if (agentPos.HasValue && IsPointOnMonitor(monitor, agentPos.Value.X, agentPos.Value.Y))
        {
            (mx, my) = CoordinateMapper.PhysicalToNormalized(monitor, agentPos.Value.X, agentPos.Value.Y);
        }

        (int X, int Y)? userPos = _input.GetUserCursorPosition();
        if (userPos.HasValue && IsPointOnMonitor(monitor, userPos.Value.X, userPos.Value.Y))
        {
            (ux, uy) = CoordinateMapper.PhysicalToNormalized(monitor, userPos.Value.X, userPos.Value.Y);
        }

        return new CursorOverlayInfo(mx, my, ux, uy);
    }

    private static bool IsPointOnMonitor(MonitorBounds m, int px, int py) =>
        px >= m.Left && px < m.Left + m.Width && py >= m.Top && py < m.Top + m.Height;

    private static string BuildObservationText(
        string? userPrompt,
        UiSnapshot snapshot,
        bool isInitialUserMessage,
        bool uiUnchanged,
        bool screenUnchanged,
        bool screenUnavailable = false,
        CursorOverlayInfo? cursorInfo = null,
        bool textFirstOmitted = false,
        string? watcherAlert = null)
    {
        var sb = new StringBuilder(640);
        if (!string.IsNullOrWhiteSpace(userPrompt))
        {
            sb.Append("User: ").AppendLine(userPrompt);
        }
        else if (!isInitialUserMessage)
        {
            sb.AppendLine(screenUnchanged ? "Post-action (screen unchanged)." : "Post-action frame.");
        }

        if (!string.IsNullOrWhiteSpace(watcherAlert))
        {
            sb.Append("[WATCHER ALERT] ").AppendLine(watcherAlert);
        }

        if (cursorInfo is not null &&
            (cursorInfo.MistralNormX.HasValue || cursorInfo.UserNormX.HasValue))
        {
            string mStr = cursorInfo.MistralNormX.HasValue ? $"({cursorInfo.MistralNormX},{cursorInfo.MistralNormY})" : "off-monitor";
            string uStr = cursorInfo.UserNormX.HasValue ? $"({cursorInfo.UserNormX},{cursorInfo.UserNormY})" : "off-monitor";
            sb.Append("Cursors (0..1000): MISTRAL=").Append(mStr).Append(" | USER=").AppendLine(uStr);
        }

        if (textFirstOmitted)
        {
            sb.AppendLine("[Text-first UIA mode — screenshot omitted for speed; call look() if you need visual pixels]");
        }
        else if (screenUnavailable)
        {
            sb.AppendLine("[Screen capture temporarily unavailable — do not guess blind coordinates]");
        }
        else if (screenUnchanged && isInitialUserMessage)
        {
            sb.AppendLine("[Screen unchanged since last frame]");
        }

        if (snapshot.IsForegroundElevated)
        {
            sb.AppendLine("[ELEVATED ADMIN WINDOW — standard Win32 input is blocked by Windows UIPI]");
        }

        if (!snapshot.IsReadable)
        {
            sb.AppendLine("[UI tree unavailable or timed out — use screenshot + cyan 0..1000 grid]");
        }

        if (snapshot.VisibleAlerts is { Count: > 0 })
        {
            sb.Append("Visible alerts: ").AppendLine(string.Join(" | ", snapshot.VisibleAlerts.Take(4)));
        }

        if (uiUnchanged)
        {
            sb.Append("Win: \"").Append(snapshot.ActiveWindowTitle).AppendLine("\" (UI unchanged; same #marks)");
            return sb.ToString();
        }

        sb.Append("Win: \"").Append(snapshot.ActiveWindowTitle).Append("\" (").Append(snapshot.ActiveProcessName).AppendLine(")");
        if (snapshot.Elements.Count > 0)
        {
            sb.AppendLine("Marks:");
            int count = Math.Min(snapshot.Elements.Count, 80);
            for (int i = 0; i < count; i++)
            {
                UiElementNode el = snapshot.Elements[i];
                string safeName = el.Name.Replace('\n', ' ').Replace('\r', ' ');
                if (safeName.Length > 36) safeName = string.Concat(safeName.AsSpan(0, 35), "…");
                sb.Append('#').Append(el.MarkId).Append(' ')
                  .Append(el.ControlType).Append(" \"").Append(safeName).Append('"');
                if (el.IsPassword)
                {
                    sb.Append(" [PWD]");
                }
                else if (!string.IsNullOrWhiteSpace(el.ValuePreview))
                {
                    string val = el.ValuePreview.Replace('\n', ' ').Replace('\r', ' ');
                    if (val.Length > 40) val = string.Concat(val.AsSpan(0, 39), "…");
                    sb.Append(" val=\"").Append(val).Append('"');
                }

                if (!string.IsNullOrWhiteSpace(el.State))
                {
                    sb.Append(" [").Append(el.State).Append(']');
                }

                if (el.IsFocused)
                {
                    sb.Append(" [FOCUSED]");
                }

                if (!string.IsNullOrWhiteSpace(el.ContextLabel))
                {
                    sb.Append(" [near: ").Append(el.ContextLabel).Append(']');
                }

                sb.Append(' ').Append(el.NormalizedX).Append(',').Append(el.NormalizedY).AppendLine();
            }
        }
        else
        {
            sb.AppendLine("Marks: none (use cyan 0..1000 grid).");
        }

        return sb.ToString();
    }

    private void EnsureSystemMessage(AgentMode mode, MonitorBounds monitor)
    {
        string prompt = MistralToolSchemas.BuildSystemPrompt(mode, monitor);
        lock (_stateLock)
        {
            if (_history.Count == 0)
            {
                _history.Add(new MistralMessage("system", prompt));
            }
            else
            {
                _history[0] = new MistralMessage("system", prompt);
            }
        }
    }

    private void AppendToolResult(AgentAction action, JsonObject result)
    {
        lock (_stateLock)
        {
            _history.Add(new MistralMessage(
                Role: "tool",
                Text: result.ToJsonString(),
                ToolCallId: action.ToolCallId,
                ToolName: MistralVisionAgentClient.ToolNameForKind(action.Kind)));
        }
    }

    private void ClosePendingToolCallsLocked()
    {
        if (_history.Count == 0)
        {
            return;
        }

        List<MistralMessage> balanced = MistralVisionAgentClient.EnsureBalancedToolHistory(_history);
        if (balanced.Count != _history.Count)
        {
            _history.Clear();
            _history.AddRange(balanced);
        }
    }

    private void PruneHistoryLocked()
    {
        const int maxMessages = 32;
        if (_history.Count <= maxMessages)
        {
            return;
        }

        int cutIndex = _history.Count - (maxMessages - 1);
        while (cutIndex < _history.Count - 4 && _history[cutIndex].Role != "user")
        {
            cutIndex++;
        }

        if (cutIndex > 1 && cutIndex < _history.Count)
        {
            _history.RemoveRange(1, cutIndex - 1);
        }
    }

    private async Task PrewarmConnectionsAsync(string apiKey)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            _ = _visionClient.VerifyConnectionAsync(apiKey, _settings.VisionModel, cts.Token, _settings.ApiBaseUrl);
            if (_settings.VoiceOutputEnabled && !string.IsNullOrWhiteSpace(apiKey))
            {
                await PrewarmNextTtsSessionAsync(apiKey).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private async Task PrewarmNextTtsSessionAsync(string apiKey)
    {
        if (!_settings.VoiceOutputEnabled || string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        try
        {
            var cts = new CancellationTokenSource();
            IVoxtralTtsStreamSession session = await _ttsClient.OpenStreamSessionAsync(
                apiKey,
                _settings.TtsModel,
                _settings.VoiceId,
                pcm => _audio.EnqueuePlaybackPcm24k(pcm.Span),
                cts.Token).ConfigureAwait(false);

            IVoxtralTtsStreamSession? previous = null;
            CancellationTokenSource? prevCts = null;
            lock (_stateLock)
            {
                previous = _prewarmedTtsSession;
                prevCts = _prewarmedTtsCts;
                _prewarmedTtsSession = session;
                _prewarmedTtsVoice = _settings.VoiceId;
                _prewarmedTtsCts = cts;
            }

            if (previous is not null)
            {
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            prevCts?.Dispose();
        }
        catch
        {
        }
    }

    private IVoxtralTtsStreamSession? TakePrewarmedTtsSession(string voiceId)
    {
        lock (_stateLock)
        {
            if (_prewarmedTtsSession is not null &&
                string.Equals(_prewarmedTtsVoice, voiceId, StringComparison.OrdinalIgnoreCase))
            {
                IVoxtralTtsStreamSession session = _prewarmedTtsSession;
                _prewarmedTtsSession = null;
                _prewarmedTtsVoice = null;
                _prewarmedTtsCts = null;
                return session;
            }
        }

        return null;
    }

    private async Task RunOrderedTtsPumpAsync(
        string apiKey,
        ChannelReader<string> reader,
        CancellationToken ct)
    {
        IVoxtralTtsStreamSession? session = null;
        try
        {
            await foreach (string delta in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (string.IsNullOrEmpty(delta))
                {
                    continue;
                }

                RecordVoiceOutputChars(delta.Length);

                if (session is null)
                {
                    session = TakePrewarmedTtsSession(_settings.VoiceId)
                              ?? await _ttsClient.OpenStreamSessionAsync(
                                  apiKey,
                                  _settings.TtsModel,
                                  _settings.VoiceId,
                                  pcm => _audio.EnqueuePlaybackPcm24k(pcm.Span),
                                  ct).ConfigureAwait(false);
                }

                await session.AppendTextAsync(delta, ct).ConfigureAwait(false);
            }

            if (session is not null)
            {
                await session.FlushAsync(ct).ConfigureAwait(false);
                await session.CompleteAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            if (!ct.IsCancellationRequested && _voiceListening && _settings.ActivationMode == VoiceActivationMode.Continuous)
            {
                _ = PrewarmNextTtsSessionAsync(apiKey);
            }
        }
    }

    private void SpeakStandalone(string apiKey, string text, CancellationToken ct)
    {
        RecordVoiceOutputChars(text.Length);

        CancellationTokenSource ttsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_stateLock)
        {
            _ttsCts?.Cancel();
            _ttsCts?.Dispose();
            _ttsCts = ttsCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _ttsClient.SpeakAsync(
                    apiKey,
                    _settings.TtsModel,
                    _settings.VoiceId,
                    text,
                    pcm => _audio.EnqueuePlaybackPcm24k(pcm.Span),
                    ttsCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        });
    }

    private bool IsLocalMonthlyCapExceeded(out string message)
    {
        if (!_settings.SubscriptionOnlyMode || _settings.LocalMonthlyTokenCap <= 0)
        {
            message = string.Empty;
            return false;
        }

        UsageSnapshot snap;
        lock (_stateLock)
        {
            _usage = NormalizeUsageRollover(_usage);
            snap = _usage.Clone();
        }

        if (snap.MonthlyTotalTokens >= _settings.LocalMonthlyTokenCap)
        {
            message = $"Local Subscription-Only cap reached ({snap.MonthlyTotalTokens:N0} / {_settings.LocalMonthlyTokenCap:N0} tokens this month). Adjust cap in Settings if needed.";
            return true;
        }

        message = string.Empty;
        return false;
    }

    private void RecordTokenUsage(TokenUsage usage)
    {
        UsageSnapshot snapshot;
        lock (_stateLock)
        {
            _usage = NormalizeUsageRollover(_usage);
            _usage.MonthlyPromptTokens += usage.PromptTokens;
            _usage.MonthlyCompletionTokens += usage.CompletionTokens;
            _usage.MonthlyTotalTokens += usage.TotalTokens;
            _usage.DailyTotalTokens += usage.TotalTokens;
            _usage.MonthlyApiCalls++;
            _usage.LastUpdatedUtc = DateTimeOffset.UtcNow;
            _usageStore?.Save(_usage);
            snapshot = _usage.Clone();
        }

        UsageChanged?.Invoke(snapshot);
    }

    private void RecordVoiceInputSeconds(double seconds)
    {
        UsageSnapshot? snapshot = null;
        lock (_stateLock)
        {
            _usage = NormalizeUsageRollover(_usage);
            _usage.MonthlyVoiceInputSeconds += seconds;
            _usage.LastUpdatedUtc = DateTimeOffset.UtcNow;

            if ((DateTimeOffset.UtcNow - _lastUsagePersistUtc).TotalSeconds >= 5)
            {
                _lastUsagePersistUtc = DateTimeOffset.UtcNow;
                _usageStore?.Save(_usage);
                snapshot = _usage.Clone();
            }
        }

        if (snapshot is not null)
        {
            UsageChanged?.Invoke(snapshot);
        }
    }

    private void RecordVoiceOutputChars(int chars)
    {
        UsageSnapshot snapshot;
        lock (_stateLock)
        {
            _usage = NormalizeUsageRollover(_usage);
            _usage.MonthlyVoiceOutputChars += chars;
            _usage.LastUpdatedUtc = DateTimeOffset.UtcNow;
            _usageStore?.Save(_usage);
            snapshot = _usage.Clone();
        }

        UsageChanged?.Invoke(snapshot);
    }

    private static UsageSnapshot NormalizeUsageRollover(UsageSnapshot usage)
    {
        string nowMonth = DateTime.UtcNow.ToString("yyyy-MM");
        string nowDay = DateTime.UtcNow.ToString("yyyy-MM-dd");

        if (!string.Equals(usage.MonthKey, nowMonth, StringComparison.Ordinal))
        {
            return new UsageSnapshot { MonthKey = nowMonth, DayKey = nowDay };
        }

        if (!string.Equals(usage.DayKey, nowDay, StringComparison.Ordinal))
        {
            usage.DayKey = nowDay;
            usage.DailyTotalTokens = 0;
        }

        return usage;
    }

    private int BeginNewTurnCancellation()
    {
        CancelActiveTurnAndAudio();
        lock (_stateLock)
        {
            _activeTurnCts = new CancellationTokenSource();
            return Interlocked.Increment(ref _turnGeneration);
        }
    }

    private void InterruptSpeechOutputOnly()
    {
        _audio.FlushPlaybackImmediately();
        lock (_stateLock)
        {
            _ttsCts?.Cancel();
            _ttsCts?.Dispose();
            _ttsCts = null;
        }
    }

    /// <summary>
    /// Immediately halts any in-flight Mistral thinking, click, drag, or typing the moment the user speaks,
    /// while keeping the microphone actively listening for what the user is saying right now.
    /// </summary>
    private void InterruptActiveActionForUserSpeech(string reason)
    {
        Interlocked.Increment(ref _turnGeneration);
        _speculativePrompt = null;
        CancelActiveTurnAndAudio();
        ActivityLogged?.Invoke($"Action interrupted immediately ({reason}).");
        SetPhase(_voiceListening ? AgentPhase.Listening : AgentPhase.Idle, string.Empty);
    }

    private void CancelActiveTurnAndAudio()
    {
        InterruptSpeechOutputOnly();
        TaskCompletionSource<bool>? pendingApproval;
        lock (_stateLock)
        {
            _activeTurnCts?.Cancel();
            _activeTurnCts?.Dispose();
            _activeTurnCts = null;
            pendingApproval = _pendingApprovalTcs;
            _pendingApprovalTcs = null;
            _pendingApproval = null;
            ClosePendingToolCallsLocked();
        }

        ApprovalChanged?.Invoke(null);
        pendingApproval?.TrySetCanceled();
    }

    private void SetPhase(AgentPhase phase, string headline)
    {
        _phase = phase;
        _overlay.SetAuraState(phase, _settings.Mode, _settings.ShowScreenAura);
        PublishStatus(phase, headline);
    }

    private void PublishError(string message, bool isQuota)
    {
        _phase = AgentPhase.Error;
        _overlay.SetAuraState(_phase, _settings.Mode, _settings.ShowScreenAura);
        ChatMessagePosted?.Invoke(new ChatMessageItem("error", message, DateTimeOffset.UtcNow));
        StatusChanged?.Invoke(new AgentStatusUpdate(
            Phase: AgentPhase.Error,
            Mode: _settings.Mode,
            Headline: message,
            LiveTranscript: _liveTranscript,
            AssistantSpeech: _assistantSpeech,
            IsVoiceListening: _voiceListening,
            IsSpeaking: _audio.IsPlayingAudio,
            ErrorBanner: message,
            IsSubscriptionQuotaError: isQuota,
            IsWakeWordArmed: _isWakeWordArmed,
            IsPushToTalkActive: _isPushToTalkActive));
    }

    private void PublishStatus(AgentPhase phase, string headline)
    {
        StatusChanged?.Invoke(new AgentStatusUpdate(
            Phase: phase,
            Mode: _settings.Mode,
            Headline: headline,
            LiveTranscript: _liveTranscript,
            AssistantSpeech: _assistantSpeech,
            IsVoiceListening: _voiceListening,
            IsSpeaking: _audio.IsPlayingAudio,
            IsWakeWordArmed: _isWakeWordArmed,
            IsPushToTalkActive: _isPushToTalkActive));
    }

    private MonitorBounds ResolveMonitor(int requestedIndex)
    {
        IReadOnlyList<MonitorBounds> monitors = _screen.GetMonitors();
        if (monitors.Count == 0)
        {
            return new MonitorBounds(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true);
        }

        if (requestedIndex >= 0 && requestedIndex < monitors.Count)
        {
            return monitors[requestedIndex];
        }

        return monitors.FirstOrDefault(static m => m.IsPrimary) ?? monitors[0];
    }

    public static bool TryParseApprovalReply(string text, out bool approved)
    {
        string norm = text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?', ',');

        if (norm is "yes" or "yeah" or "yep" or "yup" or "sure" or "approve" or "approved"
            or "i approve" or "go ahead" or "go for it" or "do it" or "confirm" or "confirmed"
            or "ok" or "okay" or "yes please" or "yeah do it" or "yes go ahead" or "proceed"
            or "oui" or "vas-y" or "valide" or "confirme" or "j'approuve" or "ja" or "mach es"
            || norm.StartsWith("yes ", StringComparison.Ordinal)
            || norm.StartsWith("yeah ", StringComparison.Ordinal)
            || norm.StartsWith("i approve", StringComparison.Ordinal)
            || norm.StartsWith("go ahead", StringComparison.Ordinal))
        {
            approved = true;
            return true;
        }

        if (norm is "no" or "nope" or "nah" or "deny" or "denied" or "i deny" or "reject"
            or "cancel" or "stop" or "don't" or "do not" or "no thanks" or "don't do it"
            or "non" or "annule" or "refuse" or "nein" or "nicht"
            || norm.StartsWith("no ", StringComparison.Ordinal)
            || norm.StartsWith("don't ", StringComparison.Ordinal)
            || norm.StartsWith("cancel ", StringComparison.Ordinal))
        {
            approved = false;
            return true;
        }

        approved = false;
        return false;
    }

    private async Task DisposePrewarmedTtsAsync()
    {
        IVoxtralTtsStreamSession? prewarmed;
        CancellationTokenSource? prewarmedCts;
        lock (_stateLock)
        {
            prewarmed = _prewarmedTtsSession;
            prewarmedCts = _prewarmedTtsCts;
            _prewarmedTtsSession = null;
            _prewarmedTtsCts = null;
        }

        if (prewarmed is not null)
        {
            await prewarmed.DisposeAsync().ConfigureAwait(false);
        }

        prewarmedCts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        CancelActivationTimeout();
        CancelPendingSpeculativeDebounce();
        CancelActiveTurnAndAudio();
        _audio.MicrophoneAudioReady -= OnMicrophoneAudioReady;
        _audio.PlaybackLevelChanged -= OnPlaybackLevelChanged;
        _sttClient.SpeechStarted -= OnSttSpeechStarted;
        _sttClient.TranscriptDelta -= OnSttTranscriptDelta;
        _sttClient.TranscriptCompleted -= OnSttTranscriptCompleted;
        _sttClient.ErrorOccurred -= OnSttError;
        _sttClient.Disconnected -= OnSttUnexpectedDisconnect;

        if (_wakeWordDetector is not null)
        {
            _wakeWordDetector.WakeWordDetected -= OnLocalWakeWordDetected;
            _wakeWordDetector.StatusMessage -= OnWakeWordStatusMessage;
            _wakeWordDetector.Stop();
        }

        _audio.StopMicrophone();
        await _sttClient.DisconnectAsync().ConfigureAwait(false);
        await DisposePrewarmedTtsAsync().ConfigureAwait(false);
    }
}
