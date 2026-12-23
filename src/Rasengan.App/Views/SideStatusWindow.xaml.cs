using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Rasengan.Core.Models;
using Rasengan.Windows.Native;
using Color = System.Windows.Media.Color;

namespace Rasengan.App.Views;

/// <summary>
/// Pure Apple-style floating left-middle typography — zero box, zero background, zero clutter.
/// Smoothly types Rasengan's short answer character-by-character and dissolves away cleanly.
/// 100% click-through, OBS-visible, and TopMost-protected.
/// </summary>
public partial class SideStatusWindow : Window
{
    private static readonly SolidColorBrush TextWhite = Freeze(Color.FromRgb(251, 253, 254));
    private static readonly SolidColorBrush TextErrorSoft = Freeze(Color.FromRgb(255, 196, 196));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly DispatcherTimer _typeTimer;
    private readonly DispatcherTimer _hideTimer;
    private readonly Stopwatch _typeClock = new();
    private nint _hwnd;
    private bool _excludeFromCapture;
    private bool _closing;
    private string _fullTargetText = string.Empty;
    private int _typedLength;
    private bool _pendingPersistent;
    private double _pendingHoldSeconds = 5.5;
    private MonitorBounds _monitor = new(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true);

    public SideStatusWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
        };

        _typeTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(8)
        };
        _typeTimer.Tick += OnTypeCharacterTick;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.5) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            FadeOutAndHide();
        };
    }

    public void SetMonitor(MonitorBounds monitor)
    {
        _monitor = monitor;
        Dispatcher.BeginInvoke(DockLeftMiddle);
    }

    public void SetCaptureExclusion(bool excludeFromCapture)
    {
        _excludeFromCapture = excludeFromCapture;
        Dispatcher.BeginInvoke(() =>
        {
            if (_hwnd != nint.Zero)
            {
                Win32Interop.SetCaptureExclusion(_hwnd, excludeFromCapture);
            }
        });
    }

    public void ShowOneLiner(
        string text,
        AgentPhase phase,
        string orbTheme,
        bool persistent = false,
        double durationSeconds = 5.5)
    {
        if (_closing)
        {
            return;
        }

        string clean = CleanAnswerLine(text);
        if (string.IsNullOrEmpty(clean))
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_closing)
            {
                return;
            }

            _typeTimer.Stop();
            _hideTimer.Stop();

            bool isError = phase is AgentPhase.Error or AgentPhase.AwaitingApproval;
            LineText.Foreground = isError ? TextErrorSoft : TextWhite;

            _fullTargetText = clean;
            _typedLength = 0;
            _pendingPersistent = persistent;
            _pendingHoldSeconds = Math.Clamp(durationSeconds, 2.5, 12.0);
            LineText.Text = string.Empty;

            if (!IsVisible)
            {
                Show();
            }

            if (_hwnd == nint.Zero)
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
            }

            // Anchor top-left ONCE before typing starts so text never jumps vertically as characters wrap
            DockLeftMiddle();
            Win32Interop.EnsureTopMostNoActivate(_hwnd, force: true);

            TextRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

            _typeClock.Restart();
            _typeTimer.Interval = TimeSpan.FromMilliseconds(10);
            _typeTimer.Start();
            // Emit first character immediately for zero-lag response
            OnTypeCharacterTick(null, EventArgs.Empty);
        });
    }

    private void OnTypeCharacterTick(object? sender, EventArgs e)
    {
        if (_closing)
        {
            _typeTimer.Stop();
            return;
        }

        if (_typedLength < _fullTargetText.Length)
        {
            // Wall-clock driven (~140 chars/sec, ~7ms per char) so typing stays ultra-snappy (~150-200ms per short answer)
            // regardless of Windows 15.6ms default DispatcherTimer granularity!
            int desired = Math.Clamp((int)(_typeClock.Elapsed.TotalMilliseconds / 7.0) + 1, _typedLength + 1, _fullTargetText.Length);
            _typedLength = desired;
            LineText.Text = _fullTargetText[.._typedLength];
            return;
        }

        _typeTimer.Stop();

        if (!_pendingPersistent)
        {
            _hideTimer.Interval = TimeSpan.FromSeconds(_pendingHoldSeconds);
            _hideTimer.Start();
        }
    }

    public void HideImmediately()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _typeTimer.Stop();
            _hideTimer.Stop();
            TextRoot.BeginAnimation(OpacityProperty, null);
            TextRoot.Opacity = 0.0;
            LineText.Text = string.Empty;
            if (IsVisible)
            {
                Hide();
            }
        });
    }

    public void EnsureTopMostIfVisible()
    {
        if (!_closing && IsVisible && _hwnd != nint.Zero)
        {
            Win32Interop.EnsureTopMostNoActivate(_hwnd, force: false);
        }
    }

    public void PrepareForClose()
    {
        _closing = true;
        _typeTimer.Stop();
        _hideTimer.Stop();
    }

    private void FadeOutAndHide()
    {
        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            if (TextRoot.Opacity <= 0.02 && IsVisible)
            {
                LineText.Text = string.Empty;
                Hide();
            }
        };
        TextRoot.BeginAnimation(OpacityProperty, anim);
    }

    private void DockLeftMiddle()
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        double monLeft = _monitor.Left / scale;
        double monTop = _monitor.Top / scale;
        double monH = _monitor.Height / scale;

        Left = monLeft + 24.0;
        Top = monTop + Math.Max(100.0, monH * 0.44);
    }

    private static string CleanAnswerLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string single = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (single.Contains("  ", StringComparison.Ordinal))
        {
            single = single.Replace("  ", " ", StringComparison.Ordinal);
        }

        if (single.Length > 120)
        {
            single = string.Concat(single.AsSpan(0, 117).TrimEnd(), "…");
        }

        return single;
    }
}
