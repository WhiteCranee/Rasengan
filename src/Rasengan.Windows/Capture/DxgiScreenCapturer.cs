using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;
using Rasengan.Windows.Native;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Rasengan.Windows.Capture;

/// <summary>
/// Hardware-accelerated DXGI Desktop Duplication capturer with transparent GDI BitBlt fallback.
/// </summary>
public sealed class DxgiScreenCapturer : IScreenCapturer
{
    private readonly object _captureLock = new();
    private readonly ImageCodecInfo? _jpegCodec;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;
    private int _activeMonitorIndex = -1;
    private int _stagingWidth;
    private int _stagingHeight;
    private ulong _lastHash;
    private ScreenFrame? _lastFrame;
    private bool _disposed;

    public DxgiScreenCapturer()
    {
        _jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(static c => c.FormatID == ImageFormat.Jpeg.Guid);
    }

    public IReadOnlyList<MonitorBounds> GetMonitors()
    {
        Screen[] screens = Screen.AllScreens;
        var list = new List<MonitorBounds>(screens.Length);

        for (int i = 0; i < screens.Length; i++)
        {
            Screen s = screens[i];
            Rectangle b = s.Bounds;
            double dpiScale = Win32Interop.GetDpiScaleForPoint(b.Left + b.Width / 2, b.Top + b.Height / 2);
            list.Add(new MonitorBounds(
                Index: i,
                DeviceName: s.DeviceName,
                Left: b.Left,
                Top: b.Top,
                Width: b.Width,
                Height: b.Height,
                DpiScale: dpiScale,
                IsPrimary: s.Primary));
        }

        return list;
    }

    public ScreenFrame? CaptureFrame(
        int monitorIndex,
        int maxDimension,
        int jpegQuality,
        bool forceKeyframe = false,
        UiSnapshot? visualMarks = null,
        CursorOverlayInfo? cursorInfo = null)
    {
        lock (_captureLock)
        {
            if (_disposed)
            {
                return null;
            }

            IReadOnlyList<MonitorBounds> monitors = GetMonitors();
            if (monitors.Count == 0)
            {
                return null;
            }

            MonitorBounds monitor = monitorIndex >= 0 && monitorIndex < monitors.Count
                ? monitors[monitorIndex]
                : monitors[0];

            using Bitmap? rawBitmap = TryCaptureDxgiBitmap(monitor) ?? CaptureGdiBitmap(monitor);
            if (rawBitmap is null)
            {
                return forceKeyframe ? _lastFrame : null;
            }

            (byte[] jpegBytes, int outW, int outH, ulong hash) = EncodeScaledJpeg(
                rawBitmap,
                Math.Clamp(maxDimension, 640, 2560),
                Math.Clamp(jpegQuality, 45, 95),
                monitor,
                visualMarks,
                cursorInfo);

            bool changed = forceKeyframe || hash != _lastHash || _lastFrame is null;
            if (!changed)
            {
                return _lastFrame;
            }

            _lastHash = hash;
            _lastFrame = new ScreenFrame(
                JpegBytes: jpegBytes,
                Monitor: monitor,
                CapturedWidth: outW,
                CapturedHeight: outH,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                ContentHash: hash,
                IsKeyframe: forceKeyframe);

            return _lastFrame;
        }
    }

    public byte[]? CaptureCroppedRegion(
        int monitorIndex,
        int normX,
        int normY,
        int normWidth,
        int normHeight,
        int jpegQuality)
    {
        lock (_captureLock)
        {
            if (_disposed)
            {
                return null;
            }

            IReadOnlyList<MonitorBounds> monitors = GetMonitors();
            if (monitors.Count == 0)
            {
                return null;
            }

            MonitorBounds monitor = monitorIndex >= 0 && monitorIndex < monitors.Count
                ? monitors[monitorIndex]
                : monitors[0];

            (int px, int py, int pw, int ph) = CoordinateMapper.NormalizedBoxToPhysical(
                monitor,
                normX,
                normY,
                normWidth,
                normHeight);

            int relX = Math.Clamp(px - monitor.Left, 0, Math.Max(0, monitor.Width - 1));
            int relY = Math.Clamp(py - monitor.Top, 0, Math.Max(0, monitor.Height - 1));
            int cropW = Math.Clamp(pw, 1, Math.Max(1, monitor.Width - relX));
            int cropH = Math.Clamp(ph, 1, Math.Max(1, monitor.Height - relY));

            using Bitmap? full = TryCaptureDxgiBitmap(monitor) ?? CaptureGdiBitmap(monitor);
            if (full is null || relX >= full.Width || relY >= full.Height)
            {
                return null;
            }

            cropW = Math.Min(cropW, full.Width - relX);
            cropH = Math.Min(cropH, full.Height - relY);
            if (cropW <= 0 || cropH <= 0)
            {
                return null;
            }

            var srcRect = new Rectangle(relX, relY, cropW, cropH);
            using Bitmap cropped = full.Clone(srcRect, PixelFormat.Format32bppArgb);
            (byte[] bytes, _, _, _) = EncodeScaledJpeg(cropped, maxDimension: 1280, Math.Clamp(jpegQuality, 65, 95));
            return bytes;
        }
    }

    private Bitmap? TryCaptureDxgiBitmap(MonitorBounds monitor)
    {
        try
        {
            EnsureDxgiInitialized(monitor);
            if (_duplication is null || _context is null || _stagingTexture is null)
            {
                return null;
            }

            var result = _duplication.AcquireNextFrame(25, out _, out IDXGIResource? desktopResource);
            if (result.Failure || desktopResource is null)
            {
                // WAIT_TIMEOUT means the desktop hasn't redrawn a new frame yet; fall back cleanly to GDI for guaranteed fresh pixels.
                if (result != Vortice.DXGI.ResultCode.WaitTimeout)
                {
                    ReleaseDxgiResources();
                }

                return null;
            }

            try
            {
                using ID3D11Texture2D desktopTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                _context.CopyResource(_stagingTexture, desktopTex);
            }
            finally
            {
                desktopResource.Dispose();
                _duplication.ReleaseFrame();
            }

            MappedSubresource mapped = _context.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var bitmap = new Bitmap(_stagingWidth, _stagingHeight, PixelFormat.Format32bppArgb);
                BitmapData bmpData = bitmap.LockBits(
                    new Rectangle(0, 0, _stagingWidth, _stagingHeight),
                    ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppArgb);

                try
                {
                    unsafe
                    {
                        int rowBytes = _stagingWidth * 4;
                        byte* srcBase = (byte*)mapped.DataPointer;
                        byte* dstBase = (byte*)bmpData.Scan0;
                        int srcPitch = (int)mapped.RowPitch;
                        int dstStride = bmpData.Stride;

                        for (int y = 0; y < _stagingHeight; y++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + (y * srcPitch),
                                dstBase + (y * dstStride),
                                dstStride,
                                rowBytes);
                        }
                    }
                }
                finally
                {
                    bitmap.UnlockBits(bmpData);
                }

                return bitmap;
            }
            finally
            {
                _context.Unmap(_stagingTexture, 0);
            }
        }
        catch
        {
            ReleaseDxgiResources();
            return null;
        }
    }

    private void EnsureDxgiInitialized(MonitorBounds monitor)
    {
        if (_duplication is not null &&
            _activeMonitorIndex == monitor.Index &&
            _stagingWidth == monitor.Width &&
            _stagingHeight == monitor.Height)
        {
            return;
        }

        ReleaseDxgiResources();

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? matchedAdapter = null;
        IDXGIOutput1? matchedOutput = null;

        for (uint adapterIdx = 0; factory.EnumAdapters1(adapterIdx, out IDXGIAdapter1 adapter).Success; adapterIdx++)
        {
            bool keepAdapter = false;
            for (uint outIdx = 0; adapter.EnumOutputs(outIdx, out IDXGIOutput output).Success; outIdx++)
            {
                try
                {
                    OutputDescription desc = output.Description;
                    var coords = desc.DesktopCoordinates;
                    int w = coords.Right - coords.Left;
                    int h = coords.Bottom - coords.Top;

                    if (coords.Left == monitor.Left &&
                        coords.Top == monitor.Top &&
                        w == monitor.Width &&
                        h == monitor.Height)
                    {
                        matchedOutput = output.QueryInterface<IDXGIOutput1>();
                        matchedAdapter = adapter;
                        keepAdapter = true;
                        break;
                    }
                }
                finally
                {
                    output.Dispose();
                }
            }

            if (keepAdapter)
            {
                break;
            }

            adapter.Dispose();
        }

        if (matchedAdapter is null || matchedOutput is null)
        {
            matchedOutput?.Dispose();
            matchedAdapter?.Dispose();
            return;
        }

        try
        {
            D3D11.D3D11CreateDevice(
                matchedAdapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out _device,
                out _context).CheckError();

            _duplication = matchedOutput.DuplicateOutput(_device);
            _stagingWidth = monitor.Width;
            _stagingHeight = monitor.Height;
            _activeMonitorIndex = monitor.Index;

            var texDesc = new Texture2DDescription
            {
                Width = (uint)_stagingWidth,
                Height = (uint)_stagingHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            };

            _stagingTexture = _device.CreateTexture2D(texDesc);
        }
        finally
        {
            matchedOutput.Dispose();
            matchedAdapter.Dispose();
        }
    }

    private static Bitmap? CaptureGdiBitmap(MonitorBounds monitor)
    {
        try
        {
            var bmp = new Bitmap(monitor.Width, monitor.Height, PixelFormat.Format32bppArgb);
            using Graphics g = Graphics.FromImage(bmp);
            g.CopyFromScreen(monitor.Left, monitor.Top, 0, 0, new Size(monitor.Width, monitor.Height), CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private (byte[] JpegBytes, int Width, int Height, ulong Hash) EncodeScaledJpeg(
        Bitmap source,
        int maxDimension,
        int jpegQuality,
        MonitorBounds? monitor = null,
        UiSnapshot? visualMarks = null,
        CursorOverlayInfo? cursorInfo = null)
    {
        double scale = Math.Min(1.0, maxDimension / (double)Math.Max(source.Width, source.Height));
        int targetW = Math.Max(1, (int)Math.Round(source.Width * scale));
        int targetH = Math.Max(1, (int)Math.Round(source.Height * scale));

        Bitmap working = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
        try
        {
            using (Graphics g = Graphics.FromImage(working))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                g.SmoothingMode = SmoothingMode.None;
                g.DrawImage(source, 0, 0, targetW, targetH);

                // Compute hash BEFORE drawing guides so perceptual diff compares raw desktop pixels
                ulong rawHash = ComputeFastPerceptualHash(working);

                // Burn subtle 0..1000 coordinate ruler + Set-of-Mark [#N] badges + [MISTRAL]/[USER] cursor labels
                // into the in-memory JPEG sent to Mistral (never shown on the user's actual desktop!).
                if (monitor is not null)
                {
                    DrawVisionGroundingOverlay(g, targetW, targetH, monitor, visualMarks, cursorInfo);
                }

                using var ms = new MemoryStream(64 * 1024);
                if (_jpegCodec is not null)
                {
                    using var encoderParams = new EncoderParameters(1);
                    encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)jpegQuality);
                    working.Save(ms, _jpegCodec, encoderParams);
                }
                else
                {
                    working.Save(ms, ImageFormat.Jpeg);
                }

                return (ms.ToArray(), targetW, targetH, rawHash);
            }
        }
        finally
        {
            working.Dispose();
        }
    }

    private static void DrawVisionGroundingOverlay(
        Graphics g,
        int imgW,
        int imgH,
        MonitorBounds monitor,
        UiSnapshot? visualMarks,
        CursorOverlayInfo? cursorInfo)
    {
        using var gridPen = new Pen(Color.FromArgb(46, 0, 220, 255), 1f);
        using var rulerBg = new SolidBrush(Color.FromArgb(165, 10, 14, 22));
        using var rulerFg = new SolidBrush(Color.FromArgb(235, 120, 240, 255));
        using var rulerFont = new Font("Consolas", 8f, FontStyle.Bold);

        // Subtle 10x10 normalized (0..1000) reference grid with crisp edge labels
        for (int n = 100; n <= 900; n += 100)
        {
            float x = (float)(n / 1000.0 * imgW);
            float y = (float)(n / 1000.0 * imgH);
            g.DrawLine(gridPen, x, 0, x, imgH);
            g.DrawLine(gridPen, 0, y, imgW, y);

            string lbl = n.ToString();
            g.FillRectangle(rulerBg, x - 12, 1, 24, 12);
            g.DrawString(lbl, rulerFont, rulerFg, x - 11, 1);

            g.FillRectangle(rulerBg, 1, y - 6, 24, 12);
            g.DrawString(lbl, rulerFont, rulerFg, 2, y - 6);
        }

        // Draw compact numbered [#N] Set-of-Mark badges on UIA interactive controls (top 36 most relevant)
        if (visualMarks is not null && visualMarks.Elements.Count > 0)
        {
            using var boxPen = new Pen(Color.FromArgb(140, 255, 140, 0), 1.3f);
            using var tagBg = new SolidBrush(Color.FromArgb(220, 255, 95, 0));
            using var tagFg = new SolidBrush(Color.White);
            using var tagFont = new Font("Consolas", 8.5f, FontStyle.Bold);

            int drawn = 0;
            foreach (UiElementNode el in visualMarks.Elements)
            {
                if (drawn >= 36)
                {
                    break;
                }

                float bx = (float)((el.Left - monitor.Left) / (double)Math.Max(1, monitor.Width) * imgW);
                float by = (float)((el.Top - monitor.Top) / (double)Math.Max(1, monitor.Height) * imgH);
                float bw = (float)(el.Width / (double)Math.Max(1, monitor.Width) * imgW);
                float bh = (float)(el.Height / (double)Math.Max(1, monitor.Height) * imgH);

                if (bw < 6 || bh < 6 || bx >= imgW || by >= imgH)
                {
                    continue;
                }

                g.DrawRectangle(boxPen, bx, by, bw, bh);
                string tag = el.MarkId.ToString();
                float tagW = tag.Length * 7 + 6;
                float tagX = Math.Clamp(bx, 0, Math.Max(0, imgW - tagW - 1));
                float tagY = Math.Clamp(by - 13 >= 14 ? by - 13 : by, 0, Math.Max(0, imgH - 14));
                g.FillRectangle(tagBg, tagX, tagY, tagW, 13);
                g.DrawString(tag, tagFont, tagFg, tagX + 2, tagY);
                drawn++;
            }
        }

        // Clearly label BOTH cursors on the vision image so Mistral never confuses its own cursor with the user's mouse!
        if (cursorInfo is not null)
        {
            if (cursorInfo.MistralNormX.HasValue && cursorInfo.MistralNormY.HasValue)
            {
                DrawCursorVisionTag(g, imgW, imgH, cursorInfo.MistralNormX.Value, cursorInfo.MistralNormY.Value,
                    "MISTRAL", Color.FromArgb(235, 0, 229, 255), Color.FromArgb(230, 5, 24, 42));
            }

            if (cursorInfo.UserNormX.HasValue && cursorInfo.UserNormY.HasValue)
            {
                DrawCursorVisionTag(g, imgW, imgH, cursorInfo.UserNormX.Value, cursorInfo.UserNormY.Value,
                    "USER", Color.FromArgb(245, 255, 64, 180), Color.FromArgb(230, 42, 6, 30));
            }
        }
    }

    private static void DrawCursorVisionTag(
        Graphics g,
        int imgW,
        int imgH,
        int normX,
        int normY,
        string label,
        Color ringColor,
        Color bgColor)
    {
        float cx = (float)(Math.Clamp(normX, 0, 1000) / 1000.0 * imgW);
        float cy = (float)(Math.Clamp(normY, 0, 1000) / 1000.0 * imgH);

        using var pen = new Pen(ringColor, 2.0f);
        using var bg = new SolidBrush(bgColor);
        using var fg = new SolidBrush(ringColor);
        using var font = new Font("Consolas", 8.5f, FontStyle.Bold);

        g.DrawEllipse(pen, cx - 7, cy - 7, 14, 14);
        g.DrawLine(pen, cx - 10, cy, cx + 10, cy);
        g.DrawLine(pen, cx, cy - 10, cx, cy + 10);

        float tagW = (label.Length * 7) + 8;
        float tagX = Math.Clamp(cx + 10, 2, Math.Max(2, imgW - tagW - 2));
        float tagY = Math.Clamp(cy - 8, 14, Math.Max(14, imgH - 16));
        g.FillRectangle(bg, tagX, tagY, tagW, 14);
        g.DrawRectangle(pen, tagX, tagY, tagW, 14);
        g.DrawString(label, font, fg, tagX + 3, tagY);
    }

    private static ulong ComputeFastPerceptualHash(Bitmap bmp)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffset;

        int stepX = Math.Max(1, bmp.Width / 24);
        int stepY = Math.Max(1, bmp.Height / 16);

        for (int y = stepY / 2; y < bmp.Height; y += stepY)
        {
            for (int x = stepX / 2; x < bmp.Width; x += stepX)
            {
                Color px = bmp.GetPixel(x, y);
                // Quantize slightly to ignore 1-bit cursor/subpixel jitter
                uint q = (uint)(((px.R >> 4) << 8) | ((px.G >> 4) << 4) | (px.B >> 4));
                hash ^= q;
                hash *= fnvPrime;
            }
        }

        return hash;
    }

    private void ReleaseDxgiResources()
    {
        _stagingTexture?.Dispose();
        _stagingTexture = null;
        _duplication?.Dispose();
        _duplication = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _activeMonitorIndex = -1;
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            _disposed = true;
            ReleaseDxgiResources();
        }
    }
}
