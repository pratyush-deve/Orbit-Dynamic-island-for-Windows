using System;

namespace Orbit.Services.Mobile.RemotePc;

public enum RemotePcInputPacketType : byte
{
    MouseMove = 0x40,
    MouseButton = 0x41,
    MouseScroll = 0x42,
    KeyEvent = 0x43,
    TextInput = 0x44,
    ReleaseAll = 0x45,
    MouseMoveRelative = 0x46,
    MouseButtonRelative = 0x47
}

public enum RemotePcMouseButton : byte
{
    Left = 0,
    Right = 1,
    Middle = 2
}

public enum RemotePcMouseAction : byte
{
    Up = 0,
    Down = 1,
    Click = 2,
    DoubleClick = 3
}

public enum RemotePcKeyAction : byte
{
    Up = 0,
    Down = 1,
    Press = 2
}

[Flags]
public enum RemotePcModifierFlags : byte
{
    None = 0,
    Ctrl = 1 << 0,
    Alt = 1 << 1,
    Shift = 1 << 2,
    Win = 1 << 3
}

public readonly record struct RemotePcDisplayBounds(int Left, int Top, int Width, int Height);

public static class RemotePcCoordinateMapper
{
    /// <summary>
    /// Maps normalized [0, 1] coordinates on the captured monitor into
    /// Win32 SendInput MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK [0, 65535] space.
    /// Supports primary, secondary, and negative virtual-desktop coordinates.
    /// </summary>
    public static (int AbsX, int AbsY) MapNormalizedToVirtualDesktopAbsolute(
        double normX,
        double normY,
        RemotePcDisplayBounds targetMonitor,
        RemotePcDisplayBounds virtualDesktop)
    {
        if (double.IsNaN(normX) || double.IsInfinity(normX)) normX = 0.0;
        if (double.IsNaN(normY) || double.IsInfinity(normY)) normY = 0.0;

        double clampedX = Math.Clamp(normX, 0.0, 1.0);
        double clampedY = Math.Clamp(normY, 0.0, 1.0);

        double monitorWidthSpan = Math.Max(1, targetMonitor.Width - 1);
        double monitorHeightSpan = Math.Max(1, targetMonitor.Height - 1);

        double pixelX = targetMonitor.Left + clampedX * monitorWidthSpan;
        double pixelY = targetMonitor.Top + clampedY * monitorHeightSpan;

        double vdWidthSpan = Math.Max(1, virtualDesktop.Width - 1);
        double vdHeightSpan = Math.Max(1, virtualDesktop.Height - 1);

        int absX = (int)Math.Round((pixelX - virtualDesktop.Left) * 65535.0 / vdWidthSpan);
        int absY = (int)Math.Round((pixelY - virtualDesktop.Top) * 65535.0 / vdHeightSpan);

        return (Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535));
    }
}
