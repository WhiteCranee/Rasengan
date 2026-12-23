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
/// Clean big-font AI answer display floating on the left-middle side of the screen
/// (e.g. "I did it.", "Can't do that.", "What should I do?").
/// Zero chat window, zero "Listening"/"Thinking" noise, 100% click-through, OBS-visible, and TopMost-protected.
/// </summary>
public partial class SideStatusWindow : Window
{
    private static readonly SolidColorBrush BarCyan = Freeze(Color.FromRgb(56, 232, 255));
    private static readonly SolidColorBrush BarRed = Freeze(Color.FromRgb(248, 113, 113));
    private static readonly SolidColorBrush BarOrange = Freeze(Color.FromRgb(255, 152, 42));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly DispatcherTimer _hideTimer;
    private nint _hwnd;
    private bool _excludeFromCapture;
    private bool _closing;
    private MonitorBounds _monitor = new(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true);

    public SideStatusWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
        };
        SizeChanged += (_, _) => DockLeftMiddle();

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6.0) };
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
        double durationSeconds = 6.0)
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

            bool isError = phase is AgentPhase.Error or AgentPhase.AwaitingApproval;
            bool isFlame = string.Equals(orbTheme, "MistralFlame", StringComparison.OrdinalIgnoreCase);

            AccentBar.Background = isError
                ? BarRed
                : isFlame ? BarOrange : BarCyan;

            LineText.Text = clean;

            if (!IsVisible)
            {
                Show();
            }

            if (_hwnd == nint.Zero)
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
            }

            UpdateLayout();
            DockLeftMiddle();
            Win32Interop.EnsureTopMostNoActivate(_hwnd, force: true);

            OneLinerRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));

            _hideTimer.Stop();
            if (!persistent)
            {
                _hideTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(durationSeconds, 2.0, 12.0));
                _hideTimer.Start();
            }
        });
    }

    public void HideImmediately()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _hideTimer.Stop();
            OneLinerRoot.BeginAnimation(OpacityProperty, null);
            OneLinerRoot.Opacity = 0.0;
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
        _hideTimer.Stop();
    }

    private void FadeOutAndHide()
    {
        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(260));
        anim.Completed += (_, _) =>
        {
            if (OneLinerRoot.Opacity <= 0.02 && IsVisible)
            {
                Hide();
            }
        };
        OneLinerRoot.BeginAnimation(OpacityProperty, anim);
    }

    private void DockLeftMiddle()
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        double monLeft = _monitor.Left / scale;
        double monTop = _monitor.Top / scale;
        double monH = _monitor.Height / scale;

        double winH = ActualHeight > 0 ? ActualHeight : 64.0;
        Left = monLeft + 26.0;
        Top = monTop + Math.Max(80.0, (monH - winH) * 0.45);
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
