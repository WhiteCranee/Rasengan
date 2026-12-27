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
    private ulong _lastCompositeHash;
    private CursorOverlayInfo? _lastCursorInfo;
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

            int clampedMaxDim = Math.Clamp(maxDimension, 640, 2560);
            int clampedQuality = Math.Clamp(jpegQuality, 45, 95);
            ulong marksFingerprint = visualMarks?.ComputeFingerprint() ?? 0UL;

            double scale = Math.Min(1.0, clampedMaxDim / (double)Math.Max(rawBitmap.Width, rawBitmap.Height));
            int targetW = Math.Max(1, (int)Math.Round(rawBitmap.Width * scale));
            int targetH = Math.Max(1, (int)Math.Round(rawBitmap.Height * scale));

            using var working = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
            using Graphics g = Graphics.FromImage(working);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.SmoothingMode = SmoothingMode.None;
            g.DrawImage(rawBitmap, 0, 0, targetW, targetH);

            // Compute raw desktop pixel hash BEFORE drawing any overlays or encoding JPEG!
            // If neither desktop pixels, UIA marks, nor cursor changed, skip ALL overlay drawing + JPEG encoding completely!
            ulong rawHash = ComputeFastPerceptualHash(working);
            ulong compositeHash = CombineVisionHash(rawHash, marksFingerprint, cursorInfo);

            bool changed = forceKeyframe ||
                           compositeHash != _lastCompositeHash ||
                           cursorInfo != _lastCursorInfo ||
                           _lastFrame is null;
            if (!changed)
            {
                return _lastFrame;
            }

            DrawVisionGroundingOverlay(g, targetW, targetH, monitor, visualMarks, cursorInfo);
            byte[] jpegBytes = SaveJpegBytes(working, clampedQuality);

            _lastCompositeHash = compositeHash;
            _lastCursorInfo = cursorInfo;
            _lastFrame = new ScreenFrame(
                JpegBytes: jpegBytes,
                Monitor: monitor,
                CapturedWidth: targetW,
                CapturedHeight: targetH,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                ContentHash: compositeHash,
                IsKeyframe: forceKeyframe,
                RawPixelHash: rawHash);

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

            // Compute exact normalized 0..1000 bounds of the actual cropped pixels so the zoom ruler is pixel-accurate
            double denomW = Math.Max(1, monitor.Width - 1);
            double denomH = Math.Max(1, monitor.Height - 1);
            double zoomNormLeft = (relX / denomW) * CoordinateMapper.NormalizedScale;
            double zoomNormTop = (relY / denomH) * CoordinateMapper.NormalizedScale;
            double zoomNormRight = ((relX + cropW - 1) / denomW) * CoordinateMapper.NormalizedScale;
            double zoomNormBottom = ((relY + cropH - 1) / denomH) * CoordinateMapper.NormalizedScale;

            (byte[] bytes, _, _, _) = EncodeScaledJpeg(
                cropped,
                maxDimension: 1280,
                Math.Clamp(jpegQuality, 65, 95),
                zoomGlobalBounds: (zoomNormLeft, zoomNormTop, zoomNormRight, zoomNormBottom));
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

            var result = _duplication.AcquireNextFrame(25, out OutduplFrameInfo frameInfo, out IDXGIResource? desktopResource);
            if (result.Failure || desktopResource is null)
            {
                // WAIT_TIMEOUT means the desktop hasn't redrawn a new frame yet; fall back cleanly to GDI for guaranteed fresh pixels.
                if (result != Vortice.DXGI.ResultCode.WaitTimeout)
                {
                    ReleaseDxgiResources();
                }

                return null;
            }

            bool hasDesktopImage = frameInfo.LastPresentTime != 0 || frameInfo.AccumulatedFrames > 0;
            try
            {
                if (!hasDesktopImage)
                {
                    // Initial DXGI AcquireNextFrame after DuplicateOutput (or pointer-only metadata update)
                    // carries no desktop image (all-black zeroed texture) — fall back to GDI BitBlt!
                    return null;
                }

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
        CursorOverlayInfo? cursorInfo = null,
        (double Left, double Top, double Right, double Bottom)? zoomGlobalBounds = null)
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
                else if (zoomGlobalBounds.HasValue)
                {
                    DrawZoomRulerOverlay(
                        g,
                        targetW,
                        targetH,
                        zoomGlobalBounds.Value.Left,
                        zoomGlobalBounds.Value.Top,
                        zoomGlobalBounds.Value.Right,
                        zoomGlobalBounds.Value.Bottom);
                }

                byte[] bytes = SaveJpegBytes(working, jpegQuality);
                return (bytes, targetW, targetH, rawHash);
            }
        }
        finally
        {
            working.Dispose();
        }
    }

    private byte[] SaveJpegBytes(Bitmap bitmap, int jpegQuality)
    {
        using var ms = new MemoryStream(64 * 1024);
        if (_jpegCodec is not null)
        {
            using var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)jpegQuality);
            bitmap.Save(ms, _jpegCodec, encoderParams);
        }
        else
        {
            bitmap.Save(ms, ImageFormat.Jpeg);
        }

        return ms.ToArray();
    }

    private static void DrawVisionGroundingOverlay(
        Graphics g,
        int imgW,
        int imgH,
        MonitorBounds monitor,
        UiSnapshot? visualMarks,
        CursorOverlayInfo? cursorInfo)
    {
        using var majorGridPen = new Pen(Color.FromArgb(50, 0, 220, 255), 1f);
        using var minorGridPen = new Pen(Color.FromArgb(24, 0, 220, 255), 1f);
        using var rulerBg = new SolidBrush(Color.FromArgb(170, 10, 14, 22));
        using var minorRulerBg = new SolidBrush(Color.FromArgb(130, 10, 14, 22));
        using var rulerFg = new SolidBrush(Color.FromArgb(240, 130, 245, 255));
        using var minorRulerFg = new SolidBrush(Color.FromArgb(185, 110, 225, 245));
        using var rulerFont = new Font("Consolas", 8f, FontStyle.Bold);
        using var minorFont = new Font("Consolas", 7f, FontStyle.Regular);

        // Fine 50-unit minor sub-gridlines (50, 150, ..., 950) cut coordinate interpolation distance in half!
        for (int n = 50; n <= 950; n += 100)
        {
            float x = (float)(n / 1000.0 * imgW);
            float y = (float)(n / 1000.0 * imgH);
            g.DrawLine(minorGridPen, x, 0, x, imgH);
            g.DrawLine(minorGridPen, 0, y, imgW, y);

            string lbl = n.ToString();
            g.FillRectangle(minorRulerBg, x - 10, 1, 21, 10);
            g.DrawString(lbl, minorFont, minorRulerFg, x - 9, 0);

            g.FillRectangle(minorRulerBg, 1, y - 5, 21, 10);
            g.DrawString(lbl, minorFont, minorRulerFg, 1, y - 6);
        }

        // Major 100-unit (0..1000) reference grid with crisp 4-edge labels (top, bottom, left, right)
        // so bottom-right elements can be read directly off the nearest edge without tracing across the screen!
        for (int n = 100; n <= 900; n += 100)
        {
            float x = (float)(n / 1000.0 * imgW);
            float y = (float)(n / 1000.0 * imgH);
            g.DrawLine(majorGridPen, x, 0, x, imgH);
            g.DrawLine(majorGridPen, 0, y, imgW, y);

            string lbl = n.ToString();
            // Top & bottom X ticks
            g.FillRectangle(rulerBg, x - 12, 1, 24, 12);
            g.DrawString(lbl, rulerFont, rulerFg, x - 11, 1);
            g.FillRectangle(rulerBg, x - 12, Math.Max(0, imgH - 13), 24, 12);
            g.DrawString(lbl, rulerFont, rulerFg, x - 11, Math.Max(0, imgH - 13));

            // Left & right Y ticks
            g.FillRectangle(rulerBg, 1, y - 6, 24, 12);
            g.DrawString(lbl, rulerFont, rulerFg, 2, y - 6);
            g.FillRectangle(rulerBg, Math.Max(0, imgW - 25), y - 6, 24, 12);
            g.DrawString(lbl, rulerFont, rulerFg, Math.Max(0, imgW - 24), y - 6);
        }

        // Draw compact numbered [#N] Set-of-Mark badges on UIA interactive controls (top 80 prioritized controls)
        if (visualMarks is not null && visualMarks.Elements.Count > 0)
        {
            using var boxPen = new Pen(Color.FromArgb(140, 255, 140, 0), 1.2f);
            using var tagBg = new SolidBrush(Color.FromArgb(215, 255, 95, 0));
            using var tagFg = new SolidBrush(Color.White);
            using var tagFont = new Font("Consolas", 8f, FontStyle.Bold);

            int drawn = 0;
            foreach (UiElementNode el in visualMarks.Elements)
            {
                if (drawn >= 80)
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

    /// <summary>
    /// Draws exact GLOBAL 0..1000 cyan ruler gridlines onto zoom_region crops so Mistral can read
    /// pixel-accurate global click coordinates straight off zoomed small icons and menus.
    /// </summary>
    private static void DrawZoomRulerOverlay(
        Graphics g,
        int imgW,
        int imgH,
        double normLeft,
        double normTop,
        double normRight,
        double normBottom)
    {
        double spanX = Math.Max(1.0, normRight - normLeft);
        double spanY = Math.Max(1.0, normBottom - normTop);

        int stepX = spanX <= 120 ? 10 : (spanX <= 280 ? 20 : (spanX <= 460 ? 25 : 50));
        int stepY = spanY <= 120 ? 10 : (spanY <= 280 ? 20 : (spanY <= 460 ? 25 : 50));

        using var gridPen = new Pen(Color.FromArgb(72, 0, 229, 255), 1f);
        using var rulerBg = new SolidBrush(Color.FromArgb(195, 8, 12, 20));
        using var rulerFg = new SolidBrush(Color.FromArgb(250, 130, 248, 255));
        using var rulerFont = new Font("Consolas", 8.5f, FontStyle.Bold);

        int firstX = (int)(Math.Ceiling(normLeft / stepX) * stepX);
        for (int nx = firstX; nx <= normRight; nx += stepX)
        {
            float px = (float)(((nx - normLeft) / spanX) * imgW);
            if (px < 18 || px > imgW - 18)
            {
                continue;
            }

            g.DrawLine(gridPen, px, 0, px, imgH);
            string lbl = nx.ToString();
            float w = (lbl.Length * 7) + 6;
            g.FillRectangle(rulerBg, px - (w / 2f), 1, w, 14);
            g.DrawString(lbl, rulerFont, rulerFg, px - (w / 2f) + 2, 1);
            if (imgH >= 200)
            {
                g.FillRectangle(rulerBg, px - (w / 2f), imgH - 15, w, 14);
                g.DrawString(lbl, rulerFont, rulerFg, px - (w / 2f) + 2, imgH - 15);
            }
        }

        int firstY = (int)(Math.Ceiling(normTop / stepY) * stepY);
        for (int ny = firstY; ny <= normBottom; ny += stepY)
        {
            float py = (float)(((ny - normTop) / spanY) * imgH);
            if (py < 18 || py > imgH - 18)
            {
                continue;
            }

            g.DrawLine(gridPen, 0, py, imgW, py);
            string lbl = ny.ToString();
            float w = (lbl.Length * 7) + 6;
            g.FillRectangle(rulerBg, 1, py - 7, w, 14);
            g.DrawString(lbl, rulerFont, rulerFg, 3, py - 7);
            if (imgW >= 240)
            {
                g.FillRectangle(rulerBg, imgW - w - 1, py - 7, w, 14);
                g.DrawString(lbl, rulerFont, rulerFg, imgW - w + 1, py - 7);
            }
        }
    }

    private static ulong CombineVisionHash(ulong rawHash, ulong marksFingerprint, CursorOverlayInfo? cursorInfo)
    {
        const ulong fnvPrime = 1099511628211UL;
        ulong h = rawHash;
        h ^= marksFingerprint;
        h *= fnvPrime;

        // Include Mistral's own cursor position (NOT the user's mouse!) so post-click frames always give
        // Mistral live visual feedback showing where [MISTRAL] landed, while user mouse jitter doesn't spam uploads.
        if (cursorInfo?.MistralNormX is int mx && cursorInfo.MistralNormY is int my)
        {
            h ^= (ulong)(((mx & 0x3FF) << 10) | (my & 0x3FF) | 0x400000);
            h *= fnvPrime;
        }

        return h == 0 ? 1UL : h;
    }

    private static unsafe ulong ComputeFastPerceptualHash(Bitmap bmp)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffset;

        int width = bmp.Width;
        int height = bmp.Height;
        if (width <= 0 || height <= 0)
        {
            return hash;
        }

        // Dense 48x27 LockBits sampling (<0.05 ms) reliably detects narrow dropdown menus, popups, and hover changes
        int stepX = Math.Max(1, width / 48);
        int stepY = Math.Max(1, height / 27);

        BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format24bppRgb);

        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;

            for (int y = stepY / 2; y < height; y += stepY)
            {
                byte* row = basePtr + (y * stride);
                for (int x = stepX / 2; x < width; x += stepX)
                {
                    int off = x * 3;
                    uint b = (uint)(row[off] >> 3);
                    uint g = (uint)(row[off + 1] >> 3);
                    uint r = (uint)(row[off + 2] >> 3);
                    uint q = (r << 10) | (g << 5) | b;
                    hash ^= q;
                    hash *= fnvPrime;
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        return hash == 0 ? 1UL : hash;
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
