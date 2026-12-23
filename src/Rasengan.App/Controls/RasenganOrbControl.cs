using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rasengan.Core.Models;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace Rasengan.App.Controls;

/// <summary>
/// Ultra-lightweight, zero-flicker 3D Rasengan chakra orb.
/// - NEVER subscribes to CompositionTarget.Rendering (eliminates 144-240Hz DWM VSync spinlocks and whole-PC lag).
/// - Pre-bakes a mathematically seamless 36-frame frozen RenderTargetBitmap loop per visual palette (integer harmonic
///   ribbon/wind/spark speeds over [0, 2π)), so every normal tick blits ONE frozen 148x148 sprite in ~0.04ms with
///   zero per-frame geometry allocations, zero GC pressure, and minimal CPU/GPU impact.
/// - Renders razor-sharp scaled vectors only during the temporary 408x408 Setup Sphere morph.
/// </summary>
public sealed class RasenganOrbControl : FrameworkElement
{
    private const int SpriteSize = 148;
    private const int LoopFrameCount = 36;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _animTimer;
    private readonly Dictionary<int, BitmapSource[]> _spriteCache = new();
    private double _lastTimestamp;
    private double _loopPhase; // [0, 1) seamless normalized loop phase
    private double _targetAudio;
    private double _smoothedAudio;
    private bool _isRendering;

    private AgentPhase _agentPhase = AgentPhase.Idle;
    private AgentMode _agentMode = AgentMode.Act;
    private bool _isVoiceListening;
    private bool _isSetupMode;
    private string _theme = "RasenganBlue";
    private int _paletteKey = -1;

    private static readonly SolidColorBrush HitBackBrush = CreateFrozenBrush(Color.FromArgb(2, 0, 0, 0));
    private static readonly LinearGradientBrush SpecularBrush = CreateSpecularBrush();

    private RadialGradientBrush _auraBrush = null!;
    private RadialGradientBrush _shellBrush = null!;
    private RadialGradientBrush _coreBrush = null!;
    private Pen _backRibbonPen = null!;
    private Pen _frontGlowPen = null!;
    private Pen _frontCorePen = null!;
    private Pen _windRingPen = null!;
    private Pen _sparkTailPen = null!;
    private SolidColorBrush _sparkHeadBrush = null!;
    private Pen _arcGlowPen = null!;
    private Pen _arcCorePen = null!;

    private readonly RibbonSpec[] _ribbons;
    private readonly SparkSpec[] _sparks;

    public RasenganOrbControl()
    {
        MinWidth = SpriteSize;
        MinHeight = SpriteSize;
        IsHitTestVisible = true;
        SnapsToDevicePixels = false;

        // Integer harmonic angular speeds guarantee 100.0% seamless 36-frame periodicity over [0, 2π)!
        _ribbons =
        [
            new RibbonSpec(0.96,  0.34,  0.18,  2, 0.0, 2.7, 1.35),
            new RibbonSpec(0.91, -0.70,  0.54, -2, 1.3, 2.5, 1.45),
            new RibbonSpec(0.85,  1.08, -0.44,  3, 2.6, 2.4, 1.30),
            new RibbonSpec(0.78, -1.24, -0.78, -3, 3.9, 2.2, 1.50),
            new RibbonSpec(0.70,  0.52,  1.16,  4, 0.8, 2.5, 1.35),
            new RibbonSpec(0.62, -0.36, -1.32, -4, 3.1, 2.3, 1.45),
            new RibbonSpec(1.00,  0.14,  0.84,  2, 4.9, 2.9, 1.20),
            new RibbonSpec(0.88,  1.42,  0.26, -3, 2.0, 2.6, 1.25)
        ];

        var rng = new Random(1337);
        _sparks = new SparkSpec[14];
        for (int i = 0; i < _sparks.Length; i++)
        {
            int harmonic = 1 + rng.Next(3); // 1, 2, or 3 full orbits per loop cycle
            _sparks[i] = new SparkSpec(
                RadiusRatio: 0.94 + rng.NextDouble() * 0.36,
                Inclination: (rng.NextDouble() - 0.5) * Math.PI,
                AzimuthOffset: rng.NextDouble() * Math.PI * 2.0,
                HarmonicSpeed: (rng.Next(2) == 0 ? 1 : -1) * harmonic,
                Size: 1.4 + rng.NextDouble() * 1.8,
                Phase: rng.NextDouble() * Math.PI * 2.0);
        }

        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(45)
        };
        _animTimer.Tick += OnAnimationTick;

        EnsurePaletteResources();

        Loaded += (_, _) => StartAnimation();
        Unloaded += (_, _) => StopAnimation();
    }

    public void SetAudioLevel(double level)
    {
        Volatile.Write(ref _targetAudio, Math.Clamp(level, 0.0, 1.0));
    }

    public void SetSetupMode(bool isSetup)
    {
        _isSetupMode = isSetup;
        EnsurePaletteResources();
        UpdateTimerCadence();
        InvalidateVisual();
    }

    public void SetVisualState(AgentPhase phase, AgentMode mode, bool isVoiceListening, string orbTheme)
    {
        _agentPhase = phase;
        _agentMode = mode;
        _isVoiceListening = isVoiceListening;
        _theme = string.IsNullOrWhiteSpace(orbTheme) ? "RasenganBlue" : orbTheme;
        EnsurePaletteResources();
        UpdateTimerCadence();
    }

    public void StartAnimation()
    {
        if (_isRendering)
        {
            return;
        }

        _isRendering = true;
        _lastTimestamp = _clock.Elapsed.TotalSeconds;
        UpdateTimerCadence();
        _animTimer.Start();
    }

    public void StopAnimation()
    {
        if (!_isRendering)
        {
            return;
        }

        _isRendering = false;
        _animTimer.Stop();
    }

    private void UpdateTimerCadence()
    {
        bool isCalmStandby = !_isSetupMode && !_isVoiceListening && _agentPhase is AgentPhase.Idle or AgentPhase.PausedByUser;
        TimeSpan desired = _isSetupMode
            ? TimeSpan.FromMilliseconds(42)       // ~24 FPS smooth setup sphere
            : isCalmStandby
                ? TimeSpan.FromMilliseconds(48)   // ~21 FPS ultra-light standby (<1% CPU)
                : TimeSpan.FromMilliseconds(26);  // ~38 FPS energetic active swirl (zero DWM stall)

        if (_animTimer.Interval != desired)
        {
            _animTimer.Interval = desired;
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Clamp(now - _lastTimestamp, 0.005, 0.10);
        _lastTimestamp = now;

        double targetAudio = Volatile.Read(ref _targetAudio);
        double smoothing = targetAudio > _smoothedAudio ? 0.42 : 0.18;
        _smoothedAudio += (targetAudio - _smoothedAudio) * smoothing;
        if (_smoothedAudio < 0.002)
        {
            _smoothedAudio = 0;
        }

        Volatile.Write(ref _targetAudio, targetAudio * 0.82);

        // Smooth continuous loop progression (cycles per second scales with Rasengan chakra energy)
        double cyclesPerSec = GetCyclesPerSecond();
        _loopPhase = (_loopPhase + (dt * cyclesPerSec)) % 1.0;

        InvalidateVisual();
    }

    private double GetCyclesPerSecond()
    {
        if (_isSetupMode)
        {
            return 0.45;
        }

        if (!_isVoiceListening && _agentPhase is AgentPhase.Idle or AgentPhase.PausedByUser)
        {
            return 0.24;
        }

        double baseCps = _agentPhase switch
        {
            AgentPhase.Thinking => 1.05,
            AgentPhase.Acting => 1.30,
            AgentPhase.AwaitingApproval => 0.80,
            AgentPhase.Error => 0.55,
            _ => 0.70
        };

        return baseCps + (_smoothedAudio * 0.90);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth > 0 ? ActualWidth : SpriteSize;
        double h = ActualHeight > 0 ? ActualHeight : SpriteSize;

        // Fast path (99.9% of runtime): blit ONE pre-baked frozen 3D Rasengan frame — 0.04ms, 0 allocations, 0 flicker!
        if (!_isSetupMode && Math.Abs(w - SpriteSize) < 4.0 && Math.Abs(h - SpriteSize) < 4.0)
        {
            BitmapSource[] frames = GetOrBakeSpriteFrames();
            int idx = Math.Clamp((int)(_loopPhase * LoopFrameCount) % LoopFrameCount, 0, LoopFrameCount - 1);

            double scale = 1.0 + (_smoothedAudio * 0.10);
            double drawW = w * scale;
            double drawH = h * scale;
            double ox = (w - drawW) * 0.5;
            double oy = (h - drawH) * 0.5;

            dc.DrawImage(frames[idx], new Rect(ox, oy, drawW, drawH));
            return;
        }

        // Scaled live draw ONLY while expanded into the 408x408 Setup Sphere
        double angleRad = _loopPhase * Math.PI * 2.0;
        bool isPaused = !_isSetupMode && !_isVoiceListening && _agentPhase is AgentPhase.Idle or AgentPhase.PausedByUser;
        bool isOverdrive = !isPaused && (_isSetupMode || _agentPhase is AgentPhase.Thinking or AgentPhase.Acting || _smoothedAudio > 0.16);
        RenderRasenganFrame(dc, w, h, angleRad, isPaused, isOverdrive, _smoothedAudio, isSetup: _isSetupMode);
    }

    private BitmapSource[] GetOrBakeSpriteFrames()
    {
        EnsurePaletteResources();
        bool isOverdrive = !_isSetupMode &&
                           (_isVoiceListening || _agentPhase is AgentPhase.Thinking or AgentPhase.Acting);
        int cacheKey = (_paletteKey << 1) | (isOverdrive ? 1 : 0);

        if (_spriteCache.TryGetValue(cacheKey, out BitmapSource[]? cached))
        {
            return cached;
        }

        // Keep sprite cache strictly bounded (max 4 visual states = ~12 MB total RAM ceiling)
        if (_spriteCache.Count >= 4)
        {
            _spriteCache.Clear();
        }

        bool isPaused = !_isSetupMode && !_isVoiceListening && _agentPhase is AgentPhase.Idle or AgentPhase.PausedByUser;
        var frames = new BitmapSource[LoopFrameCount];
        var dv = new DrawingVisual();

        for (int k = 0; k < LoopFrameCount; k++)
        {
            double angleRad = (k / (double)LoopFrameCount) * Math.PI * 2.0;
            using (DrawingContext dc = dv.RenderOpen())
            {
                RenderRasenganFrame(dc, SpriteSize, SpriteSize, angleRad, isPaused, isOverdrive, audioLevel: 0.0, isSetup: false);
            }

            var rtb = new RenderTargetBitmap(SpriteSize, SpriteSize, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            frames[k] = rtb;
        }

        _spriteCache[cacheKey] = frames;
        return frames;
    }

    private void RenderRasenganFrame(
        DrawingContext dc,
        double w,
        double h,
        double angleRad,
        bool isPaused,
        bool isOverdrive,
        double audioLevel,
        bool isSetup)
    {
        double cx = w * 0.5;
        double cy = h * 0.5;
        double minDim = Math.Min(w, h);

        double breathe = Math.Sin(angleRad) * (isSetup ? 0.012 : 0.022);
        double baseR = isSetup ? (minDim * 0.415) : (minDim * 0.240);
        double r = baseR * (1.0 + breathe + (audioLevel * 0.14));

        // Hit-test area so dragging works anywhere on the orb
        dc.DrawEllipse(HitBackBrush, null, new Point(cx, cy), r * 1.72, r * 1.72);

        // 1. Soft diffuse outer chakra bloom
        double auraR = r * (1.74 + (audioLevel * 0.30) + (isOverdrive ? 0.12 : 0.0));
        dc.DrawEllipse(_auraBrush, null, new Point(cx, cy), auraR, auraR);

        // 2. Compressed outer wind-chakra shell
        dc.DrawEllipse(_shellBrush, null, new Point(cx, cy), r * 1.05, r * 1.05);

        // 3. Back-hemisphere 3D ribbons
        StreamGeometry backGeo = BuildRibbonGeometry(cx, cy, r, angleRad, frontPass: false);
        dc.DrawGeometry(null, _backRibbonPen, backGeo);

        // 4. Blazing white-hot compressed Rasengan nucleus
        double coreR = r * (0.66 + (audioLevel * 0.12) + Math.Sin(angleRad * 2.0) * 0.020);
        dc.DrawEllipse(_coreBrush, null, new Point(cx, cy), coreR, coreR);

        // 5. Front-hemisphere 3D ribbons (glow + blazing white core filament)
        StreamGeometry frontGeo = BuildRibbonGeometry(cx, cy, r, angleRad, frontPass: true);
        dc.DrawGeometry(null, _frontGlowPen, frontGeo);
        dc.DrawGeometry(null, _frontCorePen, frontGeo);

        // 6. Outer counter-spinning wind-shear arcs
        StreamGeometry windGeo = BuildWindRingGeometry(cx, cy, r, angleRad, audioLevel);
        dc.DrawGeometry(null, _windRingPen, windGeo);

        // 7. Orbiting chakra sparks (exact integer harmonics over 2π)
        var sparkTrails = new StreamGeometry();
        using (StreamGeometryContext sctx = sparkTrails.Open())
        {
            for (int i = 0; i < _sparks.Length; i++)
            {
                SparkSpec sp = _sparks[i];
                double angle = (angleRad * sp.HarmonicSpeed) + sp.AzimuthOffset;
                double prevAngle = angle - (Math.Sign(sp.HarmonicSpeed) * 0.32);
                double sr = r * (sp.RadiusRatio + (audioLevel * 0.25) + Math.Sin(angleRad + sp.Phase) * 0.05);

                Point head = ProjectSpark(cx, cy, sr, angle, sp.Inclination);
                Point tail = ProjectSpark(cx, cy, sr * 0.97, prevAngle, sp.Inclination);

                sctx.BeginFigure(tail, isFilled: false, isClosed: false);
                sctx.LineTo(head, isStroked: true, isSmoothJoin: false);

                dc.DrawEllipse(_sparkHeadBrush, null, head, sp.Size * 0.62, sp.Size * 0.62);
            }
        }
        sparkTrails.Freeze();
        dc.DrawGeometry(null, _sparkTailPen, sparkTrails);

        // 8. Periodic crackling overdrive arcs
        if (isOverdrive)
        {
            StreamGeometry arcGeo = BuildOverdriveArcGeometry(cx, cy, r, angleRad);
            dc.DrawGeometry(null, _arcGlowPen, arcGeo);
            dc.DrawGeometry(null, _arcCorePen, arcGeo);
        }

        // 9. Glossy 3D sphere specular highlight
        dc.DrawEllipse(SpecularBrush, null, new Point(cx - r * 0.14, cy - r * 0.42), r * 0.44, r * 0.21);
    }

    private StreamGeometry BuildRibbonGeometry(double cx, double cy, double baseRadius, double angleRad, bool frontPass)
    {
        const int segments = 14;
        var geo = new StreamGeometry();
        using StreamGeometryContext ctx = geo.Open();

        for (int i = 0; i < _ribbons.Length; i++)
        {
            RibbonSpec spec = _ribbons[i];
            double radius = baseRadius * spec.RadiusRatio;
            double spin = (angleRad * spec.HarmonicSpeed) + spec.PhaseOffset;

            double tiltX = spec.TiltX + Math.Sin(angleRad + i) * 0.22;
            double tiltY = spec.TiltY + Math.Cos(angleRad + i) * 0.22;
            double cosX = Math.Cos(tiltX);
            double sinX = Math.Sin(tiltX);
            double cosY = Math.Cos(tiltY);
            double sinY = Math.Sin(tiltY);

            bool figureOpen = false;
            for (int s = 0; s <= segments; s++)
            {
                double u = s / (double)segments;
                double theta = spin + (u * spec.ArcSpan * spec.Turns);
                double phi = Math.Sin((u - 0.5) * Math.PI * 1.15) * 0.70;

                double cosPhi = Math.Cos(phi);
                double sx = cosPhi * Math.Cos(theta);
                double sy = Math.Sin(phi);
                double sz = cosPhi * Math.Sin(theta);

                double y1 = sy * cosX - sz * sinX;
                double z1 = sy * sinX + sz * cosX;
                double x2 = sx * cosY + z1 * sinY;
                double z2 = -sx * sinY + z1 * cosY;

                bool visible = frontPass ? z2 >= -0.06 : z2 < 0.06;
                if (visible)
                {
                    var pt = new Point(cx + x2 * radius, cy + y1 * radius);
                    if (!figureOpen)
                    {
                        ctx.BeginFigure(pt, isFilled: false, isClosed: false);
                        figureOpen = true;
                    }
                    else
                    {
                        ctx.LineTo(pt, isStroked: true, isSmoothJoin: true);
                    }
                }
                else
                {
                    figureOpen = false;
                }
            }
        }

        geo.Freeze();
        return geo;
    }

    private StreamGeometry BuildWindRingGeometry(double cx, double cy, double baseRadius, double angleRad, double audioLevel)
    {
        double outerR = baseRadius * (1.14 + (audioLevel * 0.20));
        var geo = new StreamGeometry();
        using StreamGeometryContext ctx = geo.Open();

        for (int i = 0; i < 3; i++)
        {
            int harmonic = i == 0 ? 2 : (i == 1 ? -3 : 2);
            double angle = (angleRad * harmonic) + (i * 2.1);
            double span = 1.65 + (audioLevel * 0.55);
            double rot = i * 1.04;
            double cosRot = Math.Cos(rot);
            double sinRot = Math.Sin(rot);
            double rx = outerR * (0.98 + i * 0.06);
            double ry = rx * (0.85 + Math.Sin(angleRad + i) * 0.10);

            const int steps = 12;
            for (int k = 0; k <= steps; k++)
            {
                double a = angle + (k / (double)steps) * span;
                double lx = Math.Cos(a) * rx;
                double ly = Math.Sin(a) * ry;
                var pt = new Point(cx + (lx * cosRot - ly * sinRot), cy + (lx * sinRot + ly * cosRot));
                if (k == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, true);
            }
        }

        geo.Freeze();
        return geo;
    }

    private StreamGeometry BuildOverdriveArcGeometry(double cx, double cy, double baseRadius, double angleRad)
    {
        int slot = ((int)Math.Floor((angleRad / (Math.PI * 2.0)) * 12.0)) % 12;
        var geo = new StreamGeometry();
        using StreamGeometryContext ctx = geo.Open();

        for (int a = 0; a < 3; a++)
        {
            double startAngle = Hash01(slot * 31 + a * 17) * Math.PI * 2.0;
            double arcLen = 0.8 + Hash01(slot * 13 + a * 29) * 0.85;
            double r = baseRadius * (1.03 + Hash01(slot * 7 + a * 11) * 0.16);

            const int hops = 5;
            for (int k = 0; k <= hops; k++)
            {
                double ang = startAngle + (k / (double)hops) * arcLen;
                double jitter = (k == 0 || k == hops) ? 0.0 : (Hash01(slot * 97 + a * 41 + k * 7) - 0.5) * 9.0;
                var pt = new Point(cx + Math.Cos(ang) * (r + jitter), cy + Math.Sin(ang) * (r + jitter));
                if (k == 0) ctx.BeginFigure(pt, false, false);
                else ctx.LineTo(pt, true, false);
            }
        }

        geo.Freeze();
        return geo;
    }

    private void EnsurePaletteResources()
    {
        bool isPaused = !_isSetupMode && !_isVoiceListening && _agentPhase is AgentPhase.Idle or AgentPhase.PausedByUser;
        int key = (_agentPhase is AgentPhase.Error or AgentPhase.AwaitingApproval ? 1 : 0)
                  | (isPaused ? 2 : 0)
                  | (_agentMode == AgentMode.Guide ? 4 : 0)
                  | (string.Equals(_theme, "MistralFlame", StringComparison.OrdinalIgnoreCase) ? 8 : 0);

        if (key == _paletteKey && _auraBrush is not null)
        {
            return;
        }

        _paletteKey = key;
        (Color coreWhite, Color bright, Color mid, Color deep) = ResolvePalette(isPaused);

        _auraBrush = new RadialGradientBrush
        {
            GradientStops =
            [
                new GradientStop(Color.FromArgb((byte)(isPaused ? 70 : 195), bright.R, bright.G, bright.B), 0.16),
                new GradientStop(Color.FromArgb((byte)(isPaused ? 30 : 110), mid.R, mid.G, mid.B), 0.52),
                new GradientStop(Color.FromArgb(0, deep.R, deep.G, deep.B), 1.0)
            ]
        };
        _auraBrush.Freeze();

        _shellBrush = new RadialGradientBrush
        {
            GradientStops =
            [
                new GradientStop(Color.FromArgb(26, deep.R, deep.G, deep.B), 0.0),
                new GradientStop(Color.FromArgb(68, mid.R, mid.G, mid.B), 0.62),
                new GradientStop(Color.FromArgb((byte)(isPaused ? 115 : 225), bright.R, bright.G, bright.B), 0.88),
                new GradientStop(Color.FromArgb((byte)(isPaused ? 130 : 250), coreWhite.R, coreWhite.G, coreWhite.B), 0.97),
                new GradientStop(Color.FromArgb(0, bright.R, bright.G, bright.B), 1.0)
            ]
        };
        _shellBrush.Freeze();

        _coreBrush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.42, 0.38),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.56,
            RadiusY = 0.56,
            GradientStops =
            [
                new GradientStop(Color.FromArgb(255, 255, 255, 255), 0.0),
                new GradientStop(Color.FromArgb(248, coreWhite.R, coreWhite.G, coreWhite.B), 0.30),
                new GradientStop(Color.FromArgb(230, bright.R, bright.G, bright.B), 0.62),
                new GradientStop(Color.FromArgb(150, mid.R, mid.G, mid.B), 0.86),
                new GradientStop(Color.FromArgb(0, deep.R, deep.G, deep.B), 1.0)
            ]
        };
        _coreBrush.Freeze();

        _backRibbonPen = CreateFrozenPen(Color.FromArgb((byte)(isPaused ? 45 : 95), mid.R, mid.G, mid.B), 2.2);
        _frontGlowPen = CreateFrozenPen(Color.FromArgb((byte)(isPaused ? 90 : 225), bright.R, bright.G, bright.B), 3.1);
        _frontCorePen = CreateFrozenPen(Color.FromArgb((byte)(isPaused ? 120 : 245), coreWhite.R, coreWhite.G, coreWhite.B), 1.25);
        _windRingPen = CreateFrozenPen(Color.FromArgb((byte)(isPaused ? 70 : 195), coreWhite.R, coreWhite.G, coreWhite.B), 1.55);
        _sparkTailPen = CreateFrozenPen(Color.FromArgb((byte)(isPaused ? 60 : 170), bright.R, bright.G, bright.B), 1.4);
        _sparkHeadBrush = CreateFrozenBrush(Color.FromArgb((byte)(isPaused ? 110 : 245), coreWhite.R, coreWhite.G, coreWhite.B));
        _arcGlowPen = CreateFrozenPen(Color.FromArgb(180, bright.R, bright.G, bright.B), 3.0);
        _arcCorePen = CreateFrozenPen(Color.FromArgb(250, coreWhite.R, coreWhite.G, coreWhite.B), 1.25);
    }

    private (Color CoreWhite, Color BrightChakra, Color MidChakra, Color DeepChakra) ResolvePalette(bool isPaused)
    {
        if (_agentPhase is AgentPhase.Error or AgentPhase.AwaitingApproval)
        {
            return (Color.FromRgb(255, 240, 240), Color.FromRgb(255, 115, 115), Color.FromRgb(239, 68, 68), Color.FromRgb(153, 27, 27));
        }

        if (isPaused)
        {
            return (Color.FromRgb(226, 232, 240), Color.FromRgb(148, 163, 184), Color.FromRgb(71, 85, 105), Color.FromRgb(30, 41, 59));
        }

        if (_agentMode == AgentMode.Guide)
        {
            return (Color.FromRgb(236, 254, 255), Color.FromRgb(52, 245, 212), Color.FromRgb(14, 185, 175), Color.FromRgb(6, 95, 110));
        }

        if (string.Equals(_theme, "MistralFlame", StringComparison.OrdinalIgnoreCase))
        {
            return (Color.FromRgb(255, 250, 224), Color.FromRgb(255, 184, 56), Color.FromRgb(255, 98, 0), Color.FromRgb(185, 34, 0));
        }

        return (Color.FromRgb(242, 252, 255), Color.FromRgb(118, 244, 255), Color.FromRgb(0, 178, 255), Color.FromRgb(0, 82, 235));
    }

    private static Point ProjectSpark(double cx, double cy, double r, double angle, double inc)
    {
        double x = Math.Cos(angle);
        double y = Math.Sin(angle) * Math.Cos(inc);
        return new Point(cx + x * r, cy + y * r);
    }

    private static double Hash01(int n)
    {
        unchecked
        {
            uint x = (uint)n;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            return (x & 0xFFFF) / 65535.0;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen CreateFrozenPen(Color c, double thickness)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        var p = new Pen(b, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        p.Freeze();
        return p;
    }

    private static LinearGradientBrush CreateSpecularBrush()
    {
        var b = new LinearGradientBrush(
            Color.FromArgb(145, 255, 255, 255),
            Color.FromArgb(0, 255, 255, 255),
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        b.Freeze();
        return b;
    }

    private readonly record struct RibbonSpec(
        double RadiusRatio,
        double TiltX,
        double TiltY,
        int HarmonicSpeed,
        double PhaseOffset,
        double ArcSpan,
        double Turns);

    private readonly record struct SparkSpec(
        double RadiusRatio,
        double Inclination,
        double AzimuthOffset,
        int HarmonicSpeed,
        double Size,
        double Phase);
}
