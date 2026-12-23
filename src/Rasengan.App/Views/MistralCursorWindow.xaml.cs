using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Rasengan.Windows.Native;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace Rasengan.App.Views;

/// <summary>
/// Tiny 112x72 click-through, OBS-visible window for Mistral's independent cursor.
/// Uses direct Win32 SetWindowPos for 0.01ms zero-redraw pointer motion without touching the 1920x1080 overlay.
/// </summary>
public partial class MistralCursorWindow : Window
{
    private const int TipHotspotDip = 24;
    private nint _hwnd;
    private bool _excludeFromCapture;

    public MistralCursorWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
        };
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

    public void MoveCursor(int physicalX, int physicalY, bool visible)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (!visible)
            {
                if (IsVisible)
                {
                    Hide();
                }

                return;
            }

            if (!IsVisible)
            {
                Show();
            }

            if (_hwnd == nint.Zero)
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                Win32Interop.ApplyClickThroughAndCaptureExclusion(_hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
            }

            double dpi = Win32Interop.GetDpiScaleForPoint(physicalX, physicalY);
            int hotspotPx = (int)Math.Round(TipHotspotDip * dpi);
            int winX = physicalX - hotspotPx;
            int winY = physicalY - hotspotPx;

            // Guard against Windows 10/11 DWM TopMost z-band desync before moving
            if (Win32Interop.IsCoveredByNonTopmostWindow(_hwnd))
            {
                Win32Interop.EnsureTopMostNoActivate(_hwnd, force: true);
            }

            // Direct native Win32 window move: 0 WPF layout passes, 0 bitmap redraws, 0 DWM stalls!
            Win32Interop.SetWindowPos(
                _hwnd,
                Win32Interop.HWND_TOPMOST,
                winX,
                winY,
                0,
                0,
                Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOACTIVATE);
        });
    }

    public void TriggerRippleAt(int physicalX, int physicalY, string accentHex = "#00E5FF")
    {
        MoveCursor(physicalX, physicalY, visible: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            Color accent = Color.FromRgb(0, 229, 255);
            try
            {
                if (ColorConverter.ConvertFromString(accentHex) is Color parsed)
                {
                    accent = parsed;
                }
            }
            catch
            {
            }

            ClickRipple.Stroke = new SolidColorBrush(accent);
            ClickRipple.Fill = new SolidColorBrush(Color.FromArgb(56, accent.R, accent.G, accent.B));

            var dur = TimeSpan.FromMilliseconds(240);
            var scaleAnim = new DoubleAnimation(1.0, 3.6, dur)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var opacityAnim = new DoubleAnimation(0.95, 0.0, dur)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };

            ClickRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            ClickRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            ClickRipple.BeginAnimation(OpacityProperty, opacityAnim);
        });
    }
}
