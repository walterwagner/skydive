using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Skydive.Core.Protocol;

namespace Skydive.Win32;

public sealed record CapturedFrame(
    uint Seq,
    byte[] JpegBytes,
    int Width,
    int Height,
    uint DisplayId,
    double Scale,
    NativeMethods.RECT SourceRect,
    double CapturedAtSeconds,
    bool Changed,
    int MaskedPasswordCount
);

/// <summary>
/// Captures desktop or private-target windows at PerMonitorV2 physical pixel resolution,
/// blacks out UIA password rectangles BEFORE JPEG compression, and change-gates frames.
/// </summary>
public sealed class ScreenCaptureService
{
    public const int MaxEdge = 1280;
    public const long JpegQuality = 68L;

    private readonly UiaService _uia;
    private readonly ImageCodecInfo _jpegCodec;
    private uint _seq;
    private byte[]? _prevThumb;
    private DateTime _lastSentUtc = DateTime.MinValue;
    private DateTime _lastPwScanUtc = DateTime.MinValue;
    private List<NativeMethods.RECT> _cachedPwRects = [];

    public ScreenCaptureService(UiaService uia)
    {
        _uia = uia;
        _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    }

    public static List<DisplayInfo> EnumerateDisplays()
    {
        var list = new List<DisplayInfo>();
        uint idx = 0;
        NativeMethods.EnumDisplayMonitors(0, 0, (nint hMon, nint _, ref NativeMethods.RECT _, nint _) =>
        {
            var mi = new NativeMethods.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
            if (NativeMethods.GetMonitorInfoW(hMon, ref mi))
            {
                idx++;
                var isPrimary = (mi.dwFlags & 1) != 0;
                var info = new DisplayInfo(
                    Id: idx,
                    WidthPt: mi.rcMonitor.Width,
                    HeightPt: mi.rcMonitor.Height,
                    Scale: 1.0, // PerMonitorV2 physical pixel space (matches Freefall Windows convention)
                    Origin: [mi.rcMonitor.Left, mi.rcMonitor.Top]);
                if (isPrimary) list.Insert(0, info);
                else list.Add(info);
            }
            return true;
        }, 0);

        // Normalize IDs so primary is always 1
        for (var i = 0; i < list.Count; i++)
            list[i] = list[i] with { Id = (uint)(i + 1) };

        return list;
    }

    public CapturedFrame? Capture(
        double sessionNowSeconds,
        nint privateTargetHwnd = 0,
        bool forceEmit = false,
        double heartbeatSeconds = 2.0)
    {
        NativeMethods.RECT srcRect;
        uint displayId = 1;

        if (privateTargetHwnd != 0)
        {
            if (!NativeMethods.IsWindowVisible(privateTargetHwnd) || NativeMethods.IsIconic(privateTargetHwnd))
                return null; // Fail closed in Private mode
            if (!NativeMethods.GetWindowRect(privateTargetHwnd, out srcRect) || srcRect.Width < 16 || srcRect.Height < 16)
                return null;
        }
        else
        {
            var displays = EnumerateDisplays();
            if (displays.Count == 0) return null;
            var primary = displays[0];
            displayId = primary.Id;
            srcRect = new NativeMethods.RECT
            {
                Left = (int)primary.Origin[0],
                Top = (int)primary.Origin[1],
                Right = (int)(primary.Origin[0] + primary.WidthPt),
                Bottom = (int)(primary.Origin[1] + primary.HeightPt)
            };
        }

        var (outW, outH) = FitWithin(srcRect.Width, srcRect.Height, MaxEdge);
        using var fullBmp = new Bitmap(srcRect.Width, srcRect.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(fullBmp))
        {
            g.CopyFromScreen(srcRect.Left, srcRect.Top, 0, 0, new Size(srcRect.Width, srcRect.Height), CopyPixelOperation.SourceCopy);

            // Privacy: black out every UIA IsPassword control BEFORE scaling or JPEG encoding
            // (refresh full window scan at most every 1 s to keep 4K CPU usage low)
            if ((DateTime.UtcNow - _lastPwScanUtc).TotalMilliseconds >= 1000)
            {
                _cachedPwRects = _uia.GetPasswordFieldRects(privateTargetHwnd);
                _lastPwScanUtc = DateTime.UtcNow;
            }
            var masked = 0;
            foreach (var pr in _cachedPwRects)
            {
                var rx = pr.Left - srcRect.Left;
                var ry = pr.Top - srcRect.Top;
                if (rx + pr.Width > 0 && ry + pr.Height > 0 && rx < srcRect.Width && ry < srcRect.Height)
                {
                    g.FillRectangle(Brushes.Black, rx - 2, ry - 2, pr.Width + 4, pr.Height + 4);
                    masked++;
                }
            }

            // Downscale for network efficiency on 4K displays
            using var finalBmp = (outW == srcRect.Width && outH == srcRect.Height)
                ? (Bitmap)fullBmp.Clone()
                : ResizeBitmap(fullBmp, outW, outH);

            var thumb = ComputeLumaThumb(finalBmp);
            var changed = forceEmit || HasSignificantChange(_prevThumb, thumb);
            var due = (DateTime.UtcNow - _lastSentUtc).TotalSeconds >= heartbeatSeconds;
            if (!changed && !due)
                return null;

            _prevThumb = thumb;
            _lastSentUtc = DateTime.UtcNow;

            var jpeg = EncodeJpeg(finalBmp, JpegQuality);
            var seq = Interlocked.Increment(ref _seq);
            var scale = (double)srcRect.Width / outW;

            return new CapturedFrame(
                Seq: seq,
                JpegBytes: jpeg,
                Width: outW,
                Height: outH,
                DisplayId: displayId,
                Scale: scale,
                SourceRect: srcRect,
                CapturedAtSeconds: sessionNowSeconds,
                Changed: changed,
                MaskedPasswordCount: masked);
        }
    }

    public static (int W, int H) FitWithin(int srcW, int srcH, int maxEdge)
    {
        var longest = Math.Max(srcW, srcH);
        if (longest <= maxEdge) return (srcW, srcH);
        var ratio = (double)maxEdge / longest;
        return (Math.Max(1, (int)Math.Round(srcW * ratio)), Math.Max(1, (int)Math.Round(srcH * ratio)));
    }

    private static Bitmap ResizeBitmap(Bitmap src, int width, int height)
    {
        var dst = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.DrawImage(src, 0, 0, width, height);
        return dst;
    }

    private byte[] EncodeJpeg(Bitmap bmp, long quality)
    {
        using var ms = new MemoryStream();
        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        bmp.Save(ms, _jpegCodec, encParams);
        return ms.ToArray();
    }

    private static byte[] ComputeLumaThumb(Bitmap bmp)
    {
        const int tw = 48, th = 27;
        using var small = ResizeBitmap(bmp, tw, th);
        var buf = new byte[tw * th];
        var idx = 0;
        for (var y = 0; y < th; y++)
            for (var x = 0; x < tw; x++)
            {
                var c = small.GetPixel(x, y);
                buf[idx++] = (byte)((c.R * 30 + c.G * 59 + c.B * 11) / 100);
            }
        return buf;
    }

    private static bool HasSignificantChange(byte[]? prev, byte[] cur)
    {
        if (prev is null || prev.Length != cur.Length) return true;
        var diffPixels = 0;
        for (var i = 0; i < cur.Length; i++)
        {
            if (Math.Abs(prev[i] - cur[i]) >= 12)
                diffPixels++;
        }
        return (double)diffPixels / cur.Length >= 0.008; // ~0.8% screen change threshold
    }
}
