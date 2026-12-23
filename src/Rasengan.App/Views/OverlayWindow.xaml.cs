using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;
using Rasengan.Windows.Native;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;

namespace Rasengan.App.Views;

public partial class OverlayWindow : Window, IOverlayPresenter
{
    private readonly Dictionary<string, OverlayAnnotation> _annotations = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _cleanupTimer;
    private MonitorBounds _monitor = new(0, "PRIMARY", 0, 0, 1920, 1080, 1.0, true);
    private bool _excludeFromCapture;

    public OverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyClickThroughAndCaptureExclusion(hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
        };

        _cleanupTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _cleanupTimer.Tick += (_, _) => PruneExpiredAnnotations();
        _cleanupTimer.Start();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.ApplyClickThroughAndCaptureExclusion(hwnd, clickThrough: true, excludeFromCapture: _excludeFromCapture);
        PositionOnMonitor(_monitor);
    }

    public void SetCaptureExclusion(bool excludeFromCapture)
    {
        _excludeFromCapture = excludeFromCapture;
        Dispatcher.BeginInvoke(() =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.SetCaptureExclusion(hwnd, excludeFromCapture);
        });
    }

    public void SetActiveMonitor(MonitorBounds monitor)
    {
        _monitor = monitor;
        Dispatcher.BeginInvoke(() => PositionOnMonitor(monitor));
    }

    public void SetAuraState(AgentPhase phase, AgentMode mode, bool showAura)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool active = showAura && phase is AgentPhase.Listening or AgentPhase.Thinking or AgentPhase.Acting or AgentPhase.AwaitingApproval;

            Color c1, c2, c3;
            if (phase == AgentPhase.AwaitingApproval)
            {
                c1 = Color.FromRgb(239, 68, 68);
                c2 = Color.FromRgb(251, 146, 60);
                c3 = Color.FromRgb(220, 38, 38);
            }
            else if (mode == AgentMode.Guide)
            {
                c1 = Color.FromRgb(34, 211, 238);
                c2 = Color.FromRgb(56, 189, 248);
                c3 = Color.FromRgb(14, 165, 233);
            }
            else
            {
                c1 = Color.FromRgb(255, 112, 0);
                c2 = Color.FromRgb(255, 176, 32);
                c3 = Color.FromRgb(255, 69, 0);
            }

            AuraStop1.Color = c1;
            AuraStop2.Color = c2;
            AuraStop3.Color = c3;
            AuraGlowEffect.Color = c1;

            if (active && EdgeAuraBorder.Visibility != Visibility.Visible)
            {
                EdgeAuraBorder.Visibility = Visibility.Visible;
            }

            double targetOpacity = active ? (phase == AgentPhase.Acting ? 0.92 : 0.62) : 0.0;
            var anim = new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(220));
            if (!active)
            {
                anim.Completed += (_, _) =>
                {
                    if (EdgeAuraBorder.Opacity <= 0.02)
                    {
                        EdgeAuraBorder.Visibility = Visibility.Collapsed;
                    }
                };
            }

            EdgeAuraBorder.BeginAnimation(OpacityProperty, anim);
        });
    }

    public void SetAgentCursor(int physicalX, int physicalY, bool visible)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (!visible)
            {
                MistralCursorRoot.Visibility = Visibility.Collapsed;
                return;
            }

            (double dipX, double dipY) = PhysicalToOverlayDip(physicalX, physicalY);
            // Pointer tip is anchored at local (12, 12) inside MistralCursorRoot so glow never clips at screen edges
            MistralCursorTransform.X = dipX - 12.0;
            MistralCursorTransform.Y = dipY - 12.0;
            MistralCursorRoot.Opacity = 1.0;
            if (MistralCursorRoot.Visibility != Visibility.Visible)
            {
                MistralCursorRoot.Visibility = Visibility.Visible;
            }
        });
    }

    public void TriggerClickRipple(int physicalX, int physicalY, string accentHex = "#00E5FF")
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            (double dipX, double dipY) = PhysicalToOverlayDip(physicalX, physicalY);
            Color accent = ParseColor(accentHex, Color.FromRgb(0, 229, 255));

            var ripple = new Ellipse
            {
                Width = 12,
                Height = 12,
                Stroke = new SolidColorBrush(accent),
                StrokeThickness = 2.6,
                Fill = new SolidColorBrush(Color.FromArgb(64, accent.R, accent.G, accent.B)),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1)
            };

            Canvas.SetLeft(ripple, dipX - 6);
            Canvas.SetTop(ripple, dipY - 6);
            EffectsCanvas.Children.Add(ripple);

            var duration = TimeSpan.FromMilliseconds(280);
            var scaleAnim = new DoubleAnimation(1.0, 4.2, duration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var opacityAnim = new DoubleAnimation(0.95, 0.0, duration)
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            opacityAnim.Completed += (_, _) => EffectsCanvas.Children.Remove(ripple);

            var transform = (ScaleTransform)ripple.RenderTransform;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            ripple.BeginAnimation(OpacityProperty, opacityAnim);
        });
    }

    public void AddOrUpdateAnnotation(OverlayAnnotation annotation)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _annotations[annotation.Id] = annotation;
            RebuildAnnotationsVisual();
        });
    }

    public void ClearAnnotations()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _annotations.Clear();
            AnnotationCanvas.Children.Clear();
            SpotlightPath.Visibility = Visibility.Collapsed;
            SpotlightPath.Data = null;
        });
    }

    private void PositionOnMonitor(MonitorBounds monitor)
    {
        double scale = Math.Max(0.5, monitor.DpiScale);
        Left = monitor.Left / scale;
        Top = monitor.Top / scale;
        Width = monitor.Width / scale;
        Height = monitor.Height / scale;
    }

    private (double DipX, double DipY) PhysicalToOverlayDip(int physicalX, int physicalY)
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        return ((physicalX - _monitor.Left) / scale, (physicalY - _monitor.Top) / scale);
    }

    private void PruneExpiredAnnotations()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<string>? expired = null;

        foreach ((string id, OverlayAnnotation ann) in _annotations)
        {
            if (ann.ExpiresAtUtc.HasValue && ann.ExpiresAtUtc.Value <= now)
            {
                expired ??= new List<string>();
                expired.Add(id);
            }
        }

        if (expired is not null)
        {
            foreach (string id in expired)
            {
                _annotations.Remove(id);
            }

            RebuildAnnotationsVisual();
        }
    }

    private void RebuildAnnotationsVisual()
    {
        AnnotationCanvas.Children.Clear();
        SpotlightPath.Visibility = Visibility.Collapsed;
        SpotlightPath.Data = null;

        double scale = Math.Max(0.5, _monitor.DpiScale);

        foreach (OverlayAnnotation ann in _annotations.Values)
        {
            Color accent = ParseColor(ann.AccentHex, Color.FromRgb(255, 112, 0));
            var accentBrush = new SolidColorBrush(accent);
            (double x, double y) = PhysicalToOverlayDip(ann.X, ann.Y);
            double w = Math.Max(18, ann.Width / scale);
            double h = Math.Max(18, ann.Height / scale);

            switch (ann.Kind)
            {
                case AnnotationKind.Spotlight:
                {
                    var fullRect = new RectangleGeometry(new Rect(0, 0, Width, Height));
                    var holeRect = new RectangleGeometry(new Rect(x, y, w, h), 10, 10);
                    SpotlightPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, fullRect, holeRect);
                    SpotlightPath.Visibility = Visibility.Visible;
                    DrawHighlightBox(x, y, w, h, accent, accentBrush, ann.Label, ann.BadgeNumber);
                    break;
                }

                case AnnotationKind.Arrow:
                {
                    (double tx, double ty) = ann.TargetX.HasValue && ann.TargetY.HasValue
                        ? PhysicalToOverlayDip(ann.TargetX.Value, ann.TargetY.Value)
                        : (x + w, y + h);
                    DrawArrow(x, y, tx, ty, accent, accentBrush, ann.Label, ann.BadgeNumber);
                    break;
                }

                case AnnotationKind.Callout:
                {
                    DrawCalloutBubble(x, y, accent, accentBrush, ann.Label ?? "Look here", ann.BadgeNumber);
                    break;
                }

                default:
                {
                    DrawHighlightBox(x, y, w, h, accent, accentBrush, ann.Label, ann.BadgeNumber);
                    break;
                }
            }
        }
    }

    private void DrawHighlightBox(
        double x,
        double y,
        double w,
        double h,
        Color accent,
        SolidColorBrush accentBrush,
        string? label,
        int? badgeNumber)
    {
        var border = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(10),
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(3),
            Background = new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B)),
            Effect = new DropShadowEffect
            {
                Color = accent,
                BlurRadius = 18,
                ShadowDepth = 0,
                Opacity = 0.85
            }
        };

        Canvas.SetLeft(border, x);
        Canvas.SetTop(border, y);
        AnnotationCanvas.Children.Add(border);

        if (!string.IsNullOrWhiteSpace(label) || badgeNumber.HasValue)
        {
            double chipY = y >= 42 ? y - 36 : y + h + 8;
            DrawCalloutBubble(x, chipY, accent, accentBrush, label ?? $"Step {badgeNumber}", badgeNumber);
        }
    }

    private void DrawArrow(
        double startX,
        double startY,
        double tipX,
        double tipY,
        Color accent,
        SolidColorBrush accentBrush,
        string? label,
        int? badgeNumber)
    {
        var line = new Line
        {
            X1 = startX,
            Y1 = startY,
            X2 = tipX,
            Y2 = tipY,
            Stroke = accentBrush,
            StrokeThickness = 3.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect { Color = accent, BlurRadius = 12, ShadowDepth = 0, Opacity = 0.9 }
        };
        AnnotationCanvas.Children.Add(line);

        // Arrowhead polygon at tip
        double angle = Math.Atan2(tipY - startY, tipX - startX);
        const double headLen = 15.0;
        const double spread = 0.45;
        var p1 = new Point(tipX - headLen * Math.Cos(angle - spread), tipY - headLen * Math.Sin(angle - spread));
        var p2 = new Point(tipX - headLen * Math.Cos(angle + spread), tipY - headLen * Math.Sin(angle + spread));

        var head = new Polygon
        {
            Points = [new Point(tipX, tipY), p1, p2],
            Fill = accentBrush
        };
        AnnotationCanvas.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(label) || badgeNumber.HasValue)
        {
            DrawCalloutBubble(Math.Max(12, startX - 24), Math.Max(12, startY - 36), accent, accentBrush, label ?? string.Empty, badgeNumber);
        }
    }

    private void DrawCalloutBubble(
        double x,
        double y,
        Color accent,
        SolidColorBrush accentBrush,
        string label,
        int? badgeNumber)
    {
        var stack = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (badgeNumber.HasValue)
        {
            var badge = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Background = accentBrush,
                Margin = new Thickness(0, 0, 7, 0),
                Child = new TextBlock
                {
                    Text = badgeNumber.Value.ToString(),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = 11,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            stack.Children.Add(badge);
        }

        if (!string.IsNullOrWhiteSpace(label))
        {
            stack.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = Brushes.White,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                MaxWidth = 340,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var bubble = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(236, 14, 17, 23)),
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 5, 10, 5),
            Child = stack,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.65
            }
        };

        Canvas.SetLeft(bubble, Math.Clamp(x, 12, Math.Max(12, Width - 260)));
        Canvas.SetTop(bubble, Math.Clamp(y, 12, Math.Max(12, Height - 60)));
        AnnotationCanvas.Children.Add(bubble);
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
            {
                return c;
            }
        }
        catch
        {
        }

        return fallback;
    }

    protected override void OnClosed(EventArgs e)
    {
        _cleanupTimer.Stop();
        base.OnClosed(e);
    }
}
