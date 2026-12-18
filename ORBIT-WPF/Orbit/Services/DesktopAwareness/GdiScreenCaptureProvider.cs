using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Orbit.Core;

namespace Orbit.Services.DesktopAwareness;

/// <summary>
/// Read-only in-memory GDI screenshot provider for desktop awareness snapshots.
/// </summary>
public sealed class GdiScreenCaptureProvider : IScreenCaptureProvider
{
    private const string LogCategory = "DESKTOP_AWARENESS_CAPTURE";

    public DesktopScreenshot? CapturePrimaryScreen(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;

            using var bitmap = new Bitmap(bounds.Width, bounds.Height);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size);
            }

            cancellationToken.ThrowIfCancellationRequested();

            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);

            return new DesktopScreenshot(
                Width: bounds.Width,
                Height: bounds.Height,
                Format: "png",
                ImageBytes: ms.ToArray(),
                CapturedAtUtc: DateTime.UtcNow);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Screen capture failed: {ex.Message}");
            return null;
        }
    }

    public (int Left, int Top, int Width, int Height) GetVirtualScreenBounds()
    {
        var vs = SystemInformation.VirtualScreen;
        if (vs.Width <= 0 || vs.Height <= 0)
        {
            var primary = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            return (primary.X, primary.Y, primary.Width, primary.Height);
        }
        return (vs.Left, vs.Top, vs.Width, vs.Height);
    }

    public DesktopScreenshot? CaptureScaledVirtualScreenJpeg(
        int maxDimension = 1440,
        int quality = 78,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var (left, top, width, height) = GetVirtualScreenBounds();
            if (width <= 0 || height <= 0) return null;

            using var rawBitmap = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(rawBitmap))
            {
                graphics.CopyFromScreen(left, top, 0, 0, new Size(width, height));
            }

            cancellationToken.ThrowIfCancellationRequested();

            var (targetWidth, targetHeight) = ComputeScaledDimensions(width, height, maxDimension);
            Bitmap outputBitmap = rawBitmap;
            Bitmap? scaledBitmap = null;

            try
            {
                if (targetWidth != width || targetHeight != height)
                {
                    scaledBitmap = new Bitmap(targetWidth, targetHeight);
                    using var scaleGraphics = Graphics.FromImage(scaledBitmap);
                    scaleGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    scaleGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    scaleGraphics.DrawImage(rawBitmap, 0, 0, targetWidth, targetHeight);
                    outputBitmap = scaledBitmap;
                }

                byte[] jpegBytes = EncodeJpeg(outputBitmap, Math.Clamp(quality, 10, 100));
                return new DesktopScreenshot(
                    Width: targetWidth,
                    Height: targetHeight,
                    Format: "jpeg",
                    ImageBytes: jpegBytes,
                    CapturedAtUtc: DateTime.UtcNow);
            }
            finally
            {
                scaledBitmap?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Scaled virtual screen capture failed: {ex.Message}");
            return null;
        }
    }

    internal static (int Width, int Height) ComputeScaledDimensions(int width, int height, int maxDimension)
    {
        if (maxDimension <= 0 || Math.Max(width, height) <= maxDimension)
        {
            return (width, height);
        }

        double scale = (double)maxDimension / Math.Max(width, height);
        int scaledW = Math.Max(1, (int)Math.Round(width * scale));
        int scaledH = Math.Max(1, (int)Math.Round(height * scale));
        return (scaledW, scaledH);
    }

    private static byte[] EncodeJpeg(Bitmap bitmap, int quality)
    {
        using var ms = new MemoryStream();
        var jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        if (jpegCodec != null)
        {
            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
            bitmap.Save(ms, jpegCodec, encParams);
        }
        else
        {
            bitmap.Save(ms, ImageFormat.Jpeg);
        }

        return ms.ToArray();
    }
}
