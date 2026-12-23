using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Rasengan.App.Controls;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;
using Rasengan.Core.Orchestration;
using Rasengan.Windows.Native;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Separator = System.Windows.Controls.Separator;

namespace Rasengan.App.Views;

/// <summary>
/// Pure single-orb zero-clip procedural Rasengan floating voice assistant interface.
/// Click-through by default, OBS-visible, ironclad TopMost z-order watchdog so it NEVER drops behind
/// other apps, never clips its bloom, and stays locked within active display bounds.
/// </summary>
public partial class CommandBarWindow : Window
{
    private const string MistralBillingUrl = "https://admin.mistral.ai/subscription";
    private const string MistralApiKeysUrl = "https://console.mistral.ai/api-keys";

    // Frozen static brushes eliminate per-status GC allocations and memory creep
    private static readonly SolidColorBrush BrushPttBg = FreezeBrush(Color.FromArgb(238, 36, 21, 5));
    private static readonly SolidColorBrush BrushPttBorder = FreezeBrush(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush BrushPttDot = FreezeBrush(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush BrushListenBg = FreezeBrush(Color.FromArgb(238, 5, 35, 27));
    private static readonly SolidColorBrush BrushListenBorder = FreezeBrush(Color.FromRgb(16, 185, 129));
    private static readonly SolidColorBrush BrushListenDot = FreezeBrush(Color.FromRgb(52, 211, 153));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly RasenganOrchestrator _orchestrator;
    private readonly ISecretStore _secretStore;
    private readonly Action _requestExit;
    private readonly StringBuilder _logBuilder = new();
    private readonly SideStatusWindow _sideStatusWindow;
    private readonly DispatcherTimer _topmostGuardTimer;
    private bool _listeningPulseRunning;
    private bool _isSetupOrbExpanded;
    private bool _syncingWakeUi;
    private bool _isExiting;

    private IReadOnlyList<MonitorBounds> _monitors = Array.Empty<MonitorBounds>();
    private nint _hwnd;
    private bool _isRepositionMode;
    private bool _isMouseCaptured;
    private bool _didDragOrb;
    private int _dragStartCursorPxX;
    private int _dragStartCursorPxY;
    private double _dragStartWindowLeft;
    private double _dragStartWindowTop;
    private double _dragDpiScale = 1.0;

    public CommandBarWindow(
        RasenganOrchestrator orchestrator,
        ISecretStore secretStore,
        Action requestExit)
    {
        InitializeComponent();
        _orchestrator = orchestrator;
        _secretStore = secretStore;
        _requestExit = requestExit;
        _sideStatusWindow = new SideStatusWindow();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SizeChanged += OnOrbWindowSizeChanged;
        Deactivated += (_, _) => EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: false);
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // Ironclad TopMost & on-screen watchdog: detects Windows 10/11 DWM z-band demotion
        // (behind Firefox/Discord/Electron/OBS/Video players) and restores the orb & side one-liner with zero focus steal!
        _topmostGuardTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _topmostGuardTimer.Tick += (_, _) => EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: false);
        _topmostGuardTimer.Start();

        _orchestrator.StatusChanged += OnStatusChanged;
        _orchestrator.ApprovalChanged += OnApprovalChanged;
        _orchestrator.UsageChanged += OnUsageChanged;
        _orchestrator.ActivityLogged += OnActivityLogged;
        _orchestrator.ChatMessagePosted += OnChatMessagePosted;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        bool exclude = !_orchestrator.CurrentSettings.VisibleInObs;
        Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: exclude);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_hwnd == nint.Zero)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
        }

        Win32Interop.SetCaptureExclusion(_hwnd, excludeFromCapture: !_orchestrator.CurrentSettings.VisibleInObs);
        _sideStatusWindow.SetCaptureExclusion(!_orchestrator.CurrentSettings.VisibleInObs);
        SyncSideStatusMonitor();

        RestoreOrDockTopCenter();
        EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: true);
        LoadSettingsIntoUi();
        UpdateUsageDisplay(_orchestrator.CurrentUsage);

        RasenganSettings s = _orchestrator.CurrentSettings;
        RasenganOrb.SetVisualState(_orchestrator.CurrentPhase, s.Mode, isVoiceListening: false, s.OrbTheme);
        RasenganOrb.StartAnimation();

        if (string.IsNullOrWhiteSpace(_secretStore.LoadApiKey()))
        {
            OpenOnboardingGuide();
        }
        else
        {
            UpdateWindowClickThroughState();
            await _orchestrator.InitializeVoiceModeAsync();
        }
    }

    public void EnableOneShotOrbMove()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible)
            {
                Show();
            }

            _isRepositionMode = true;
            UpdateWindowClickThroughState();
            ShowWhisperCaption("Drag the Rasengan anywhere, then release to lock click-through", persistent: true);
        });
    }

    public void RecenterOrb()
    {
        Dispatcher.BeginInvoke(() =>
        {
            DockTopCenter(clearSavedPosition: true);
            _isRepositionMode = false;
            UpdateWindowClickThroughState();
        });
    }

    public void ApplyThemeFromTray(string theme)
    {
        Dispatcher.BeginInvoke(() => SetOrbTheme(theme));
    }

    public void SetVisibleInObsFromTray(bool visibleInObs)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RasenganSettings updated = _orchestrator.CurrentSettings;
            updated.VisibleInObs = visibleInObs;
            _orchestrator.UpdateSettings(updated);
            _sideStatusWindow.SetCaptureExclusion(!visibleInObs);
            UpdateWindowClickThroughState();
        });
    }

    public void SetVoiceOutputFromTray(bool enabled)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RasenganSettings updated = _orchestrator.CurrentSettings;
            updated.VoiceOutputEnabled = enabled;
            _orchestrator.UpdateSettings(updated);
            LoadSettingsIntoUi();
            ShowSideOneLiner(enabled ? "Voice replies ON" : "Voice replies OFF", persistent: false, durationSeconds: 2.5);
        });
    }

    public void SetShowShortChatFromTray(bool enabled)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RasenganSettings updated = _orchestrator.CurrentSettings;
            updated.ShowShortChat = enabled;
            _orchestrator.UpdateSettings(updated);
            LoadSettingsIntoUi();
            if (!enabled)
            {
                _sideStatusWindow.HideImmediately();
            }
            else
            {
                ShowSideOneLiner("Side status ON", persistent: false, durationSeconds: 2.5);
            }
        });
    }

    private void SyncSideStatusMonitor()
    {
        IReadOnlyList<MonitorBounds> monitors = _orchestrator.GetAvailableMonitors();
        RasenganSettings s = _orchestrator.CurrentSettings;
        MonitorBounds active = monitors.Count > 0 && s.MonitorIndex >= 0 && s.MonitorIndex < monitors.Count
            ? monitors[s.MonitorIndex]
            : (monitors.FirstOrDefault(static m => m.IsPrimary) ?? new MonitorBounds(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true));
        _sideStatusWindow.SetMonitor(active);
    }

    public void SetActivationModeFromTray(VoiceActivationMode mode)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RasenganSettings updated = _orchestrator.CurrentSettings;
            updated.ActivationMode = mode;
            updated.HandsFreeVoiceEnabled = mode == VoiceActivationMode.Continuous;
            _orchestrator.UpdateSettings(updated);
            LoadSettingsIntoUi();

            string phrase = string.IsNullOrWhiteSpace(updated.WakePhrase) ? "activate" : updated.WakePhrase;
            string caption = mode switch
            {
                VoiceActivationMode.WakeWordOnly => $"Wake Word ON (\"{phrase}\")",
                VoiceActivationMode.PushToTalkOnly => "Push-to-Talk Only — hold Ctrl+Alt+Space",
                _ => "Continuous Listening ON — talk anytime"
            };
            ShowWhisperCaption(caption, persistent: false, shortDuration: true);
        });
    }

    private void UpdateWindowClickThroughState()
    {
        if (_hwnd == nint.Zero)
        {
            return;
        }

        bool needsPointerInput = _isRepositionMode ||
                                 _isSetupOrbExpanded ||
                                 RasenganTokenCore.Visibility == Visibility.Visible ||
                                 SettingsDrawer.Visibility == Visibility.Visible ||
                                 ApprovalCard.Visibility == Visibility.Visible ||
                                 ErrorBannerCard.Visibility == Visibility.Visible;

        Win32Interop.SetClickThrough(_hwnd, clickThrough: !needsPointerInput);
        Win32Interop.SetCaptureExclusion(_hwnd, excludeFromCapture: !_orchestrator.CurrentSettings.VisibleInObs);
        _sideStatusWindow.SetCaptureExclusion(!_orchestrator.CurrentSettings.VisibleInObs);
    }

    public void SummonAndFocus()
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (!IsVisible)
            {
                Show();
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Activate();

            if (!_orchestrator.IsVoiceListening &&
                !_orchestrator.IsWakeWordArmed &&
                !string.IsNullOrWhiteSpace(_secretStore.LoadApiKey()))
            {
                await _orchestrator.InitializeVoiceModeAsync();
            }
        });
    }

    public void OpenOnboardingGuide()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible)
            {
                Show();
            }

            SettingsDrawer.Visibility = Visibility.Collapsed;
            _isSetupOrbExpanded = true;
            RasenganOrb.SetSetupMode(true);

            OnboardingStepsPanel.Visibility = Visibility.Visible;
            OnboardingSuccessPanel.Visibility = Visibility.Collapsed;
            OnboardingBillingBtn.Visibility = Visibility.Collapsed;
            OnboardingKeyBox.Clear();
            OnboardingKeyPlaceholder.Visibility = Visibility.Visible;
            OnboardingGetKeyBtn.Content = "1. Get API Key at Mistral ↗";
            OnboardingGetKeyBtn.Background = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            OnboardingStatusText.Text = "Encrypted locally (DPAPI) · Say \"activate\"";
            OnboardingStatusText.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));

            AnimateOrbMorph(expanded: true);
            UpdateWindowClickThroughState();
            Activate();
            OnboardingKeyBox.Focus();
        });
    }

    public void BringOrbToFront()
    {
        Dispatcher.BeginInvoke(() =>
        {
            EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: true);
            ClampOrbToVisibleDesktop();
        });
    }

    public void PrepareForExit()
    {
        _isExiting = true;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ClampOrbToVisibleDesktop();
            EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: true);
        });
    }

    private void EnforceOrbAlwaysVisibleAndOnTop(bool forceTopMost)
    {
        if (_isExiting)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!Topmost)
        {
            Topmost = true;
        }

        if (_hwnd == nint.Zero && IsLoaded)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
        }

        if (_hwnd != nint.Zero)
        {
            Win32Interop.EnsureTopMostNoActivate(_hwnd, force: forceTopMost);
            Win32Interop.SetCaptureExclusion(_hwnd, excludeFromCapture: !_orchestrator.CurrentSettings.VisibleInObs);
        }

        _sideStatusWindow.EnsureTopMostIfVisible();
    }

    private void ClampOrbToVisibleDesktop()
    {
        if (!IsLoaded || _isMouseCaptured)
        {
            return;
        }

        double winW = ActualWidth > 0 ? ActualWidth : RasenganOrbControl.SpriteSize + 20.0;
        double winH = ActualHeight > 0 ? ActualHeight : RasenganOrbControl.SpriteSize + 16.0;

        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + Math.Max(320.0, SystemParameters.VirtualScreenWidth);
        double vBottom = vTop + Math.Max(240.0, SystemParameters.VirtualScreenHeight);

        // Keep at least the entire orb cleanly inside the visible desktop (never stranded off-screen!)
        double minLeft = vLeft - Math.Max(0.0, (winW - RasenganOrbControl.SpriteSize) * 0.5) + 4.0;
        double maxLeft = vRight - winW + Math.Max(0.0, (winW - RasenganOrbControl.SpriteSize) * 0.5) - 4.0;
        double minTop = vTop + 4.0;
        double maxTop = Math.Max(minTop, vBottom - Math.Min(winH, RasenganOrbControl.SpriteSize + 24.0) - 8.0);

        if (!double.IsFinite(Left) || !double.IsFinite(Top))
        {
            DockTopCenter(clearSavedPosition: false);
            return;
        }

        double clampedLeft = Math.Clamp(Left, minLeft, Math.Max(minLeft, maxLeft));
        double clampedTop = Math.Clamp(Top, minTop, maxTop);

        if (Math.Abs(clampedLeft - Left) > 1.0)
        {
            Left = clampedLeft;
        }

        if (Math.Abs(clampedTop - Top) > 1.0)
        {
            Top = clampedTop;
        }
    }

    private void AnimateOrbMorph(bool expanded)
    {
        double targetSize = expanded ? 408.0 : RasenganOrbControl.SpriteSize;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sizeDur = TimeSpan.FromMilliseconds(expanded ? 280 : 240);

        OrbContainer.BeginAnimation(WidthProperty, new DoubleAnimation(targetSize, sizeDur) { EasingFunction = ease });
        OrbContainer.BeginAnimation(HeightProperty, new DoubleAnimation(targetSize, sizeDur) { EasingFunction = ease });

        if (expanded)
        {
            RasenganTokenCore.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220))
            {
                BeginTime = TimeSpan.FromMilliseconds(80),
                EasingFunction = ease
            };
            RasenganTokenCore.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150));
            fadeOut.Completed += (_, _) =>
            {
                if (!_isSetupOrbExpanded)
                {
                    RasenganTokenCore.Visibility = Visibility.Collapsed;
                    UpdateWindowClickThroughState();
                }
            };
            RasenganTokenCore.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    public void OpenSettingsPopover()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible)
            {
                Show();
            }

            if (_isSetupOrbExpanded)
            {
                _isSetupOrbExpanded = false;
                RasenganOrb.SetSetupMode(false);
                AnimateOrbMorph(expanded: false);
            }

            LoadSettingsIntoUi();
            UpdateUsageDisplay(_orchestrator.CurrentUsage);
            SettingsDrawer.Visibility = Visibility.Visible;
            UpdateWindowClickThroughState();
            Activate();
        });
    }

    public void UpdateAudioOrbLevel(float normalizedLevel)
    {
        RasenganOrb.SetAudioLevel(normalizedLevel);
    }

    private void RestoreOrDockTopCenter()
    {
        RasenganSettings s = _orchestrator.CurrentSettings;
        if (s.SavedOrbLeft.HasValue && s.SavedOrbTop.HasValue &&
            double.IsFinite(s.SavedOrbLeft.Value) && double.IsFinite(s.SavedOrbTop.Value))
        {
            Left = s.SavedOrbLeft.Value;
            Top = s.SavedOrbTop.Value;
            ClampOrbToVisibleDesktop();
            return;
        }

        DockTopCenter(clearSavedPosition: false);
    }

    private void DockTopCenter(bool clearSavedPosition = true)
    {
        IReadOnlyList<MonitorBounds> monitors = _orchestrator.GetAvailableMonitors();
        RasenganSettings s = _orchestrator.CurrentSettings;
        MonitorBounds active = monitors.Count > 0 && s.MonitorIndex >= 0 && s.MonitorIndex < monitors.Count
            ? monitors[s.MonitorIndex]
            : (monitors.FirstOrDefault(static m => m.IsPrimary) ?? new MonitorBounds(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true));

        double scale = Math.Max(0.5, active.DpiScale);
        double monLeft = active.Left / scale;
        double monTop = active.Top / scale;
        double monWidth = active.Width / scale;
        double monHeight = active.Height / scale;

        double winW = ActualWidth > 0 ? ActualWidth : (RasenganOrbControl.SpriteSize + 20.0);
        Left = monLeft + ((monWidth - winW) / 2.0);
        Top = monTop + Math.Max(14.0, (monHeight * 0.10) - 42.0);

        if (clearSavedPosition)
        {
            s.SavedOrbLeft = null;
            s.SavedOrbTop = null;
            _orchestrator.UpdateSettings(s);
        }

        EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: true);
    }

    private void OnOrbWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep the Rasengan horizontally centered on the exact same screen X whenever a caption/drawer expands or collapses,
        // and clamp to visible desktop bounds so it NEVER clips off the screen edge!
        if (e.WidthChanged && e.PreviousSize.Width > 0 && IsLoaded && !_isMouseCaptured)
        {
            double deltaW = e.NewSize.Width - e.PreviousSize.Width;
            Left -= deltaW * 0.5;
        }

        if (IsLoaded && !_isMouseCaptured)
        {
            ClampOrbToVisibleDesktop();
        }
    }

    private void LoadSettingsIntoUi()
    {
        RasenganSettings s = _orchestrator.CurrentSettings;
        _monitors = _orchestrator.GetAvailableMonitors();

        ModeCombo.ItemsSource = new[] { AgentMode.Act, AgentMode.Guide };
        ModeCombo.SelectedItem = s.Mode;

        VisionModelCombo.ItemsSource = RasenganSettings.AvailableVisionModels;
        VisionModelCombo.SelectedItem = RasenganSettings.AvailableVisionModels.Contains(s.VisionModel)
            ? s.VisionModel
            : RasenganSettings.AvailableVisionModels[0];

        ReasoningEffortCombo.ItemsSource = new[] { "low", "high" };
        ReasoningEffortCombo.SelectedItem = string.Equals(s.ReasoningEffort, "high", StringComparison.OrdinalIgnoreCase)
            ? "high"
            : "low";

        VoiceCombo.ItemsSource = RasenganSettings.AvailableVoices;
        VoiceCombo.SelectedItem = RasenganSettings.AvailableVoices.Contains(s.VoiceId)
            ? s.VoiceId
            : RasenganSettings.AvailableVoices[0];

        OrbThemeCombo.ItemsSource = new[] { "RasenganBlue", "MistralFlame" };
        OrbThemeCombo.SelectedItem = string.Equals(s.OrbTheme, "MistralFlame", StringComparison.OrdinalIgnoreCase)
            ? "MistralFlame"
            : "RasenganBlue";

        MonitorCombo.ItemsSource = _monitors
            .Select(m => $"Display {m.Index + 1} ({m.Width}x{m.Height}{(m.IsPrimary ? ", Primary" : "")})")
            .ToList();
        MonitorCombo.SelectedIndex = s.MonitorIndex >= 0 && s.MonitorIndex < _monitors.Count ? s.MonitorIndex : 0;

        _syncingWakeUi = true;
        try
        {
            ModeWakeWordRadio.IsChecked = s.ActivationMode == VoiceActivationMode.WakeWordOnly;
            ModePttRadio.IsChecked = s.ActivationMode == VoiceActivationMode.PushToTalkOnly;
            ModeContinuousRadio.IsChecked = s.ActivationMode == VoiceActivationMode.Continuous;
            WakePhraseBox.Text = string.IsNullOrWhiteSpace(s.WakePhrase) ? "activate" : s.WakePhrase;
            UpdateActivationModeUiState(s.ActivationMode);
        }
        finally
        {
            _syncingWakeUi = false;
        }

        SubOnlyCheck.IsChecked = s.SubscriptionOnlyMode;
        MonthlyTokenCapBox.Text = s.LocalMonthlyTokenCap.ToString();
        ShowShortChatCheck.IsChecked = s.ShowShortChat;
        VoiceOutputCheck.IsChecked = s.VoiceOutputEnabled;
        VisibleInObsCheck.IsChecked = s.VisibleInObs;
        HeadphonesCheck.IsChecked = s.HeadphonesFullDuplex;
        ApprovalGateCheck.IsChecked = s.RequireApprovalForRiskyActions;
        ScreenAuraCheck.IsChecked = s.ShowScreenAura;
        SmoothGlideCheck.IsChecked = s.ShowAgentCursor;

        string? key = _secretStore.LoadApiKey();
        ApiKeyStatusBadge.Text = string.IsNullOrWhiteSpace(key) ? "Key: Not set" : "Key: Saved (DPAPI)";
        ApiKeyStatusBadge.Foreground = new SolidColorBrush(string.IsNullOrWhiteSpace(key)
            ? Color.FromRgb(248, 113, 113)
            : Color.FromRgb(52, 211, 153));
    }

    private void OnUsageChanged(UsageSnapshot usage) =>
        Dispatcher.BeginInvoke(() => UpdateUsageDisplay(usage));

    private void UpdateUsageDisplay(UsageSnapshot usage)
    {
        double voiceMin = usage.MonthlyVoiceInputSeconds / 60.0;
        UsageSummaryText.Text =
            $"Month ({usage.MonthKey}): {usage.MonthlyTotalTokens:N0} tok · {usage.MonthlyApiCalls} calls · {voiceMin:0.1}m voice";
    }

    private void OnStatusChanged(AgentStatusUpdate status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            string theme = _orchestrator.CurrentSettings.OrbTheme;
            RasenganOrb.SetVisualState(status.Phase, status.Mode, status.IsVoiceListening, theme);
            UpdateListeningIndicator(status);

            if (!string.IsNullOrWhiteSpace(status.ErrorBanner))
            {
                ErrorBannerText.Text = status.ErrorBanner;
                OpenBillingFromBannerBtn.Visibility = status.IsSubscriptionQuotaError
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                ErrorBannerCard.Visibility = Visibility.Visible;
                UpdateWindowClickThroughState();
                ShowSideOneLiner(status.ErrorBanner, AgentPhase.Error, persistent: false, durationSeconds: 6.0);
                return;
            }

            if (status.Phase is AgentPhase.Thinking or AgentPhase.Acting or AgentPhase.Listening)
            {
                if (ErrorBannerCard.Visibility == Visibility.Visible)
                {
                    ErrorBannerCard.Visibility = Visibility.Collapsed;
                    UpdateWindowClickThroughState();
                }
            }

            // Show ONLY crisp active work/final one-liners on the side of the screen (skip noisy standby/listening text!)
            bool isNoisyStandby = status.Headline.StartsWith("Listening", StringComparison.OrdinalIgnoreCase) ||
                                  status.Headline.StartsWith("Standby", StringComparison.OrdinalIgnoreCase) ||
                                  status.Headline.StartsWith("PUSH-TO-TALK", StringComparison.OrdinalIgnoreCase) ||
                                  status.Headline.StartsWith("Observing", StringComparison.OrdinalIgnoreCase);

            if (!isNoisyStandby && !string.IsNullOrWhiteSpace(status.Headline))
            {
                bool activeWork = status.Phase is AgentPhase.Thinking or AgentPhase.Acting or AgentPhase.AwaitingApproval;
                ShowSideOneLiner(status.Headline, status.Phase, persistent: activeWork, durationSeconds: 4.5);
            }
        });
    }

    private void UpdateListeningIndicator(AgentStatusUpdate status)
    {
        bool showIndicator = status.IsVoiceListening || status.Phase == AgentPhase.Listening;
        if (!showIndicator)
        {
            if (ListeningIndicatorBadge.Visibility != Visibility.Collapsed)
            {
                ListeningIndicatorBadge.Visibility = Visibility.Collapsed;
            }

            if (_listeningPulseRunning)
            {
                ListeningPulseDot.BeginAnimation(OpacityProperty, null);
                ListeningPulseDot.Opacity = 1.0;
                _listeningPulseRunning = false;
            }

            return;
        }

        if (status.IsPushToTalkActive)
        {
            ListeningIndicatorText.Text = "PUSH-TO-TALK · RELEASE TO SEND";
            ListeningIndicatorBadge.Background = BrushPttBg;
            ListeningIndicatorBadge.BorderBrush = BrushPttBorder;
            ListeningPulseDot.Fill = BrushPttDot;
        }
        else if (_orchestrator.CurrentSettings.ActivationMode == VoiceActivationMode.Continuous)
        {
            ListeningIndicatorText.Text = "LISTENING (CONTINUOUS)";
            ListeningIndicatorBadge.Background = BrushListenBg;
            ListeningIndicatorBadge.BorderBrush = BrushListenBorder;
            ListeningPulseDot.Fill = BrushListenDot;
        }
        else
        {
            ListeningIndicatorText.Text = status.IsVoiceListening ? "LISTENING — SPEAK NOW" : "ACTIVATING MIC…";
            ListeningIndicatorBadge.Background = BrushListenBg;
            ListeningIndicatorBadge.BorderBrush = BrushListenBorder;
            ListeningPulseDot.Fill = BrushListenDot;
        }

        if (ListeningIndicatorBadge.Visibility != Visibility.Visible)
        {
            ListeningIndicatorBadge.Visibility = Visibility.Visible;
        }

        if (!_listeningPulseRunning)
        {
            var pulse = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(520))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };
            ListeningPulseDot.BeginAnimation(OpacityProperty, pulse);
            _listeningPulseRunning = true;
        }
    }

    private void OnChatMessagePosted(ChatMessageItem item)
    {
        // Only print Rasengan's short one-liner replies/errors on the side of the screen — never echo user speech in a chat log!
        if (string.Equals(item.Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            AgentPhase phase = string.Equals(item.Role, "error", StringComparison.OrdinalIgnoreCase)
                ? AgentPhase.Error
                : _orchestrator.CurrentPhase;
            ShowSideOneLiner(item.Text, phase, persistent: false, durationSeconds: 5.5);
        });
    }

    private void ShowWhisperCaption(string text, bool persistent, bool shortDuration = false) =>
        ShowSideOneLiner(text, _orchestrator.CurrentPhase, persistent, shortDuration ? 2.6 : 4.8);

    private void ShowSideOneLiner(
        string text,
        AgentPhase? phaseOverride = null,
        bool persistent = false,
        double durationSeconds = 4.5)
    {
        if (!_orchestrator.CurrentSettings.ShowShortChat)
        {
            return;
        }

        SyncSideStatusMonitor();
        _sideStatusWindow.ShowOneLiner(
            text,
            phaseOverride ?? _orchestrator.CurrentPhase,
            _orchestrator.CurrentSettings.OrbTheme,
            persistent,
            durationSeconds);
    }

    private void OnApprovalChanged(ApprovalRequest? request)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (request is null)
            {
                ApprovalCard.Visibility = Visibility.Collapsed;
                UpdateWindowClickThroughState();
                return;
            }

            ApprovalCategoryText.Text = request.Risk.Category.ToUpperInvariant();
            ApprovalReasonText.Text = $"{request.Risk.Reason}\nTarget: {request.TargetDescription}";
            ApprovalCard.Visibility = Visibility.Visible;
            UpdateWindowClickThroughState();
        });
    }

    private void OnActivityLogged(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            if (_logBuilder.Length > 4000)
            {
                _logBuilder.Remove(0, 1500);
            }

            if (_logBuilder.Length > 0)
            {
                _logBuilder.AppendLine();
            }

            _logBuilder.Append(line);
            ActivityLogText.Text = _logBuilder.ToString();
            LogScrollViewer.ScrollToEnd();
        });
    }

    // Bulletproof 120Hz Win32 cursor-tracked dragging: works across ALL monitors & DPI scales with zero glitching!
    private void OnOrbMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Let clicks inside the expanded circular API-Token Asker interact normally with buttons/PasswordBox
        if (_isSetupOrbExpanded && RasenganTokenCore.IsMouseOver)
        {
            return;
        }

        if (!Win32Interop.GetCursorPos(out Win32Interop.POINT pt))
        {
            return;
        }

        _isMouseCaptured = OrbContainer.CaptureMouse();
        _didDragOrb = false;
        _dragStartCursorPxX = pt.X;
        _dragStartCursorPxY = pt.Y;
        _dragStartWindowLeft = Left;
        _dragStartWindowTop = Top;

        PresentationSource? src = PresentationSource.FromVisual(this);
        _dragDpiScale = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        if (_dragDpiScale <= 0.1)
        {
            _dragDpiScale = 1.0;
        }

        e.Handled = true;
    }

    private void OnOrbMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isMouseCaptured || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (!Win32Interop.GetCursorPos(out Win32Interop.POINT pt))
        {
            return;
        }

        int dx = pt.X - _dragStartCursorPxX;
        int dy = pt.Y - _dragStartCursorPxY;

        if (!_didDragOrb && (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4))
        {
            _didDragOrb = true;
        }

        if (_didDragOrb)
        {
            Left = _dragStartWindowLeft + (dx / _dragDpiScale);
            Top = _dragStartWindowTop + (dy / _dragDpiScale);
        }
    }

    private async void OnOrbMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isMouseCaptured)
        {
            return;
        }

        bool wasDragged = _didDragOrb;
        _isMouseCaptured = false;
        _didDragOrb = false;
        OrbContainer.ReleaseMouseCapture();
        e.Handled = true;

        if (wasDragged)
        {
            RasenganSettings updated = _orchestrator.CurrentSettings;
            updated.SavedOrbLeft = Left;
            updated.SavedOrbTop = Top;
            _orchestrator.UpdateSettings(updated);
        }

        // Automatically re-lock 100% click-through right after repositioning!
        if (_isRepositionMode)
        {
            _isRepositionMode = false;
            UpdateWindowClickThroughState();
            ShowWhisperCaption("Orb position locked (click-through active)", persistent: false, shortDuration: true);
            return;
        }

        if (wasDragged)
        {
            return;
        }

        // Single clean tap on the Rasengan: stop/interrupt if busy, otherwise pause/resume voice
        if (_orchestrator.CurrentPhase is AgentPhase.Thinking or AgentPhase.Acting or AgentPhase.AwaitingApproval)
        {
            _orchestrator.EmergencyStop("Paused — talk whenever ready");
            return;
        }

        await _orchestrator.ToggleVoiceListeningAsync();
    }

    private void OnOrbRightClick(object sender, MouseButtonEventArgs e)
    {
        RasenganSettings s = _orchestrator.CurrentSettings;
        var menu = new ContextMenu();

        var pttItem = new MenuItem { Header = "Push-to-Talk Now (Listen Once)" };
        pttItem.Click += (_, _) => _ = _orchestrator.TriggerManualListenOnceAsync();

        string wakePhraseLabel = string.IsNullOrWhiteSpace(s.WakePhrase) ? "activate" : s.WakePhrase;
        var wakeModeItem = new MenuItem
        {
            Header = $"Wake Word (\"{wakePhraseLabel}\")",
            IsCheckable = true,
            IsChecked = s.ActivationMode == VoiceActivationMode.WakeWordOnly
        };
        wakeModeItem.Click += (_, _) => SetActivationModeFromTray(VoiceActivationMode.WakeWordOnly);

        var pttModeItem = new MenuItem
        {
            Header = "Push-to-Talk Only (Ctrl+Alt+Space)",
            IsCheckable = true,
            IsChecked = s.ActivationMode == VoiceActivationMode.PushToTalkOnly
        };
        pttModeItem.Click += (_, _) => SetActivationModeFromTray(VoiceActivationMode.PushToTalkOnly);

        var continuousModeItem = new MenuItem
        {
            Header = "Continuous Listening (Always On)",
            IsCheckable = true,
            IsChecked = s.ActivationMode == VoiceActivationMode.Continuous
        };
        continuousModeItem.Click += (_, _) => SetActivationModeFromTray(VoiceActivationMode.Continuous);

        var actItem = new MenuItem { Header = "Act Mode (Desktop Control)", IsCheckable = true, IsChecked = s.Mode == AgentMode.Act };
        actItem.Click += (_, _) => _orchestrator.SetMode(AgentMode.Act);

        var guideItem = new MenuItem { Header = "Guide Mode (Overlay Coaching Only)", IsCheckable = true, IsChecked = s.Mode == AgentMode.Guide };
        guideItem.Click += (_, _) => _orchestrator.SetMode(AgentMode.Guide);

        var blueTheme = new MenuItem { Header = "Rasengan Classic Blue", IsCheckable = true, IsChecked = !string.Equals(s.OrbTheme, "MistralFlame", StringComparison.OrdinalIgnoreCase) };
        blueTheme.Click += (_, _) => SetOrbTheme("RasenganBlue");

        var flameTheme = new MenuItem { Header = "Kyuubi Mistral Flame", IsCheckable = true, IsChecked = string.Equals(s.OrbTheme, "MistralFlame", StringComparison.OrdinalIgnoreCase) };
        flameTheme.Click += (_, _) => SetOrbTheme("MistralFlame");

        var fastBrain = new MenuItem { Header = "Turbo Brain: mistral-small-latest (~470ms)", IsCheckable = true, IsChecked = s.VisionModel == "mistral-small-latest" };
        fastBrain.Click += (_, _) => SetQuickModel("mistral-small-latest");

        var ultraBrain = new MenuItem { Header = "Ultra-Turbo: ministral-8b-latest (~435ms)", IsCheckable = true, IsChecked = s.VisionModel == "ministral-8b-latest" };
        ultraBrain.Click += (_, _) => SetQuickModel("ministral-8b-latest");

        var frontierBrain = new MenuItem { Header = "Frontier Brain: mistral-5-flash (~640ms)", IsCheckable = true, IsChecked = s.VisionModel == "mistral-5-flash" };
        frontierBrain.Click += (_, _) => SetQuickModel("mistral-5-flash");

        var recenterItem = new MenuItem { Header = "Re-center Orb (Top Center)" };
        recenterItem.Click += (_, _) => DockTopCenter(clearSavedPosition: true);

        var clearItem = new MenuItem { Header = "Clear Overlays & Reset Session" };
        clearItem.Click += (_, _) =>
        {
            ErrorBannerCard.Visibility = Visibility.Collapsed;
            _orchestrator.ResetConversation();
        };

        var settingsItem = new MenuItem { Header = "Settings & Sub Usage…" };
        settingsItem.Click += (_, _) => OpenSettingsPopover();

        var quitItem = new MenuItem { Header = "Quit Rasengan" };
        quitItem.Click += (_, _) => _requestExit();

        menu.Items.Add(pttItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(wakeModeItem);
        menu.Items.Add(pttModeItem);
        menu.Items.Add(continuousModeItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(actItem);
        menu.Items.Add(guideItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(blueTheme);
        menu.Items.Add(flameTheme);
        menu.Items.Add(new Separator());
        menu.Items.Add(fastBrain);
        menu.Items.Add(ultraBrain);
        menu.Items.Add(frontierBrain);
        menu.Items.Add(new Separator());
        menu.Items.Add(recenterItem);
        menu.Items.Add(clearItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(quitItem);

        menu.PlacementTarget = OrbContainer;
        menu.IsOpen = true;
    }

    private void SetOrbTheme(string theme)
    {
        RasenganSettings updated = _orchestrator.CurrentSettings;
        updated.OrbTheme = theme;
        _orchestrator.UpdateSettings(updated);
        RasenganOrb.SetVisualState(_orchestrator.CurrentPhase, updated.Mode, _orchestrator.IsVoiceListening, theme);
    }

    private void SetQuickModel(string modelId)
    {
        RasenganSettings updated = _orchestrator.CurrentSettings;
        updated.VisionModel = modelId;
        _orchestrator.UpdateSettings(updated);
    }

    private void OnDismissErrorBannerClick(object sender, RoutedEventArgs e)
    {
        ErrorBannerCard.Visibility = Visibility.Collapsed;
        UpdateWindowClickThroughState();
    }

    private void OnApproveApprovalClick(object sender, RoutedEventArgs e) =>
        _orchestrator.ResolveApproval(true);

    private void OnDenyApprovalClick(object sender, RoutedEventArgs e) =>
        _orchestrator.ResolveApproval(false);

    private void OnOnboardingKeyPasswordChanged(object sender, RoutedEventArgs e)
    {
        OnboardingKeyPlaceholder.Visibility = string.IsNullOrEmpty(OnboardingKeyBox.Password)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OnOnboardingKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ConnectFromOnboardingAsync(OnboardingKeyBox.Password.Trim());
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CollapseOnboardingOrb();
        }
    }

    private void OnOnboardingOpenConsoleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(MistralApiKeysUrl) { UseShellExecute = true });
            OnboardingGetKeyBtn.Content = "✓ Browser Opened — Copy Key";
            OnboardingGetKeyBtn.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            OnboardingStatusText.Text = "Copy your new key at Mistral, then click 'Paste & Go'!";
            OnboardingStatusText.Foreground = new SolidColorBrush(Color.FromRgb(56, 224, 255));
        }
        catch (Exception ex)
        {
            OnboardingStatusText.Text = $"Could not open browser: {ex.Message}";
            OnboardingStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        }
    }

    private async void OnOnboardingPasteConnectClick(object sender, RoutedEventArgs e)
    {
        string key = string.Empty;
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                key = System.Windows.Clipboard.GetText().Trim();
            }
        }
        catch
        {
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            key = OnboardingKeyBox.Password.Trim();
        }

        await ConnectFromOnboardingAsync(key);
    }

    private async void OnOnboardingManualConnectClick(object sender, RoutedEventArgs e) =>
        await ConnectFromOnboardingAsync(OnboardingKeyBox.Password.Trim());

    private async Task ConnectFromOnboardingAsync(string candidateKey)
    {
        if (string.IsNullOrWhiteSpace(candidateKey) ||
            candidateKey.Length < 12 ||
            candidateKey.Contains(' ') ||
            candidateKey.Contains('\n'))
        {
            OnboardingStatusText.Text = "Copy your key from Mistral or paste it above first.";
            OnboardingStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return;
        }

        OnboardingPasteConnectBtn.IsEnabled = false;
        OnboardingManualConnectBtn.IsEnabled = false;
        OnboardingBillingBtn.Visibility = Visibility.Collapsed;
        OnboardingStatusText.Text = "Verifying with Mistral AI…";
        OnboardingStatusText.Foreground = new SolidColorBrush(Color.FromRgb(56, 224, 255));

        try
        {
            ConnectionCheckResult result = await _orchestrator.VerifyConnectionAsync(candidateKey);
            if (!result.Ok)
            {
                OnboardingStatusText.Text = result.Summary;
                OnboardingStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                OnboardingBillingBtn.Visibility = result.IsBillingBlocked ||
                                                  result.Summary.Contains("402", StringComparison.Ordinal) ||
                                                  result.Summary.Contains("403", StringComparison.Ordinal)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                return;
            }

            RasenganSettings updated = _orchestrator.CurrentSettings;
            if (!result.HasRequestedVisionModel && !string.IsNullOrWhiteSpace(result.RecommendedModel))
            {
                updated.VisionModel = result.RecommendedModel;
            }

            _orchestrator.UpdateSettings(updated, candidateKey);
            OnboardingKeyBox.Clear();
            LoadSettingsIntoUi();
            await _orchestrator.InitializeVoiceModeAsync();

            OnboardingStepsPanel.Visibility = Visibility.Collapsed;
            OnboardingSuccessDetail.Text =
                $"{updated.VisionModel} ready\nSay \"{_orchestrator.CurrentSettings.WakePhrase}\" anytime";
            OnboardingSuccessPanel.Visibility = Visibility.Visible;

            // Smoothly shrink the giant Rasengan sphere back into the sleek click-through floating orb!
            _ = Task.Delay(1650).ContinueWith(_ => Dispatcher.BeginInvoke(CollapseOnboardingOrb));
        }
        finally
        {
            OnboardingPasteConnectBtn.IsEnabled = true;
            OnboardingManualConnectBtn.IsEnabled = true;
        }
    }

    private void CollapseOnboardingOrb()
    {
        if (!_isSetupOrbExpanded)
        {
            return;
        }

        _isSetupOrbExpanded = false;
        RasenganOrb.SetSetupMode(false);
        AnimateOrbMorph(expanded: false);
    }

    private void OnCloseOnboardingClick(object sender, RoutedEventArgs e) =>
        CollapseOnboardingOrb();

    private void OnOpenOnboardingFromSettingsClick(object sender, RoutedEventArgs e) =>
        OpenOnboardingGuide();

    private void OnOpenMistralConsoleClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(MistralApiKeysUrl) { UseShellExecute = true });
            ConnectionTestResultText.Text = "Browser opened — create & copy a key, then click '2. Paste & Connect'.";
            ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(56, 224, 255));
        }
        catch (Exception ex)
        {
            ConnectionTestResultText.Text = $"Could not open browser: {ex.Message}";
            ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        }
    }

    private async void OnPasteAndConnectClick(object sender, RoutedEventArgs e)
    {
        string clipboardKey = string.Empty;
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                clipboardKey = System.Windows.Clipboard.GetText().Trim();
            }
        }
        catch
        {
        }

        if (string.IsNullOrWhiteSpace(clipboardKey) && !string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            clipboardKey = ApiKeyBox.Password.Trim();
        }

        if (string.IsNullOrWhiteSpace(clipboardKey) || clipboardKey.Length < 12 || clipboardKey.Contains(' ') || clipboardKey.Contains('\n'))
        {
            ConnectionTestResultText.Text = "Copy your Mistral API key from console.mistral.ai/api-keys first, then click Paste & Connect.";
            ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return;
        }

        PasteAndConnectBtn.IsEnabled = false;
        TestConnectionBtn.IsEnabled = false;
        ConnectionTestResultText.Text = "Verifying Mistral connection…";
        ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(56, 224, 255));

        try
        {
            ConnectionCheckResult result = await _orchestrator.VerifyConnectionAsync(clipboardKey);
            if (!result.Ok)
            {
                ConnectionTestResultText.Text = result.Summary;
                ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
                return;
            }

            RasenganSettings updated = _orchestrator.CurrentSettings;
            if (!result.HasRequestedVisionModel && !string.IsNullOrWhiteSpace(result.RecommendedModel))
            {
                updated.VisionModel = result.RecommendedModel;
            }

            _orchestrator.UpdateSettings(updated, clipboardKey);
            ApiKeyBox.Clear();
            LoadSettingsIntoUi();
            ConnectionTestResultText.Text = result.Summary;
            ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            SettingsDrawer.Visibility = Visibility.Collapsed;
            UpdateWindowClickThroughState();
            await _orchestrator.InitializeVoiceModeAsync();
            ShowWhisperCaption($"Connected! Say \"{_orchestrator.CurrentSettings.WakePhrase}\" anytime.", persistent: false);
        }
        finally
        {
            PasteAndConnectBtn.IsEnabled = true;
            TestConnectionBtn.IsEnabled = true;
        }
    }

    private async void OnClearApiKeyClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.UpdateSettings(_orchestrator.CurrentSettings, newApiKey: string.Empty);
        ApiKeyBox.Clear();
        await _orchestrator.ArmStandbyAsync("Signed out — click '1. Sign in to Mistral' to connect");
        LoadSettingsIntoUi();
        ConnectionTestResultText.Text = "Local Mistral key cleared from this PC.";
        ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
    }

    private void OnOpenBillingClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(MistralBillingUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void OnResetUsageClick(object sender, RoutedEventArgs e) =>
        _orchestrator.ResetLocalUsageCounters();

    private async void OnTestConnectionClick(object sender, RoutedEventArgs e)
    {
        TestConnectionBtn.IsEnabled = false;
        ConnectionTestResultText.Text = "Testing Mistral connection…";
        ConnectionTestResultText.Foreground = new SolidColorBrush(Color.FromRgb(56, 224, 255));

        try
        {
            string? enteredKey = string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? null : ApiKeyBox.Password;
            ConnectionCheckResult result = await _orchestrator.VerifyConnectionAsync(enteredKey);
            ConnectionTestResultText.Text = result.Summary;
            ConnectionTestResultText.Foreground = new SolidColorBrush(result.Ok
                ? Color.FromRgb(52, 211, 153)
                : Color.FromRgb(248, 113, 113));
        }
        finally
        {
            TestConnectionBtn.IsEnabled = true;
        }
    }

    private VoiceActivationMode GetSelectedActivationModeFromUi() =>
        ModeContinuousRadio.IsChecked == true
            ? VoiceActivationMode.Continuous
            : ModePttRadio.IsChecked == true
                ? VoiceActivationMode.PushToTalkOnly
                : VoiceActivationMode.WakeWordOnly;

    private void UpdateActivationModeUiState(VoiceActivationMode mode)
    {
        WakePhraseBox.IsEnabled = mode == VoiceActivationMode.WakeWordOnly;
        string phrase = string.IsNullOrWhiteSpace(WakePhraseBox.Text) ? "activate" : WakePhraseBox.Text.Trim();
        ActivationModeHintText.Text = mode switch
        {
            VoiceActivationMode.WakeWordOnly => $"Zero recording/screenshots before \"{phrase}\" · Hold Ctrl+Alt+Space anytime",
            VoiceActivationMode.PushToTalkOnly => "Wake word OFF (zero standby mic) · Hold Ctrl+Alt+Space to speak",
            _ => "Always listening hands-free · Auto-sleeps after 12s quiet (0 usage) + instant voice wake"
        };
    }

    private void OnVoiceModeRadioChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingWakeUi)
        {
            return;
        }

        UpdateActivationModeUiState(GetSelectedActivationModeFromUi());
    }

    private async void OnPushToTalkNowClick(object sender, RoutedEventArgs e)
    {
        SettingsDrawer.Visibility = Visibility.Collapsed;
        UpdateWindowClickThroughState();
        await _orchestrator.TriggerManualListenOnceAsync();
    }

    private void OnCloseSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsDrawer.Visibility = Visibility.Collapsed;
        UpdateWindowClickThroughState();
    }

    private async void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        RasenganSettings updated = _orchestrator.CurrentSettings;
        if (ModeCombo.SelectedItem is AgentMode m) updated.Mode = m;
        if (VisionModelCombo.SelectedItem is string vm) updated.VisionModel = vm;
        if (ReasoningEffortCombo.SelectedItem is string re) updated.ReasoningEffort = re;
        if (VoiceCombo.SelectedItem is string v) updated.VoiceId = v;
        if (OrbThemeCombo.SelectedItem is string th) updated.OrbTheme = th;
        if (MonitorCombo.SelectedIndex >= 0) updated.MonitorIndex = MonitorCombo.SelectedIndex;
        updated.ActivationMode = GetSelectedActivationModeFromUi();
        updated.HandsFreeVoiceEnabled = updated.ActivationMode == VoiceActivationMode.Continuous;

        string phrase = WakePhraseBox.Text.Trim();
        updated.WakePhrase = string.IsNullOrWhiteSpace(phrase) ? "activate" : phrase;

        updated.SubscriptionOnlyMode = SubOnlyCheck.IsChecked == true;
        updated.LocalMonthlyTokenCap = long.TryParse(MonthlyTokenCapBox.Text.Trim(), out long cap) && cap > 0 ? cap : 0;
        updated.ShowShortChat = ShowShortChatCheck.IsChecked == true;
        updated.VoiceOutputEnabled = VoiceOutputCheck.IsChecked == true;
        updated.VisibleInObs = VisibleInObsCheck.IsChecked == true;
        updated.HeadphonesFullDuplex = HeadphonesCheck.IsChecked == true;
        updated.RequireApprovalForRiskyActions = ApprovalGateCheck.IsChecked == true;
        updated.ShowScreenAura = ScreenAuraCheck.IsChecked == true;
        updated.ShowAgentCursor = SmoothGlideCheck.IsChecked == true;
        updated.AnimateCursorGlide = false;

        string? enteredKey = string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? null : ApiKeyBox.Password;
        bool hadApiKeyBefore = !string.IsNullOrWhiteSpace(_secretStore.LoadApiKey());
        _orchestrator.UpdateSettings(updated, enteredKey);
        SyncSideStatusMonitor();
        if (!updated.ShowShortChat)
        {
            _sideStatusWindow.HideImmediately();
        }
        RasenganOrb.SetVisualState(_orchestrator.CurrentPhase, updated.Mode, _orchestrator.IsVoiceListening, updated.OrbTheme);
        ApiKeyBox.Clear();
        SettingsDrawer.Visibility = Visibility.Collapsed;
        UpdateWindowClickThroughState();

        if ((!hadApiKeyBefore && !string.IsNullOrWhiteSpace(_secretStore.LoadApiKey())) ||
            (!_orchestrator.IsVoiceListening && !_orchestrator.IsWakeWordArmed && !string.IsNullOrWhiteSpace(_secretStore.LoadApiKey())))
        {
            await _orchestrator.InitializeVoiceModeAsync();
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExiting)
        {
            // Never let stray Alt+F4 destroy or permanently hide the floating orb!
            e.Cancel = true;
            EnforceOrbAlwaysVisibleAndOnTop(forceTopMost: true);
        }
    }

    public void DetachEvents()
    {
        _isExiting = true;
        _topmostGuardTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        RasenganOrb.StopAnimation();
        _sideStatusWindow.PrepareForClose();
        _sideStatusWindow.Close();
        _orchestrator.StatusChanged -= OnStatusChanged;
        _orchestrator.ApprovalChanged -= OnApprovalChanged;
        _orchestrator.UsageChanged -= OnUsageChanged;
        _orchestrator.ActivityLogged -= OnActivityLogged;
        _orchestrator.ChatMessagePosted -= OnChatMessagePosted;
    }
}
