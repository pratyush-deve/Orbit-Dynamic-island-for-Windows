using System;

namespace Orbit.Services.DesktopAwareness;

/// <summary>
/// Single authoritative converter between normalized <c>0..1000</c> model coordinates
/// and virtual-screen physical pixel coordinates.
/// </summary>
public static class CoordinateConverter
{
    public const int NormalizedMin = 0;
    public const int NormalizedMax = 1000;

    public static (int X, int Y) NormalizedToPhysical(
        double normX,
        double normY,
        int originX,
        int originY,
        int width,
        int height)
    {
        if (!double.IsFinite(normX) || !double.IsFinite(normY))
        {
            throw new ArgumentException("Normalized coordinates must be finite numbers.");
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Capture region dimensions must be positive.");
        }

        double clampedX = Math.Clamp(normX, NormalizedMin, NormalizedMax);
        double clampedY = Math.Clamp(normY, NormalizedMin, NormalizedMax);

        int physX = originX + (int)Math.Round((clampedX / NormalizedMax) * Math.Max(1, width - 1));
        int physY = originY + (int)Math.Round((clampedY / NormalizedMax) * Math.Max(1, height - 1));

        physX = Math.Clamp(physX, originX, originX + width - 1);
        physY = Math.Clamp(physY, originY, originY + height - 1);
        return (physX, physY);
    }

    public static (int X, int Y) PhysicalToNormalized(
        double physX,
        double physY,
        int originX,
        int originY,
        int width,
        int height)
    {
        if (!double.IsFinite(physX) || !double.IsFinite(physY))
        {
            return (0, 0);
        }

        if (width <= 0 || height <= 0)
        {
            return (0, 0);
        }

        double relX = (physX - originX) / Math.Max(1, width - 1);
        double relY = (physY - originY) / Math.Max(1, height - 1);

        int normX = Math.Clamp((int)Math.Round(relX * NormalizedMax), NormalizedMin, NormalizedMax);
        int normY = Math.Clamp((int)Math.Round(relY * NormalizedMax), NormalizedMin, NormalizedMax);
        return (normX, normY);
    }

    public static (int CenterX, int CenterY, int X, int Y, int W, int H) NormalizeBounds(
        DesktopBoundingRect rect,
        int originX,
        int originY,
        int width,
        int height)
    {
        if (width <= 0 || height <= 0)
        {
            return (0, 0, 0, 0, 0, 0);
        }

        var (nx1, ny1) = PhysicalToNormalized(rect.X, rect.Y, originX, originY, width, height);
        var (nx2, ny2) = PhysicalToNormalized(rect.X + rect.Width, rect.Y + rect.Height, originX, originY, width, height);
        var (cx, cy) = PhysicalToNormalized(rect.X + (rect.Width / 2.0), rect.Y + (rect.Height / 2.0), originX, originY, width, height);

        int nw = Math.Max(0, nx2 - nx1);
        int nh = Math.Max(0, ny2 - ny1);
        return (cx, cy, nx1, ny1, nw, nh);
    }
}
