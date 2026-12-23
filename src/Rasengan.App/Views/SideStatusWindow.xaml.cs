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
/// Ultra-minimal side-of-screen one-liner status strip (e.g., "I did it.", "Can't do that.", "What should I do?").
/// Zero chat window, zero bubbles, 100% click-through, OBS-visible, and TopMost-protected.
/// </summary>
public partial class SideStatusWindow : Window
{
    private static readonly SolidColorBrush DotCyan = Freeze(Color.FromRgb(56, 232, 255));
    private static readonly SolidColorBrush DotGreen = Freeze(Color.FromRgb(52, 211, 153));
    private static readonly SolidColorBrush DotRed = Freeze(Color.FromRgb(248, 113, 113));
    private static readonly SolidColorBrush DotOrange = Freeze(Color.FromRgb(255, 152, 42));
    private static readonly SolidColorBrush BorderCyan = Freeze(Color.FromArgb(95, 56, 232, 255));
    private static readonly SolidColorBrush BorderRed = Freeze(Color.FromArgb(145, 239, 68, 68));
    private static readonly SolidColorBrush BorderOrange = Freeze(Color.FromArgb(120, 255, 140, 26));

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
        SizeChanged += (_, _) => DockRightEdge();

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            FadeOutAndHide();
        };
    }

    public void SetMonitor(MonitorBounds monitor)
    {
        _monitor = monitor;
        Dispatcher.BeginInvoke(DockRightEdge);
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
        double durationSeconds = 4.5)
    {
        if (_closing)
        {
            return;
        }

        string oneLine = ToCrispOneLiner(text);
        if (string.IsNullOrEmpty(oneLine))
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

            AccentDot.Fill = isError
                ? DotRed
                : phase == AgentPhase.Listening
                    ? DotGreen
                    : isFlame ? DotOrange : DotCyan;

            OneLinerRoot.BorderBrush = isError
                ? BorderRed
                : isFlame ? BorderOrange : BorderCyan;

            LineText.Text = oneLine;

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
            DockRightEdge();
            Win32Interop.EnsureTopMostNoActivate(_hwnd, force: true);

            OneLinerRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));

            _hideTimer.Stop();
            if (!persistent)
            {
                _hideTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(durationSeconds, 1.5, 12.0));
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
        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220));
        anim.Completed += (_, _) =>
        {
            if (OneLinerRoot.Opacity <= 0.02 && IsVisible)
            {
                Hide();
            }
        };
        OneLinerRoot.BeginAnimation(OpacityProperty, anim);
    }

    private void DockRightEdge()
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        double monLeft = _monitor.Left / scale;
        double monTop = _monitor.Top / scale;
        double monW = _monitor.Width / scale;
        double monH = _monitor.Height / scale;

        double winW = ActualWidth > 0 ? ActualWidth : 180.0;
        Left = monLeft + monW - winW - 22.0;
        Top = monTop + Math.Max(88.0, monH * 0.16);
    }

    private static string ToCrispOneLiner(string raw)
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

        if (single.Length > 64)
        {
            single = string.Concat(single.AsSpan(0, 61).TrimEnd(), "…");
        }

        return single;
    }
}
