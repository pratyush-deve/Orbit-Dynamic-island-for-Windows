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
    bool IsWorkingHighlightActive => false;
    void SetWorkingHighlight(bool active) { }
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
    private volatile bool _workingHighlightActive;
    private bool _disposed;

    public bool IsWorkingHighlightActive => _workingHighlightActive;

    public AiCursorOverlayService()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Win32PurpleCursorManager.RestoreSystemCursors();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Win32PurpleCursorManager.RestoreSystemCursors();
    }

    public void SetWorkingHighlight(bool active)
    {
        if (_disposed) return;

        if (active)
        {
            CancelPendingDelayedHide();
            _workingHighlightActive = true;

            var app = Application.Current;
            if (app?.Dispatcher == null) return;

            // Only swap the native Win32 cursor to the glowing purple arrow (no floating circle overlay).
            Win32PurpleCursorManager.ActivatePurpleAiCursor();
            return;
        }

        if (!_workingHighlightActive) return;
        _workingHighlightActive = false;
        CancelPendingDelayedHide();

        var currentApp = Application.Current;
        if (currentApp?.Dispatcher == null) return;

        Win32PurpleCursorManager.RestoreSystemCursors();
        currentApp.Dispatcher.InvokeAsync(HideOverlayWindow);
    }

    public void ShowMove(int physicalX, int physicalY)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        CancelPendingDelayedHide();
        Win32PurpleCursorManager.ActivatePurpleAiCursor();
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
        if (_workingHighlightActive)
        {
            // Keep the purple cursor and aura active for the entire AI working state.
            return;
        }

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
                if (_workingHighlightActive) return;
                RestoreAndHideNow(app);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public void HideImmediate()
    {
        _workingHighlightActive = false;
        CancelPendingDelayedHide();
        Win32PurpleCursorManager.RestoreSystemCursors();

        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(HideOverlayWindow);
    }

    private void RestoreAndHideNow(Application app)
    {
        if (_workingHighlightActive) return;
        Win32PurpleCursorManager.RestoreSystemCursors();
        app.Dispatcher.InvokeAsync(() =>
        {
            if (_workingHighlightActive) return;
            HideOverlayWindow();
        });
    }

    private void HideOverlayWindow()
    {
        if (_window != null)
        {
            _window.SetColoringMode(false);
            if (_window.IsVisible)
            {
                _window.Hide();
            }
        }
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
        32512, // OCR_NORMAL      (Arrow)
        32513, // OCR_IBEAM       (Text select)
        32514, // OCR_WAIT        (Busy spinner)
        32649, // OCR_HAND        (Link / button hand)
        32650  // OCR_APPSTARTING (Arrow + busy spinner)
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
        // 64x64 ARGB canvas gives generous margin on all sides for the neon purple outer glow
        // around a bold ~36px pointer matching the glowing purple-and-white-outline AI cursor.
        hotspotX = 14;
        hotspotY = 11;

        var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(DrawingColor.Transparent);

        // Bold classic AI cursor arrow with crisp wings and chunky tail
        DrawingPointF[] arrowPts =
        [
            new(14f, 11f),   // Tip (hotspot)
            new(18.2f, 41.5f), // Left lower wing
            new(26.2f, 36.2f), // Inner left notch
            new(32.5f, 48.0f), // Tail left
            new(39.0f, 44.5f), // Tail right
            new(32.8f, 32.8f), // Inner right notch
            new(42.5f, 29.8f)  // Right wing
        ];

        using var path = new GraphicsPath();
        path.AddPolygon(arrowPts);

        // Multi-layered luminous neon purple outer glow (#A855F7 / #C084FC / #7C3AED)
        (float width, int alpha, int r, int gr, int b)[] glowRings =
        [
            (20f, 22, 0x7C, 0x3A, 0xED),
            (15.5f, 36, 0x93, 0x33, 0xEA),
            (11.5f, 58, 0xA8, 0x55, 0xF7),
            (8.0f, 92, 0xC0, 0x84, 0xFC),
            (5.0f, 145, 0xD8, 0xB4, 0xFE)
        ];

        foreach (var (penWidth, alpha, r, gr, b) in glowRings)
        {
            using var glowPen = new DrawingPen(DrawingColor.FromArgb(alpha, r, gr, b), penWidth)
            {
                LineJoin = LineJoin.Round
            };
            g.DrawPath(glowPen, path);
        }

        // Rich vibrant neon purple fill matching reference (#B14EFF -> #8B3CF7 -> #7C3AED)
        using (var fillBrush = new LinearGradientBrush(
                   new DrawingPointF(14f, 11f),
                   new DrawingPointF(40f, 48f),
                   DrawingColor.FromArgb(255, 0xA8, 0x55, 0xF7),
                   DrawingColor.FromArgb(255, 0x7C, 0x3A, 0xED)))
        {
            var blend = new ColorBlend(3)
            {
                Colors =
                [
                    DrawingColor.FromArgb(255, 0xA8, 0x55, 0xF7),
                    DrawingColor.FromArgb(255, 0x93, 0x33, 0xEA),
                    DrawingColor.FromArgb(255, 0x7E, 0x22, 0xCE)
                ],
                Positions = [0.0f, 0.55f, 1.0f]
            };
            fillBrush.InterpolationColors = blend;
            g.FillPath(fillBrush, path);
        }

        // Crisp glowing pure-white outline so the arrow pops brightly on every background
        using (var rimPen = new DrawingPen(DrawingColor.FromArgb(255, 0xFF, 0xFF, 0xFF), 2.6f)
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
