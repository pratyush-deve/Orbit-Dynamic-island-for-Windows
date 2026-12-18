using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Orbit.Platform.Windows;
using Color = System.Windows.Media.Color;

namespace Orbit.UI;

public partial class AiCursorOverlayWindow : Window
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int nIndex, int dwNewLong);

    private bool _breathingStarted;

    public AiCursorOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int exStyle = GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
                SetWindowLong(
                    hwnd,
                    NativeMethods.GWL_EXSTYLE,
                    exStyle | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
                // Exclude the AI cursor overlay from GDI/WGC screenshots so AI observations stay clean
                SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            }
        };
    }

    public void MoveToPhysicalPoint(int physX, int physY)
    {
        if (!IsVisible)
        {
            Show();
            StartBreathingIfNeeded();
        }

        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? (96.0 / Math.Max(1.0, VisualTreeHelper.GetDpi(this).PixelsPerInchX));
        double scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? (96.0 / Math.Max(1.0, VisualTreeHelper.GetDpi(this).PixelsPerInchY));

        // Offset slightly (+6,+8 px) so the ambient glow surrounds the full body of the enlarged purple arrow cursor
        double targetLeft = (physX + 6) * scaleX - (Width / 2.0);
        double targetTop = (physY + 8) * scaleY - (Height / 2.0);

        // Set directly without animation lag so the glow stays locked to the real cursor at 60+ FPS
        Left = targetLeft;
        Top = targetTop;
    }

    public void PulseClick()
    {
        var fade = new DoubleAnimation(0.95, 0.0, TimeSpan.FromMilliseconds(320));
        var growW = new DoubleAnimation(26, 72, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var growH = new DoubleAnimation(26, 72, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        ClickRipple.BeginAnimation(OpacityProperty, fade);
        ClickRipple.BeginAnimation(WidthProperty, growW);
        ClickRipple.BeginAnimation(HeightProperty, growH);
    }

    public void SetColoringMode(bool active, string? colorName = null)
    {
        if (!active)
        {
            ColoringBrushRing.BeginAnimation(OpacityProperty, null);
            ColoringBrushRing.Opacity = 0.0;
            BrushSpinTransform.BeginAnimation(RotateTransform.AngleProperty, null);
            AuraInnerStop.Color = Color.FromArgb(0x78, 0xC0, 0x84, 0xFC);
            return;
        }

        Color paint = ResolvePaintColor(colorName);
        ColoringBrushRing.Stroke = new SolidColorBrush(paint);
        AuraInnerStop.Color = Color.FromArgb(0x8A, paint.R, paint.G, paint.B);
        ColoringBrushRing.Opacity = 0.92;

        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1100))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        BrushSpinTransform.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private void StartBreathingIfNeeded()
    {
        if (_breathingStarted) return;
        _breathingStarted = true;

        var breathe = new DoubleAnimation(0.68, 1.0, TimeSpan.FromMilliseconds(750))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        OuterAura.BeginAnimation(OpacityProperty, breathe);
    }

    private static Color ResolvePaintColor(string? colorName)
    {
        if (string.IsNullOrWhiteSpace(colorName)) return Color.FromRgb(0xC0, 0x84, 0xFC);
        string c = colorName.Trim().ToLowerInvariant();
        return c switch
        {
            "red" => Color.FromRgb(0xEF, 0x44, 0x44),
            "green" => Color.FromRgb(0x10, 0xB9, 0x81),
            "blue" => Color.FromRgb(0x3B, 0x82, 0xF6),
            "cyan" => Color.FromRgb(0x38, 0xBD, 0xF8),
            "yellow" => Color.FromRgb(0xF5, 0x9E, 0x0B),
            "orange" => Color.FromRgb(0xF9, 0x73, 0x16),
            "pink" => Color.FromRgb(0xEC, 0x48, 0x99),
            "purple" => Color.FromRgb(0xC0, 0x84, 0xFC),
            "white" => Color.FromRgb(0xF8, 0xFA, 0xFC),
            _ when c.StartsWith('#') => TryParseHex(c),
            _ => Color.FromRgb(0xC0, 0x84, 0xFC)
        };
    }

    private static Color TryParseHex(string hex)
    {
        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(hex) is Color parsed) return parsed;
        }
        catch { }
        return Color.FromRgb(0xC0, 0x84, 0xFC);
    }
}
