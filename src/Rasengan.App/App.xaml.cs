using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using Rasengan.App.Views;
using Rasengan.Core.Mistral;
using Rasengan.Core.Models;
using Rasengan.Core.Orchestration;
using Rasengan.Windows.Accessibility;
using Rasengan.Windows.Audio;
using Rasengan.Windows.Capture;
using Rasengan.Windows.Hooks;
using Rasengan.Windows.Input;
using Rasengan.Windows.Security;
using Rasengan.Windows.Storage;
using Application = System.Windows.Application;

namespace Rasengan.App;

public partial class App : Application
{
    static App()
    {
        // Enforce Per-Monitor DPI V2 before any WPF/WinForms window is created so Screen.AllScreens,
        // GetCursorPos, SetCursorPos, UIA bounds, and DXGI capture all share exact physical pixels on any DPI scale.
        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    }

    private Mutex? _singleInstanceMutex;
    private NotifyIcon? _trayIcon;
    private ToolStripMenuItem? _wakeWordTrayItem;
    private ToolStripMenuItem? _pttOnlyTrayItem;
    private ToolStripMenuItem? _continuousTrayItem;
    private ToolStripMenuItem? _ttsTrayToggle;
    private ToolStripMenuItem? _shortChatTrayToggle;
    private ToolStripMenuItem? _obsTrayToggle;
    private Icon? _generatedIcon;
    private GlobalOverrideHook? _globalHook;
    private DxgiScreenCapturer? _screenCapturer;
    private WasapiAudioEngine? _audioEngine;
    private LocalWakeWordDetector? _wakeWordDetector;
    private MistralVisionAgentClient? _visionClient;
    private VoxtralRealtimeSttClient? _sttClient;
    private VoxtralRealtimeTtsClient? _ttsClient;
    private RasenganOrchestrator? _orchestrator;
    private RollingFileLogger? _fileLogger;
    private OverlayWindow? _overlayWindow;
    private CommandBarWindow? _commandBarWindow;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Critical for Windows 10/11 AllowsTransparency layered windows on NVIDIA/AMD GPUs:
        // Avoids D3D9Ex GPU->CPU readback stalls, G-Sync/MPO desktop flicker, and ~240MB GPU driver overhead!
        // (DXGI Desktop Duplication in DxgiScreenCapturer still runs hardware-accelerated independently.)
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Global\\Rasengan_SingleInstance_v1", out bool isFirst);
        if (!isFirst)
        {
            Shutdown(0);
            return;
        }

        _screenCapturer = new DxgiScreenCapturer();
        var uiaScanner = new UiAutomationScanner();
        var inputController = new Win32InputController();
        _audioEngine = new WasapiAudioEngine();
        _wakeWordDetector = new LocalWakeWordDetector();
        var secretStore = new DpapiSecretStore();
        var settingsStore = new JsonSettingsStore();
        var usageStore = new JsonUsageStore();
        _fileLogger = new RollingFileLogger();

        _visionClient = new MistralVisionAgentClient();
        _sttClient = new VoxtralRealtimeSttClient();
        _ttsClient = new VoxtralRealtimeTtsClient();

        // Keep the full-screen 1920x1080 OverlayWindow hidden at startup (0% DWM/GPU cost) — it auto-shows only for Guide annotations/aura!
        _overlayWindow = new OverlayWindow();

        // Bind Mistral's independent cursor directly to the GPU-composited overlay pointer
        inputController.AgentCursorMoved += (x, y, visible) =>
        {
            if (_orchestrator?.CurrentSettings.ShowAgentCursor != false)
            {
                _overlayWindow?.SetAgentCursor(x, y, visible);
            }
        };

        _orchestrator = new RasenganOrchestrator(
            _screenCapturer,
            uiaScanner,
            inputController,
            _overlayWindow,
            _audioEngine,
            _visionClient,
            _sttClient,
            _ttsClient,
            secretStore,
            settingsStore,
            usageStore: usageStore,
            wakeWordDetector: _wakeWordDetector);

        _orchestrator.ActivityLogged += msg => _fileLogger?.Write(msg);
        _fileLogger.Write("Rasengan started.");

        DispatcherUnhandledException += (_, exArgs) =>
        {
            _fileLogger?.Write($"UI exception recovered: {exArgs.Exception.Message}");
            exArgs.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
        {
            if (exArgs.ExceptionObject is Exception ex)
            {
                _fileLogger?.Write($"Unhandled exception: {ex}");
            }
        };
        TaskScheduler.UnobservedTaskException += (_, taskExArgs) =>
        {
            _fileLogger?.Write($"Background task exception recovered: {taskExArgs.Exception.GetBaseException().Message}");
            taskExArgs.SetObserved();
        };

        _commandBarWindow = new CommandBarWindow(_orchestrator, secretStore, ExitApplication);
        _commandBarWindow.Show();

        // Live audio level feeds the Rasengan voice orb
        _audioEngine.MicrophoneAudioReady += (_, rms) => _commandBarWindow?.UpdateAudioOrbLevel(rms);
        _audioEngine.PlaybackLevelChanged += rms => _commandBarWindow?.UpdateAudioOrbLevel(rms);

        // Dedicated global hotkey hook only (Ctrl+Alt+Space push-to-talk, Ctrl+Shift+Esc emergency stop, Ctrl+Shift+Space settings).
        // Ordinary user mouse movement, clicks, and typing never pause or interrupt Rasengan.
        _globalHook = new GlobalOverrideHook();
        _globalHook.EmergencyStopRequested += () => _orchestrator?.EmergencyStop("Stopped (Ctrl+Shift+Esc)");
        _globalHook.SummonHotkeyPressed += () => _commandBarWindow?.OpenSettingsPopover();
        _globalHook.ChatInputHotkeyPressed += () => _commandBarWindow?.OpenQuickChatInput();
        _globalHook.PushToTalkPressed += () => _ = _orchestrator?.BeginPushToTalkAsync();
        _globalHook.PushToTalkReleased += () => _ = _orchestrator?.EndPushToTalkAsync();
        _globalHook.Install();

        _orchestrator.StatusChanged += status =>
        {
            if (_globalHook is not null)
            {
                _globalHook.IsAgentActing = status.Phase is AgentPhase.Acting or AgentPhase.Thinking;
            }

            UpdateTrayTooltip();
        };

        SetupSystemTray();
    }

    private void SetupSystemTray()
    {
        _generatedIcon = CreateMistralTrayIcon();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Type in Short Chat (Ctrl+Alt+C)", null, (_, _) => _commandBarWindow?.OpenQuickChatInput());
        menu.Items.Add("Push-to-Talk Now (Listen Once)", null, (_, _) => _ = _orchestrator?.TriggerManualListenOnceAsync());
        menu.Items.Add(new ToolStripSeparator());

        _wakeWordTrayItem = new ToolStripMenuItem("Wake Word (\"activate\")")
        {
            Checked = (_orchestrator?.CurrentSettings.ActivationMode ?? VoiceActivationMode.WakeWordOnly) == VoiceActivationMode.WakeWordOnly
        };
        _wakeWordTrayItem.Click += (_, _) =>
        {
            _commandBarWindow?.SetActivationModeFromTray(VoiceActivationMode.WakeWordOnly);
            UpdateTrayTooltip();
        };
        menu.Items.Add(_wakeWordTrayItem);

        _pttOnlyTrayItem = new ToolStripMenuItem("Push-to-Talk Only (Ctrl+Alt+Space)")
        {
            Checked = _orchestrator?.CurrentSettings.ActivationMode == VoiceActivationMode.PushToTalkOnly
        };
        _pttOnlyTrayItem.Click += (_, _) =>
        {
            _commandBarWindow?.SetActivationModeFromTray(VoiceActivationMode.PushToTalkOnly);
            UpdateTrayTooltip();
        };
        menu.Items.Add(_pttOnlyTrayItem);

        _continuousTrayItem = new ToolStripMenuItem("Continuous Listening (Always On)")
        {
            Checked = _orchestrator?.CurrentSettings.ActivationMode == VoiceActivationMode.Continuous
        };
        _continuousTrayItem.Click += (_, _) =>
        {
            _commandBarWindow?.SetActivationModeFromTray(VoiceActivationMode.Continuous);
            UpdateTrayTooltip();
        };
        menu.Items.Add(_continuousTrayItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Show / Bring Rasengan to Front", null, (_, _) => _commandBarWindow?.BringOrbToFront());
        menu.Items.Add("Move Rasengan (Drag to Reposition)", null, (_, _) => _commandBarWindow?.EnableOneShotOrbMove());
        menu.Items.Add("Re-center Rasengan (Top Center)", null, (_, _) => _commandBarWindow?.RecenterOrb());
        menu.Items.Add("Quick Setup Guide (15s)…", null, (_, _) => _commandBarWindow?.OpenOnboardingGuide());
        menu.Items.Add("Settings & Sub Usage…", null, (_, _) => _commandBarWindow?.OpenSettingsPopover());
        menu.Items.Add(new ToolStripSeparator());
        _shortChatTrayToggle = new ToolStripMenuItem("Show Short Chat HUD")
        {
            CheckOnClick = true,
            Checked = _orchestrator?.CurrentSettings.ShowShortChat ?? true
        };
        _shortChatTrayToggle.Click += (_, _) => _commandBarWindow?.SetShowShortChatFromTray(_shortChatTrayToggle.Checked);
        menu.Items.Add(_shortChatTrayToggle);

        _ttsTrayToggle = new ToolStripMenuItem("Spoken Voice Replies (TTS)")
        {
            CheckOnClick = true,
            Checked = _orchestrator?.CurrentSettings.VoiceOutputEnabled ?? false
        };
        _ttsTrayToggle.Click += (_, _) => _commandBarWindow?.SetVoiceOutputFromTray(_ttsTrayToggle.Checked);
        menu.Items.Add(_ttsTrayToggle);

        _obsTrayToggle = new ToolStripMenuItem("Visible in OBS / Recordings")
        {
            CheckOnClick = true,
            Checked = _orchestrator?.CurrentSettings.VisibleInObs ?? true
        };
        _obsTrayToggle.Click += (_, _) => _commandBarWindow?.SetVisibleInObsFromTray(_obsTrayToggle.Checked);
        menu.Items.Add(_obsTrayToggle);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Act Mode (Desktop Control)", null, (_, _) => _orchestrator?.SetMode(AgentMode.Act));
        menu.Items.Add("Guide Mode (Overlay Only)", null, (_, _) => _orchestrator?.SetMode(AgentMode.Guide));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Rasengan Classic Blue", null, (_, _) => _commandBarWindow?.ApplyThemeFromTray("RasenganBlue"));
        menu.Items.Add("Kyuubi Flame", null, (_, _) => _commandBarWindow?.ApplyThemeFromTray("MistralFlame"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Emergency Stop (Ctrl+Shift+Esc)", null, (_, _) => _orchestrator?.EmergencyStop("Stopped from tray"));
        menu.Items.Add("Quit Rasengan", null, (_, _) => ExitApplication());

        menu.Opening += (_, _) =>
        {
            RasenganSettings? s = _orchestrator?.CurrentSettings;
            if (s is null)
            {
                return;
            }

            if (_wakeWordTrayItem is not null)
            {
                string phrase = string.IsNullOrWhiteSpace(s.WakePhrase) ? "activate" : s.WakePhrase;
                _wakeWordTrayItem.Text = $"Wake Word (\"{phrase}\")";
                _wakeWordTrayItem.Checked = s.ActivationMode == VoiceActivationMode.WakeWordOnly;
            }

            if (_pttOnlyTrayItem is not null)
            {
                _pttOnlyTrayItem.Checked = s.ActivationMode == VoiceActivationMode.PushToTalkOnly;
            }

            if (_continuousTrayItem is not null)
            {
                _continuousTrayItem.Checked = s.ActivationMode == VoiceActivationMode.Continuous;
            }

            if (_shortChatTrayToggle is not null)
            {
                _shortChatTrayToggle.Checked = s.ShowShortChat;
            }

            if (_ttsTrayToggle is not null)
            {
                _ttsTrayToggle.Checked = s.VoiceOutputEnabled;
            }

            if (_obsTrayToggle is not null)
            {
                _obsTrayToggle.Checked = s.VisibleInObs;
            }
        };

        _trayIcon = new NotifyIcon
        {
            Icon = _generatedIcon,
            Visible = true,
            ContextMenuStrip = menu
        };
        UpdateTrayTooltip();
        _trayIcon.DoubleClick += (_, _) =>
        {
            _commandBarWindow?.BringOrbToFront();
            _commandBarWindow?.OpenSettingsPopover();
        };
    }

    private void UpdateTrayTooltip()
    {
        if (_trayIcon is null || _orchestrator is null)
        {
            return;
        }

        RasenganSettings s = _orchestrator.CurrentSettings;
        string phrase = string.IsNullOrWhiteSpace(s.WakePhrase) ? "activate" : s.WakePhrase;
        string tip = s.ActivationMode switch
        {
            VoiceActivationMode.WakeWordOnly => $"Rasengan — Wake: \"{phrase}\" · PTT: Ctrl+Alt+Space",
            VoiceActivationMode.PushToTalkOnly => "Rasengan — Wake Word OFF · PTT: Ctrl+Alt+Space",
            _ => "Rasengan — Continuous Listening"
        };
        string clamped = tip.Length <= 63 ? tip : tip[..63];
        if (!string.Equals(_trayIcon.Text, clamped, StringComparison.Ordinal))
        {
            _trayIcon.Text = clamped;
        }
    }

    private static Icon CreateMistralTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using Graphics g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Luminous Naruto Rasengan chakra blue tray icon with white swirl core
        using var bgBrush = new LinearGradientBrush(
            new Rectangle(2, 2, 28, 28),
            Color.FromArgb(255, 130, 245, 255),
            Color.FromArgb(255, 0, 92, 235),
            45f);
        g.FillEllipse(bgBrush, 2, 2, 28, 28);

        using var coreBrush = new SolidBrush(Color.FromArgb(235, 240, 252, 255));
        g.FillEllipse(coreBrush, 10, 10, 12, 12);

        using var pen = new Pen(Color.White, 2.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, 5, 5, 22, 22, 15, 140);
        g.DrawArc(pen, 5, 5, 22, 22, 195, 140);

        nint hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            Rasengan.Windows.Native.Win32Interop.DestroyIcon(hIcon);
        }
    }

    private void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        Dispatcher.Invoke(() =>
        {
            _globalHook?.Dispose();
            _commandBarWindow?.PrepareForExit();
            _commandBarWindow?.DetachEvents();

            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }

            _generatedIcon?.Dispose();

            if (_orchestrator is not null)
            {
                _orchestrator.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
            }

            _wakeWordDetector?.Dispose();
            _audioEngine?.Dispose();
            _screenCapturer?.Dispose();
            _visionClient?.Dispose();
            _ttsClient?.Dispose();
            _sttClient?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));

            _overlayWindow?.Close();
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();

            Shutdown(0);
        });
    }
}
