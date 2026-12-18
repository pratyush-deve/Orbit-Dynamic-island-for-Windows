using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Orbit.UI;
using DrawingColor = System.Drawing.Color;
using DrawingPen = System.Drawing.Pen;
using DrawingPointF = System.Drawing.PointF;

namespace Orbit.Services.DesktopInteraction;

public interface IAiCursorOverlayService
{
    void ShowMove(int physicalX, int physicalY);
    void ShowClick(int physicalX, int physicalY, DesktopMouseButton button);
    void SetColoringMode(bool active, string? color = null) { }
    void Hide();
    void HideImmediate() => Hide();
}

/// <summary>
/// Manages both:
/// 1. The enlarged, glowing purple Win32 hardware cursor while AI controls the pointer
///    (automatically restoring the user's exact native Windows cursor on completion or user takeover).
/// 2. The click-through, screenshot-excluded ORBIT AI aura & click-ripple overlay window.
/// </summary>
public sealed class AiCursorOverlayService : IAiCursorOverlayService, IDisposable
{
    private AiCursorOverlayWindow? _window;
    private CancellationTokenSource? _delayedHideCts;
    private readonly object _gate = new();
    private bool _disposed;

    public AiCursorOverlayService()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Win32PurpleCursorManager.RestoreSystemCursors();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Win32PurpleCursorManager.RestoreSystemCursors();
    }

    public void ShowMove(int physicalX, int physicalY)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        CancelPendingDelayedHide();
        Win32PurpleCursorManager.ActivatePurpleAiCursor();

        app.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _window ??= new AiCursorOverlayWindow();
            _window.MoveToPhysicalPoint(physicalX, physicalY);
        });
    }

    public void ShowClick(int physicalX, int physicalY, DesktopMouseButton button)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        CancelPendingDelayedHide();
        Win32PurpleCursorManager.ActivatePurpleAiCursor();

        app.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _window ??= new AiCursorOverlayWindow();
            _window.MoveToPhysicalPoint(physicalX, physicalY);
            _window.PulseClick();
        });
    }

    public void SetColoringMode(bool active, string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        if (active)
        {
            CancelPendingDelayedHide();
            Win32PurpleCursorManager.ActivatePurpleAiCursor();
        }

        app.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            _window ??= new AiCursorOverlayWindow();
            _window.SetColoringMode(active, color);
        });
    }

    public void Hide()
    {
        var app = Application.Current;
        if (app?.Dispatcher == null)
        {
            Win32PurpleCursorManager.RestoreSystemCursors();
            return;
        }

        CancellationTokenSource cts;
        lock (_gate)
        {
            _delayedHideCts?.Cancel();
            _delayedHideCts?.Dispose();
            _delayedHideCts = new CancellationTokenSource();
            cts = _delayedHideCts;
        }

        // Brief 180ms settle on normal completion so final click ripple is visible,
        // cancelled immediately if another AI move begins or if HideImmediate() runs.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, cts.Token).ConfigureAwait(false);
                RestoreAndHideNow(app);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public void HideImmediate()
    {
        CancelPendingDelayedHide();
        Win32PurpleCursorManager.RestoreSystemCursors();

        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            if (_window != null)
            {
                _window.SetColoringMode(false);
                if (_window.IsVisible)
                {
                    _window.Hide();
                }
            }
        });
    }

    private void RestoreAndHideNow(Application app)
    {
        Win32PurpleCursorManager.RestoreSystemCursors();
        app.Dispatcher.InvokeAsync(() =>
        {
            if (_window != null)
            {
                _window.SetColoringMode(false);
                if (_window.IsVisible)
                {
                    _window.Hide();
                }
            }
        });
    }

    private void CancelPendingDelayedHide()
    {
        lock (_gate)
        {
            try { _delayedHideCts?.Cancel(); } catch { }
            _delayedHideCts?.Dispose();
            _delayedHideCts = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HideImmediate();
    }
}

/// <summary>
/// Swaps the active Win32 pointer cursors (Arrow, Hand, IBeam) to an enlarged, anti-aliased
/// 32-bit ARGB purple glowing AI cursor while ORBIT controls the pointer, and restores the
/// user's exact native Windows cursors immediately upon completion or physical takeover.
/// </summary>
internal static class Win32PurpleCursorManager
{
    private const uint IMAGE_CURSOR = 2;
    private const uint LR_SHARED = 0x00008000;
    private const uint SPI_SETCURSORS = 0x0057;

    private static readonly uint[] ManagedCursorIds =
    [
        32512, // OCR_NORMAL (Arrow)
        32513, // OCR_IBEAM  (Text select)
        32649  // OCR_HAND   (Link / button hand)
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hInst, IntPtr lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CopyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    private static readonly object Sync = new();
    private static readonly Dictionary<uint, IntPtr> SavedSystemCursors = new();
    private static bool _isPurpleActive;

    public static void ActivatePurpleAiCursor()
    {
        lock (Sync)
        {
            if (_isPurpleActive) return;

            try
            {
                SavedSystemCursors.Clear();
                foreach (uint id in ManagedCursorIds)
                {
                    IntPtr shared = LoadImage(IntPtr.Zero, (IntPtr)id, IMAGE_CURSOR, 0, 0, LR_SHARED);
                    if (shared != IntPtr.Zero)
                    {
                        IntPtr savedCopy = CopyIcon(shared);
                        if (savedCopy != IntPtr.Zero)
                        {
                            SavedSystemCursors[id] = savedCopy;
                        }
                    }
                }

                using Bitmap cursorBmp = RenderGlowingPurpleArrowBitmap(out uint hotX, out uint hotY);
                bool anyApplied = false;

                foreach (uint id in ManagedCursorIds)
                {
                    IntPtr hPurple = CreateCursorFromBitmap(cursorBmp, hotX, hotY);
                    if (hPurple != IntPtr.Zero)
                    {
                        if (SetSystemCursor(hPurple, id))
                        {
                            anyApplied = true;
                        }
                        else
                        {
                            DestroyIcon(hPurple);
                        }
                    }
                }

                _isPurpleActive = anyApplied;
                if (!_isPurpleActive)
                {
                    CleanupUnconsumedSavedHandles();
                }
            }
            catch
            {
                CleanupUnconsumedSavedHandles();
                _isPurpleActive = false;
            }
        }
    }

    public static void RestoreSystemCursors()
    {
        lock (Sync)
        {
            if (!_isPurpleActive && SavedSystemCursors.Count == 0) return;

            bool needSpiFallback = false;
            try
            {
                foreach (uint id in ManagedCursorIds)
                {
                    if (SavedSystemCursors.TryGetValue(id, out IntPtr saved) && saved != IntPtr.Zero)
                    {
                        if (!SetSystemCursor(saved, id))
                        {
                            DestroyIcon(saved);
                            needSpiFallback = true;
                        }
                    }
                    else
                    {
                        needSpiFallback = true;
                    }
                }
            }
            catch
            {
                needSpiFallback = true;
            }
            finally
            {
                SavedSystemCursors.Clear();
                _isPurpleActive = false;
                if (needSpiFallback)
                {
                    try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
                }
            }
        }
    }

    private static void CleanupUnconsumedSavedHandles()
    {
        foreach (var kv in SavedSystemCursors)
        {
            if (kv.Value != IntPtr.Zero)
            {
                try { DestroyIcon(kv.Value); } catch { }
            }
        }
        SavedSystemCursors.Clear();
    }

    private static Bitmap RenderGlowingPurpleArrowBitmap(out uint hotspotX, out uint hotspotY)
    {
        // 64x64 ARGB canvas gives generous room for a soft neon purple glow around a ~33px tall enlarged pointer
        hotspotX = 14;
        hotspotY = 12;

        var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(DrawingColor.Transparent);

        // Enlarged sleek arrow polygon (~1.55x larger than standard 20px Windows pointer)
        DrawingPointF[] arrowPts =
        [
            new(14f, 12f), // Tip (hotspot)
            new(14f, 43f), // Left vertical edge bottom
            new(21.5f, 35.5f), // Inner left notch
            new(27f, 47.5f), // Tail left
            new(32.5f, 45f), // Tail right
            new(27f, 33.5f), // Inner right notch
            new(37f, 33.5f)  // Right wing
        ];

        using var path = new GraphicsPath();
        path.AddPolygon(arrowPts);

        // Multi-layered soft radial purple outer glow (#A855F7 / #C084FC)
        (float width, int alpha, int r, int gr, int b)[] glowRings =
        [
            (18f, 18, 0xA8, 0x55, 0xF7),
            (14f, 30, 0xA8, 0x55, 0xF7),
            (10f, 48, 0xC0, 0x84, 0xFC),
            (6.5f, 82, 0xC0, 0x84, 0xFC),
            (3.8f, 130, 0xD8, 0xB4, 0xFE)
        ];

        foreach (var (penWidth, alpha, r, gr, b) in glowRings)
        {
            using var glowPen = new DrawingPen(DrawingColor.FromArgb(alpha, r, gr, b), penWidth)
            {
                LineJoin = LineJoin.Round
            };
            g.DrawPath(glowPen, path);
        }

        // Rich purple gradient fill (#E9D5FF tip sheen -> #A855F7 -> #6B21A8 deep purple tail)
        using (var fillBrush = new LinearGradientBrush(
                   new DrawingPointF(12f, 10f),
                   new DrawingPointF(38f, 48f),
                   DrawingColor.FromArgb(255, 0xD8, 0xB4, 0xFE),
                   DrawingColor.FromArgb(255, 0x7E, 0x22, 0xCE)))
        {
            var blend = new ColorBlend(3)
            {
                Colors =
                [
                    DrawingColor.FromArgb(255, 0xE9, 0xD5, 0xFF),
                    DrawingColor.FromArgb(255, 0xA8, 0x55, 0xF7),
                    DrawingColor.FromArgb(255, 0x6B, 0x21, 0xA8)
                ],
                Positions = [0.0f, 0.45f, 1.0f]
            };
            fillBrush.InterpolationColors = blend;
            g.FillPath(fillBrush, path);
        }

        // Crisp luminous lavender-white border so the cursor stands out on both dark and light apps
        using (var rimPen = new DrawingPen(DrawingColor.FromArgb(245, 0xFA, 0xF5, 0xFF), 2.1f)
               {
                   LineJoin = LineJoin.Round
               })
        {
            g.DrawPath(rimPen, path);
        }

        return bmp;
    }

    private static IntPtr CreateCursorFromBitmap(Bitmap bmp, uint hotspotX, uint hotspotY)
    {
        IntPtr hTempIcon = IntPtr.Zero;
        ICONINFO info = default;
        try
        {
            hTempIcon = bmp.GetHicon();
            if (hTempIcon == IntPtr.Zero) return IntPtr.Zero;

            if (!GetIconInfo(hTempIcon, out info))
            {
                return IntPtr.Zero;
            }

            info.fIcon = false;
            info.xHotspot = hotspotX;
            info.yHotspot = hotspotY;
            return CreateIconIndirect(ref info);
        }
        finally
        {
            if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
            if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
            if (hTempIcon != IntPtr.Zero) DestroyIcon(hTempIcon);
        }
    }
}
