using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Orbit.Platform.Windows;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Orientation = System.Windows.Controls.Orientation;
using Size = System.Windows.Size;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Orbit.UI;

/// <summary>
/// Full-virtual-screen click-through overlay window for OpenSky-style live visual cards,
/// labels, bounding boxes, and pointer lines on the desktop.
/// </summary>
public sealed class DesktopVisualOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int nIndex, int dwNewLong);

    private sealed record ColorableShapeState(
        double LeftDip,
        double TopDip,
        double WidthDip,
        double HeightDip,
        Color AccentColor,
        Canvas StrokesCanvas,
        WpfRectangle FillBackdrop);

    private sealed record AnimatedPathState(
        Canvas Container,
        Color StrokeColor,
        double Thickness,
        string? LabelText,
        double MinX,
        double MinY,
        double MaxX);

    private readonly Canvas _canvas;
    private readonly Dictionary<string, ColorableShapeState> _colorableShapes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AnimatedPathState> _animatedPaths = new(StringComparer.Ordinal);

    public DesktopVisualOverlayWindow()
    {
        Title = "ORBIT Live Overlay";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;

        _canvas = new Canvas
        {
            Background = Brushes.Transparent,
            IsHitTestVisible = false
        };
        Content = _canvas;

        SyncBoundsToVirtualScreen();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int exStyle = GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            SetWindowLong(
                hwnd,
                NativeMethods.GWL_EXSTYLE,
                exStyle | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
            // Intentionally keep DesktopVisualOverlayWindow visible in GDI screenshots so Antigravity
            // can visually confirm drawn outlines before coloring and verify the final colored picture.
        }
    }

    private void SyncBoundsToVirtualScreen()
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = Math.Max(1, SystemParameters.VirtualScreenWidth);
        Height = Math.Max(1, SystemParameters.VirtualScreenHeight);
    }

    private (double X, double Y) NormalizedToCanvasDip(int normX, int normY)
    {
        SyncBoundsToVirtualScreen();
        double cx = Math.Clamp(normX, 0, 1000) / 1000.0 * Width;
        double cy = Math.Clamp(normY, 0, 1000) / 1000.0 * Height;
        return (cx, cy);
    }

    public void AddLabel(int normX, int normY, string text, string? color = null)
    {
        EnsureShown();
        var (cx, cy) = NormalizedToCanvasDip(normX, normY);
        Color accent = ResolveOverlayColor(color, Color.FromRgb(0x8B, 0x5C, 0xF6));

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.0
        };

        var card = BuildCardBadge(text, accent);
        var pointer = new Polygon
        {
            Points = new PointCollection { new System.Windows.Point(0, 0), new System.Windows.Point(14, 0), new System.Windows.Point(7, 10) },
            Fill = new SolidColorBrush(accent),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0)
        };

        stack.Children.Add(card);
        stack.Children.Add(pointer);

        stack.Measure(new Size(Width * 0.4, Height));
        Size desired = stack.DesiredSize;

        double left = Math.Clamp(cx - (desired.Width / 2.0), 8, Math.Max(8, Width - desired.Width - 8));
        double top = cy - desired.Height;
        if (top < 8)
        {
            top = Math.Min(Height - desired.Height - 8, cy + 8);
        }

        Canvas.SetLeft(stack, left);
        Canvas.SetTop(stack, top);
        _canvas.Children.Add(stack);
        AnimateFadeIn(stack);
    }

    public void AddBox(int normX, int normY, int normW, int normH, string? text, string? color = null)
    {
        EnsureShown();
        var (cx, cy) = NormalizedToCanvasDip(normX, normY);
        double w = Math.Max(16, Math.Clamp(normW, 1, 1000) / 1000.0 * Width);
        double h = Math.Max(16, Math.Clamp(normH, 1, 1000) / 1000.0 * Height);
        Color stroke = ResolveOverlayColor(color, Color.FromRgb(0x38, 0xBD, 0xF8));

        var container = new Canvas { IsHitTestVisible = false, Opacity = 0.0 };

        var box = new Border
        {
            Width = w,
            Height = h,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(3),
            BorderBrush = new SolidColorBrush(stroke),
            Background = new SolidColorBrush(Color.FromArgb(0x22, stroke.R, stroke.G, stroke.B)),
            Effect = new DropShadowEffect
            {
                Color = stroke,
                BlurRadius = 14,
                ShadowDepth = 0,
                Opacity = 0.85
            }
        };

        Canvas.SetLeft(box, cx);
        Canvas.SetTop(box, cy);
        container.Children.Add(box);

        if (!string.IsNullOrWhiteSpace(text))
        {
            var badge = BuildCardBadge(text, stroke);
            badge.Measure(new Size(Width * 0.4, Height));
            double badgeTop = cy - badge.DesiredSize.Height - 6;
            if (badgeTop < 8) badgeTop = cy + 6;
            Canvas.SetLeft(badge, Math.Max(8, cx));
            Canvas.SetTop(badge, badgeTop);
            container.Children.Add(badge);
        }

        _canvas.Children.Add(container);
        AnimateFadeIn(container);
    }

    public void AddCircle(int normX, int normY, int normW, int normH, string? text, string? color = null)
    {
        EnsureShown();
        var (cx, cy) = NormalizedToCanvasDip(normX, normY);
        double w = Math.Max(20, Math.Clamp(normW, 1, 1000) / 1000.0 * Width);
        double h = Math.Max(20, Math.Clamp(normH, 1, 1000) / 1000.0 * Height);
        Color stroke = ResolveOverlayColor(color, Color.FromRgb(0x10, 0xB9, 0x81));

        var container = new Canvas { IsHitTestVisible = false, Opacity = 0.0 };
        var ellipse = new Ellipse
        {
            Width = w,
            Height = h,
            Stroke = new SolidColorBrush(stroke),
            StrokeThickness = 3.5,
            Fill = new SolidColorBrush(Color.FromArgb(0x1F, stroke.R, stroke.G, stroke.B)),
            Effect = new DropShadowEffect
            {
                Color = stroke,
                BlurRadius = 14,
                ShadowDepth = 0,
                Opacity = 0.88
            }
        };

        Canvas.SetLeft(ellipse, cx);
        Canvas.SetTop(ellipse, cy);
        container.Children.Add(ellipse);

        if (!string.IsNullOrWhiteSpace(text))
        {
            var badge = BuildCardBadge(text, stroke);
            badge.Measure(new Size(Width * 0.4, Height));
            double badgeLeft = Math.Clamp(cx + (w / 2.0) - (badge.DesiredSize.Width / 2.0), 8, Math.Max(8, Width - badge.DesiredSize.Width - 8));
            double badgeTop = cy - badge.DesiredSize.Height - 6;
            if (badgeTop < 8) badgeTop = cy + h + 6;
            Canvas.SetLeft(badge, badgeLeft);
            Canvas.SetTop(badge, badgeTop);
            container.Children.Add(badge);
        }

        _canvas.Children.Add(container);
        AnimateFadeIn(container);
    }

    public void AddLine(int normX1, int normY1, int normX2, int normY2, string? text, string? color = null, bool withArrowHead = false)
    {
        EnsureShown();
        var (x1, y1) = NormalizedToCanvasDip(normX1, normY1);
        var (x2, y2) = NormalizedToCanvasDip(normX2, normY2);
        Color stroke = ResolveOverlayColor(color, Color.FromRgb(0x38, 0xBD, 0xF8));

        var container = new Canvas { IsHitTestVisible = false, Opacity = 0.0 };
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = new SolidColorBrush(stroke),
            StrokeThickness = 4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect
            {
                Color = stroke,
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = 0.85
            }
        };
        container.Children.Add(line);

        if (withArrowHead)
        {
            double angle = Math.Atan2(y2 - y1, x2 - x1);
            const double headLen = 18.0;
            const double headAngle = Math.PI / 6.0;
            var pTip = new System.Windows.Point(x2, y2);
            var pLeft = new System.Windows.Point(
                x2 - headLen * Math.Cos(angle - headAngle),
                y2 - headLen * Math.Sin(angle - headAngle));
            var pRight = new System.Windows.Point(
                x2 - headLen * Math.Cos(angle + headAngle),
                y2 - headLen * Math.Sin(angle + headAngle));

            var head = new Polygon
            {
                Points = new PointCollection { pTip, pLeft, pRight },
                Fill = new SolidColorBrush(stroke)
            };
            container.Children.Add(head);
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var badge = BuildCardBadge(text, stroke);
            badge.Measure(new Size(Width * 0.4, Height));
            double midX = (x1 + x2) / 2.0 - (badge.DesiredSize.Width / 2.0);
            double midY = (y1 + y2) / 2.0 - badge.DesiredSize.Height - 8;
            Canvas.SetLeft(badge, Math.Clamp(midX, 8, Math.Max(8, Width - badge.DesiredSize.Width - 8)));
            Canvas.SetTop(badge, Math.Max(8, midY));
            container.Children.Add(badge);
        }

        _canvas.Children.Add(container);
        AnimateFadeIn(container);
    }

    public void BeginColorableShape(
        string shapeId,
        string shapeKind,
        int normX,
        int normY,
        int normW,
        int normH,
        string? text,
        string? color = null,
        IReadOnlyList<(int NormX, int NormY)>? polygonPoints = null,
        bool drawOutline = false)
    {
        EnsureShown();
        Color accent = ResolveOverlayColor(color, Color.FromRgb(0xC0, 0x84, 0xFC));

        double cx, cy, w, h;
        Geometry clipGeometry;

        if (polygonPoints != null && polygonPoints.Count >= 3)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            var dipPts = new List<System.Windows.Point>(polygonPoints.Count);
            foreach (var (px, py) in polygonPoints)
            {
                var (dx, dy) = NormalizedToCanvasDip(px, py);
                dipPts.Add(new System.Windows.Point(dx, dy));
                if (dx < minX) minX = dx;
                if (dy < minY) minY = dy;
                if (dx > maxX) maxX = dx;
                if (dy > maxY) maxY = dy;
            }

            cx = minX;
            cy = minY;
            w = Math.Max(24, maxX - minX);
            h = Math.Max(24, maxY - minY);

            var figure = new PathFigure
            {
                StartPoint = new System.Windows.Point(dipPts[0].X - cx, dipPts[0].Y - cy),
                IsClosed = true,
                IsFilled = true
            };
            for (int i = 1; i < dipPts.Count; i++)
            {
                figure.Segments.Add(new LineSegment(new System.Windows.Point(dipPts[i].X - cx, dipPts[i].Y - cy), isStroked: true));
            }
            clipGeometry = new PathGeometry([figure]);
        }
        else
        {
            (cx, cy) = NormalizedToCanvasDip(normX, normY);
            w = Math.Max(24, Math.Clamp(normW, 1, 1000) / 1000.0 * Width);
            h = Math.Max(24, Math.Clamp(normH, 1, 1000) / 1000.0 * Height);
            bool isCircle = IsCircleKind(shapeKind);
            clipGeometry = isCircle
                ? new EllipseGeometry(new System.Windows.Point(w / 2.0, h / 2.0), w / 2.0, h / 2.0)
                : new RectangleGeometry(new Rect(0, 0, w, h), 12, 12);
        }

        var container = new Canvas { IsHitTestVisible = false, Opacity = 1.0 };

        var clippedPaintRoot = new Canvas
        {
            Width = w,
            Height = h,
            IsHitTestVisible = false,
            Clip = clipGeometry
        };
        Canvas.SetLeft(clippedPaintRoot, cx);
        Canvas.SetTop(clippedPaintRoot, cy);

        var fillBackdrop = new WpfRectangle { Width = w, Height = h, Fill = Brushes.Transparent, Opacity = 0.0 };
        var strokesCanvas = new Canvas { Width = w, Height = h, IsHitTestVisible = false };
        clippedPaintRoot.Children.Add(fillBackdrop);
        clippedPaintRoot.Children.Add(strokesCanvas);
        container.Children.Add(clippedPaintRoot);

        if (drawOutline)
        {
            if (polygonPoints != null && polygonPoints.Count >= 3)
            {
                var poly = new Polygon
                {
                    Stroke = new SolidColorBrush(accent),
                    StrokeThickness = 3.5,
                    Fill = Brushes.Transparent,
                    StrokeLineJoin = PenLineJoin.Round
                };
                foreach (var (px, py) in polygonPoints)
                {
                    var (dx, dy) = NormalizedToCanvasDip(px, py);
                    poly.Points.Add(new System.Windows.Point(dx - cx, dy - cy));
                }
                Canvas.SetLeft(poly, cx);
                Canvas.SetTop(poly, cy);
                container.Children.Add(poly);
            }
            else if (IsCircleKind(shapeKind))
            {
                var outline = new Ellipse
                {
                    Width = w,
                    Height = h,
                    Stroke = new SolidColorBrush(accent),
                    StrokeThickness = 3.5,
                    Fill = Brushes.Transparent
                };
                Canvas.SetLeft(outline, cx);
                Canvas.SetTop(outline, cy);
                container.Children.Add(outline);
            }
            else
            {
                var outline = new Border
                {
                    Width = w,
                    Height = h,
                    CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(3),
                    BorderBrush = new SolidColorBrush(accent),
                    Background = Brushes.Transparent
                };
                Canvas.SetLeft(outline, cx);
                Canvas.SetTop(outline, cy);
                container.Children.Add(outline);
            }
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var badge = BuildCardBadge(text, accent);
            badge.Measure(new Size(Width * 0.4, Height));
            double badgeLeft = Math.Clamp(cx + (w / 2.0) - (badge.DesiredSize.Width / 2.0), 8, Math.Max(8, Width - badge.DesiredSize.Width - 8));
            double badgeTop = cy - badge.DesiredSize.Height - 6;
            if (badgeTop < 8) badgeTop = cy + h + 6;
            Canvas.SetLeft(badge, badgeLeft);
            Canvas.SetTop(badge, badgeTop);
            container.Children.Add(badge);
        }

        _colorableShapes[shapeId] = new ColorableShapeState(cx, cy, w, h, accent, strokesCanvas, fillBackdrop);
        _canvas.Children.Add(container);
    }

    public void AddColoringBrushStroke(
        string shapeId,
        int fromNormX,
        int fromNormY,
        int toNormX,
        int toNormY,
        string? color = null)
    {
        if (!_colorableShapes.TryGetValue(shapeId, out var state)) return;

        var (x1, y1) = NormalizedToCanvasDip(fromNormX, fromNormY);
        var (x2, y2) = NormalizedToCanvasDip(toNormX, toNormY);
        Color strokeColor = string.IsNullOrWhiteSpace(color)
            ? state.AccentColor
            : ResolveOverlayColor(color, state.AccentColor);

        double brushThickness = Math.Clamp(Math.Min(state.WidthDip, state.HeightDip) * 0.22, 16.0, 48.0);
        var brushStroke = new Line
        {
            X1 = x1 - state.LeftDip,
            Y1 = y1 - state.TopDip,
            X2 = x2 - state.LeftDip,
            Y2 = y2 - state.TopDip,
            Stroke = new SolidColorBrush(Color.FromArgb(0xB8, strokeColor.R, strokeColor.G, strokeColor.B)),
            StrokeThickness = brushThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };

        state.StrokesCanvas.Children.Add(brushStroke);
    }

    public void CompleteColorableShape(string shapeId)
    {
        _colorableShapes.Remove(shapeId);
    }

    private static bool IsCircleKind(string? shapeKind)
    {
        if (string.IsNullOrWhiteSpace(shapeKind)) return false;
        string s = shapeKind.Trim().ToLowerInvariant();
        return s is "circle" or "ellipse" or "oval" or "round";
    }

    public string BeginAnimatedPath(string pathId, string? text = null, string? color = null, double thickness = 4.0)
    {
        EnsureShown();
        Color stroke = ResolveOverlayColor(color, Color.FromRgb(0xC0, 0x84, 0xFC));
        var container = new Canvas { IsHitTestVisible = false, Opacity = 1.0 };
        _canvas.Children.Add(container);
        _animatedPaths[pathId] = new AnimatedPathState(container, stroke, Math.Clamp(thickness, 1.5, 24.0), text, double.MaxValue, double.MaxValue, double.MinValue);
        return pathId;
    }

    public void AddAnimatedPathSegment(string pathId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null, double thickness = 4.0)
    {
        if (!_animatedPaths.TryGetValue(pathId, out var state)) return;
        var (x1, y1) = NormalizedToCanvasDip(fromNormX, fromNormY);
        var (x2, y2) = NormalizedToCanvasDip(toNormX, toNormY);
        Color strokeColor = string.IsNullOrWhiteSpace(color) ? state.StrokeColor : ResolveOverlayColor(color, state.StrokeColor);
        double strokeWidth = thickness > 0 ? Math.Clamp(thickness, 1.5, 24.0) : state.Thickness;

        var seg = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = new SolidColorBrush(strokeColor),
            StrokeThickness = strokeWidth,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect
            {
                Color = strokeColor,
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = 0.85
            }
        };
        state.Container.Children.Add(seg);
        _animatedPaths[pathId] = state with
        {
            MinX = Math.Min(state.MinX, Math.Min(x1, x2)),
            MinY = Math.Min(state.MinY, Math.Min(y1, y2)),
            MaxX = Math.Max(state.MaxX, Math.Max(x1, x2))
        };
    }

    public void CompleteAnimatedPath(string pathId, bool withArrowHead = false, int tailNormX = 0, int tailNormY = 0, int tipNormX = 0, int tipNormY = 0)
    {
        if (!_animatedPaths.TryGetValue(pathId, out var state)) return;

        if (withArrowHead)
        {
            var (x1, y1) = NormalizedToCanvasDip(tailNormX, tailNormY);
            var (x2, y2) = NormalizedToCanvasDip(tipNormX, tipNormY);
            double angle = Math.Atan2(y2 - y1, x2 - x1);
            const double headLen = 18.0;
            const double headAngle = Math.PI / 6.0;
            var pTip = new System.Windows.Point(x2, y2);
            var pLeft = new System.Windows.Point(x2 - headLen * Math.Cos(angle - headAngle), y2 - headLen * Math.Sin(angle - headAngle));
            var pRight = new System.Windows.Point(x2 - headLen * Math.Cos(angle + headAngle), y2 - headLen * Math.Sin(angle + headAngle));
            state.Container.Children.Add(new Polygon
            {
                Points = new PointCollection { pTip, pLeft, pRight },
                Fill = new SolidColorBrush(state.StrokeColor)
            });
        }

        if (!string.IsNullOrWhiteSpace(state.LabelText) && state.MinX < double.MaxValue)
        {
            var badge = BuildCardBadge(state.LabelText, state.StrokeColor);
            badge.Measure(new Size(Width * 0.4, Height));
            double centerX = (state.MinX + state.MaxX) / 2.0 - (badge.DesiredSize.Width / 2.0);
            double topY = state.MinY - badge.DesiredSize.Height - 8;
            if (topY < 8) topY = state.MinY + 8;
            Canvas.SetLeft(badge, Math.Clamp(centerX, 8, Math.Max(8, Width - badge.DesiredSize.Width - 8)));
            Canvas.SetTop(badge, topY);
            state.Container.Children.Add(badge);
        }

        _animatedPaths.Remove(pathId);
    }

    public void ClearAll()
    {
        _colorableShapes.Clear();
        _animatedPaths.Clear();
        _canvas.Children.Clear();
        if (IsVisible)
        {
            Hide();
        }
    }

    private void EnsureShown()
    {
        SyncBoundsToVirtualScreen();
        if (!IsVisible)
        {
            Show();
        }
    }

    private static Border BuildCardBadge(string text, Color? accent = null)
    {
        Color baseColor = accent ?? Color.FromRgb(0x8B, 0x5C, 0xF6);
        Color darkColor = Color.FromRgb(
            (byte)Math.Max(0, baseColor.R - 35),
            (byte)Math.Max(0, baseColor.G - 35),
            (byte)Math.Max(0, baseColor.B - 35));

        return new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 8, 14, 8),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            Background = new LinearGradientBrush(baseColor, darkColor, 45.0),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 3,
                Opacity = 0.45
            },
            Child = new TextBlock
            {
                Text = text,
                Foreground = Brushes.White,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 380
            }
        };
    }

    private static Color ResolveOverlayColor(string? colorName, Color defaultColor)
    {
        if (string.IsNullOrWhiteSpace(colorName)) return defaultColor;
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
            "purple" => Color.FromRgb(0x8B, 0x5C, 0xF6),
            "white" => Color.FromRgb(0xF8, 0xFA, 0xFC),
            _ when c.StartsWith('#') => TryParseHexColor(c, defaultColor),
            _ => defaultColor
        };
    }

    private static Color TryParseHexColor(string hex, Color fallback)
    {
        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(hex) is Color parsed) return parsed;
        }
        catch { }
        return fallback;
    }

    private static void AnimateFadeIn(UIElement element)
    {
        var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(OpacityProperty, anim);
    }
}
