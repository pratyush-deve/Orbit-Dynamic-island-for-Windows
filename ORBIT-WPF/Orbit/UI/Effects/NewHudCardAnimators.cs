using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Orbit.UI.Components;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace Orbit.UI.Effects;

/// <summary>
/// Manages pooled, 30 FPS animations for all 6 slanted cards in NewHudHomeView.
/// Zero per-frame allocations; pauses automatically when collapsed, hidden, or scrolled off-screen.
/// </summary>
public sealed class NewHudCardAnimators : IDisposable
{
    private const double CanvasW = 220.0;
    private const double CanvasH = 168.0;

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly Random _rng = new();
    private readonly List<Action<double>> _updaters = new(6);
    private readonly List<Canvas> _canvases = new(6);
    private bool _disposed;
    private bool _isRunning;

    public NewHudCardAnimators()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33) // ~30 FPS
        };
        _timer.Tick += OnTick;
    }

    public void RegisterDevCard(SlantedCard card, Func<bool> isVisible)
    {
        var canvas = card.AnimationCanvas;
        _canvases.Add(canvas);

        string[] glyphs = ["{ }", "</>", "01", "fn()", "=>", "const", "git", "0x1F", "&&", "[]"];
        var monoFont = new WpfFontFamily("Cascadia Code, Consolas, Courier New");
        var normalBrush = CreateFrozenBrush(WpfColor.FromArgb(0x88, 0xC4, 0xB5, 0xFD));
        var brightBrush = CreateFrozenBrush(WpfColor.FromArgb(0xE0, 0xE9, 0xD5, 0xFF));

        var drops = new (TextBlock tb, double x, double y, double speed, bool bright)[12];
        for (int i = 0; i < drops.Length; i++)
        {
            bool bright = i % 4 == 0;
            var tb = new TextBlock
            {
                Text = glyphs[_rng.Next(glyphs.Length)],
                FontFamily = monoFont,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = bright ? brightBrush : normalBrush,
                Opacity = 0.45 + _rng.NextDouble() * 0.45
            };
            double x = 18 + i * 21;
            double y = _rng.NextDouble() * CanvasH;
            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            canvas.Children.Add(tb);
            drops[i] = (tb, x, y, 0.7 + _rng.NextDouble() * 0.9, bright);
        }

        _updaters.Add(_ =>
        {
            if (!isVisible()) return;
            double boost = card.IsHovered ? 2.1 : 1.0;
            for (int i = 0; i < drops.Length; i++)
            {
                ref var d = ref drops[i];
                d.y += d.speed * boost * 1.4;
                if (d.y > CanvasH + 16)
                {
                    d.y = -14;
                    d.tb.Text = glyphs[_rng.Next(glyphs.Length)];
                }
                Canvas.SetTop(d.tb, d.y);
            }
        });
    }

    public void RegisterAppsCard(SlantedCard card, Func<bool> isVisible)
    {
        var canvas = card.AnimationCanvas;
        _canvases.Add(canvas);

        var fillBrush = CreateFrozenBrush(WpfColor.FromArgb(0x30, 0x3B, 0x82, 0xF6));
        var strokeBrush = CreateFrozenBrush(WpfColor.FromArgb(0x70, 0x93, 0xC5, 0xFD));
        var barBrush = CreateFrozenBrush(WpfColor.FromArgb(0x88, 0xDB, 0xEA, 0xFE));

        var tiles = new (Border border, RotateTransform rot, double x, double y, double size, double speed, double tilt)[12];
        for (int i = 0; i < tiles.Length; i++)
        {
            double size = 16 + _rng.NextDouble() * 20;
            var rot = new RotateTransform();
            var titleBar = new WpfRectangle
            {
                Width = size * 0.45,
                Height = 2,
                Fill = barBrush,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(4, 4, 0, 0)
            };
            var border = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(5),
                Background = fillBrush,
                BorderBrush = strokeBrush,
                BorderThickness = new Thickness(1.2),
                Opacity = 0.45 + _rng.NextDouble() * 0.4,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = rot,
                Child = titleBar
            };
            double x = 20 + _rng.NextDouble() * (CanvasW - 60);
            double y = _rng.NextDouble() * CanvasH;
            Canvas.SetLeft(border, x);
            Canvas.SetTop(border, y);
            canvas.Children.Add(border);
            tiles[i] = (border, rot, x, y, size, 0.4 + _rng.NextDouble() * 0.55, (_rng.NextDouble() - 0.5) * 14.0);
        }

        _updaters.Add(tMs =>
        {
            if (!isVisible()) return;
            double boost = card.IsHovered ? 2.0 : 1.0;
            for (int i = 0; i < tiles.Length; i++)
            {
                ref var tile = ref tiles[i];
                tile.y -= tile.speed * boost * 1.3;
                if (tile.y < -36)
                {
                    tile.y = CanvasH + 28;
                    tile.x = 20 + _rng.NextDouble() * (CanvasW - 60);
                    Canvas.SetLeft(tile.border, tile.x);
                }
                Canvas.SetTop(tile.border, tile.y);
                tile.rot.Angle = tile.tilt + Math.Sin(tMs * 0.001 + tile.x) * 4.5;
            }
        });
    }

    public void RegisterAiCard(SlantedCard card, Func<bool> isVisible)
    {
        var canvas = card.AnimationCanvas;
        _canvases.Add(canvas);

        // Central pulsing radial aura
        var auraBrush = new RadialGradientBrush
        {
            Center = new System.Windows.Point(0.5, 0.5),
            GradientOrigin = new System.Windows.Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        auraBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x56, 0x10, 0xB9, 0x81), 0.0));
        auraBrush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0x00, 0x10, 0xB9, 0x81), 1.0));
        auraBrush.Freeze();

        var auraScale = new ScaleTransform(1.0, 1.0);
        var aura = new Ellipse
        {
            Width = 140,
            Height = 140,
            Fill = auraBrush,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = auraScale
        };
        Canvas.SetLeft(aura, (CanvasW - 140) / 2.0);
        Canvas.SetTop(aura, (CanvasH - 140) / 2.0);
        canvas.Children.Add(aura);

        // Pre-allocated pool of synaptic lines (15 nodes -> max 35 visible connections)
        var lineBrush = CreateFrozenBrush(WpfColor.FromArgb(0x90, 0x6E, 0xE7, 0xB7));
        var linePool = new Line[35];
        for (int i = 0; i < linePool.Length; i++)
        {
            var line = new Line
            {
                Stroke = lineBrush,
                StrokeThickness = 1.1,
                Visibility = Visibility.Collapsed
            };
            canvas.Children.Add(line);
            linePool[i] = line;
        }

        // 15 neural nodes
        var nodeBrush = CreateFrozenBrush(WpfColor.FromRgb(0xA7, 0xF3, 0xD0));
        var nodes = new (Ellipse el, double x, double y, double vx, double vy, double r)[15];
        for (int i = 0; i < nodes.Length; i++)
        {
            double r = 2.2 + _rng.NextDouble() * 2.0;
            var el = new Ellipse { Width = r * 2, Height = r * 2, Fill = nodeBrush };
            double x = 30 + _rng.NextDouble() * (CanvasW - 60);
            double y = 22 + _rng.NextDouble() * (CanvasH - 44);
            Canvas.SetLeft(el, x - r);
            Canvas.SetTop(el, y - r);
            canvas.Children.Add(el);
            nodes[i] = (el, x, y, (_rng.NextDouble() - 0.5) * 0.85, (_rng.NextDouble() - 0.5) * 0.85, r);
        }

        _updaters.Add(tMs =>
        {
            if (!isVisible()) return;
            double boost = card.IsHovered ? 1.9 : 1.0;

            double auraS = 0.88 + Math.Sin(tMs * 0.003 * boost) * 0.2;
            auraScale.ScaleX = auraS;
            auraScale.ScaleY = auraS;

            for (int i = 0; i < nodes.Length; i++)
            {
                ref var n = ref nodes[i];
                n.x += n.vx * boost;
                n.y += n.vy * boost;
                if (n.x < 25 || n.x > CanvasW - 25) n.vx *= -1;
                if (n.y < 18 || n.y > CanvasH - 18) n.vy *= -1;
                Canvas.SetLeft(n.el, n.x - n.r);
                Canvas.SetTop(n.el, n.y - n.r);
            }

            int lineIdx = 0;
            for (int i = 0; i < nodes.Length && lineIdx < linePool.Length; i++)
            {
                for (int j = i + 1; j < nodes.Length && lineIdx < linePool.Length; j++)
                {
                    double dx = nodes[i].x - nodes[j].x;
                    double dy = nodes[i].y - nodes[j].y;
                    double distSq = dx * dx + dy * dy;
                    if (distSq < 76.0 * 76.0)
                    {
                        double dist = Math.Sqrt(distSq);
                        var line = linePool[lineIdx++];
                        line.X1 = nodes[i].x;
                        line.Y1 = nodes[i].y;
                        line.X2 = nodes[j].x;
                        line.Y2 = nodes[j].y;
                        line.Opacity = (1.0 - dist / 76.0) * 0.65;
                        line.Visibility = Visibility.Visible;
                    }
                }
            }

            for (int k = lineIdx; k < linePool.Length; k++)
            {
                linePool[k].Visibility = Visibility.Collapsed;
            }
        });
    }

    public void RegisterCtrlCard(SlantedCard card, Func<bool> isVisible)
    {
        var canvas = card.AnimationCanvas;
        _canvases.Add(canvas);

        var ring1Rot = new RotateTransform();
        var ring1 = new Ellipse
        {
            Width = 108,
            Height = 108,
            Stroke = CreateFrozenBrush(WpfColor.FromArgb(0x47, 0xFC, 0xD3, 0x4D)),
            StrokeThickness = 1.3,
            StrokeDashArray = new DoubleCollection { 6, 4.5 },
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = ring1Rot
        };
        Canvas.SetLeft(ring1, (CanvasW - 108) / 2.0);
        Canvas.SetTop(ring1, (CanvasH - 108) / 2.0);
        canvas.Children.Add(ring1);

        var ring2Rot = new RotateTransform();
        var ring2 = new Ellipse
        {
            Width = 152,
            Height = 152,
            Stroke = CreateFrozenBrush(WpfColor.FromArgb(0x52, 0xF5, 0x9E, 0x0B)),
            StrokeThickness = 1.3,
            StrokeDashArray = new DoubleCollection { 3, 6 },
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = ring2Rot
        };
        Canvas.SetLeft(ring2, (CanvasW - 152) / 2.0);
        Canvas.SetTop(ring2, (CanvasH - 152) / 2.0);
        canvas.Children.Add(ring2);

        var barBrush = CreateFrozenBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
        var bars = new WpfRectangle[16];
        for (int i = 0; i < bars.Length; i++)
        {
            var rect = new WpfRectangle
            {
                Width = 5,
                Height = 20,
                RadiusX = 2.5,
                RadiusY = 2.5,
                Fill = barBrush,
                Opacity = 0.45
            };
            Canvas.SetLeft(rect, 46 + i * 12);
            Canvas.SetTop(rect, CanvasH - 36);
            canvas.Children.Add(rect);
            bars[i] = rect;
        }

        _updaters.Add(tMs =>
        {
            if (!isVisible()) return;
            bool hovered = card.IsHovered;
            double boost = hovered ? 1.8 : 1.0;

            ring1Rot.Angle = (tMs * 0.04 * boost) % 360.0;
            ring2Rot.Angle = -(tMs * 0.08 * boost) % 360.0;

            for (int i = 0; i < bars.Length; i++)
            {
                double wave = Math.Sin(tMs * 0.005 * boost + i * 0.55) * 0.5 + 0.5;
                double barH = 10 + wave * 34 * (hovered ? 1.3 : 1.0);
                bars[i].Height = barH;
                bars[i].Opacity = 0.26 + wave * 0.38;
                Canvas.SetTop(bars[i], CanvasH - 16 - barH);
            }
        });
    }

    public void RegisterSocialCard(SlantedCard card, Func<bool> isVisible)
    {
        var canvas = card.AnimationCanvas;
        _canvases.Add(canvas);

        var rippleBrush = CreateFrozenBrush(WpfColor.FromRgb(0xFD, 0xA4, 0xAF));
        var ripples = new (Ellipse el, ScaleTransform scale)[3];
        for (int i = 0; i < ripples.Length; i++)
        {
            var scale = new ScaleTransform(1.0, 1.0);
            var el = new Ellipse
            {
                Width = 172,
                Height = 172,
                Stroke = rippleBrush,
                StrokeThickness = 1.5,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = scale
            };
            Canvas.SetLeft(el, (CanvasW - 172) / 2.0);
            Canvas.SetTop(el, (CanvasH - 172) / 2.0);
            canvas.Children.Add(el);
            ripples[i] = (el, scale);
        }

        var nodeFill = CreateFrozenBrush(WpfColor.FromArgb(0x88, 0xF4, 0x3F, 0x5E));
        var nodeStroke = CreateFrozenBrush(WpfColor.FromArgb(0xB0, 0xFE, 0xCD, 0xD3));
        var nodes = new (Ellipse el, double baseY, double phase, double speed)[10];
        for (int i = 0; i < nodes.Length; i++)
        {
            var el = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = nodeFill,
                Stroke = nodeStroke,
                StrokeThickness = 1.1
            };
            double x = 40 + _rng.NextDouble() * (CanvasW - 80);
            double y = 30 + _rng.NextDouble() * (CanvasH - 60);
            Canvas.SetLeft(el, x - 6);
            Canvas.SetTop(el, y - 6);
            canvas.Children.Add(el);
            nodes[i] = (el, y - 6, _rng.NextDouble() * Math.PI * 2, 0.0022 + _rng.NextDouble() * 0.002);
        }

        _updaters.Add(tMs =>
        {
            if (!isVisible()) return;
            double boost = card.IsHovered ? 1.8 : 1.0;

            for (int r = 0; r < ripples.Length; r++)
            {
                double prog = (tMs * 0.00055 * boost + r * 0.33) % 1.0;
                double s = 0.16 + prog * 0.84;
                ripples[r].scale.ScaleX = s;
                ripples[r].scale.ScaleY = s;
                ripples[r].el.Opacity = (1.0 - prog) * 0.42;
            }

            for (int i = 0; i < nodes.Length; i++)
            {
                var b = nodes[i];
                Canvas.SetTop(b.el, b.baseY + Math.Sin(tMs * b.speed * boost + b.phase) * 10.0);
                b.el.Opacity = 0.38 + (Math.Sin(tMs * b.speed * 1.5 + b.phase) * 0.5 + 0.5) * 0.45;
            }
        });
    }

    public void RegisterWorkCard(SlantedCard card, Func<bool> isVisible)
    {
        var canvas = card.AnimationCanvas;
        _canvases.Add(canvas);

        var gridBrush = CreateFrozenBrush(WpfColor.FromArgb(0x24, 0xA5, 0xB4, 0xFC));
        for (double gx = 36; gx < CanvasW - 20; gx += 34)
        {
            var line = new Line
            {
                X1 = gx,
                Y1 = 12,
                X2 = gx,
                Y2 = CanvasH - 12,
                Stroke = gridBrush,
                StrokeThickness = 1.0
            };
            canvas.Children.Add(line);
        }

        var barGrad = new LinearGradientBrush(
            WpfColor.FromArgb(0x10, 0x63, 0x66, 0xF1),
            WpfColor.FromArgb(0xB8, 0xC7, 0xD2, 0xFE),
            0.0);
        barGrad.Freeze();

        var specs = new (double y, double w, double speed, double offset)[]
        {
            (22, 54, 0.48, 10),
            (50, 74, 0.35, 85),
            (78, 48, 0.58, 140),
            (106, 68, 0.40, 35),
            (134, 58, 0.50, 115)
        };

        var bars = new (Border b, double w, double speed, double offset)[specs.Length];
        for (int i = 0; i < specs.Length; i++)
        {
            var sp = specs[i];
            var bar = new Border
            {
                Width = sp.w,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = barGrad
            };
            Canvas.SetTop(bar, sp.y);
            Canvas.SetLeft(bar, -sp.w);
            canvas.Children.Add(bar);
            bars[i] = (bar, sp.w, sp.speed, sp.offset);
        }

        _updaters.Add(tMs =>
        {
            if (!isVisible()) return;
            double boost = card.IsHovered ? 2.0 : 1.0;
            for (int i = 0; i < bars.Length; i++)
            {
                var b = bars[i];
                double xPos = ((tMs * 0.045 * b.speed * boost + b.offset) % (CanvasW + 70)) - 70;
                Canvas.SetLeft(b.b, xPos);
            }
        });
    }

    public void Start()
    {
        if (_disposed || _isRunning) return;
        _isRunning = true;
        if (!_clock.IsRunning) _clock.Start();
        _timer.Start();
    }

    public void Pause()
    {
        if (!_isRunning) return;
        _isRunning = false;
        _timer.Stop();
        _clock.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isRunning) return;
        double tMs = _clock.Elapsed.TotalMilliseconds;
        for (int i = 0; i < _updaters.Count; i++)
        {
            _updaters[i](tMs);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isRunning = false;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _clock.Stop();
        _updaters.Clear();
        foreach (var c in _canvases)
        {
            c.Children.Clear();
        }
        _canvases.Clear();
    }

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
