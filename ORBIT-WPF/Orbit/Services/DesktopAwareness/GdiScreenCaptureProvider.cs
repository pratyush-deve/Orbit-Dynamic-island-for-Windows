using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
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
}
