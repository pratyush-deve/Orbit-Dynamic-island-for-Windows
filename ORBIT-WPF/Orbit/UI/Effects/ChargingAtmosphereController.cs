using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace Orbit.UI.Effects;

/// <summary>
/// Manages the subtle, bounded electric-blue ambient atmosphere and occasional travelling
/// electrical arcs rendered behind the expanded ORBIT dashboard while charging.
/// Completely independent of EyeMascot, petting, and collapsed border progress animations.
/// </summary>
public sealed class ChargingAtmosphereController : IDisposable
{
    private const int MaxArcSlots = 7;

    private static readonly SolidColorBrush BrushArcGlow = CreateFrozenBrush(Color.FromArgb(0x70, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush BrushArcCore = CreateFrozenBrush(Color.FromArgb(0xD8, 0xE0, 0xF7, 0xFF));
    private static readonly DropShadowEffect ArcGlowEffect = CreateFrozenGlow();

    private readonly Grid _hostGrid;
    private readonly Canvas _arcCanvas;
    private readonly UIElement _ambientLeftGlow;
    private readonly UIElement _ambientRightGlow;
    private readonly Random _random;
    private readonly DispatcherTimer _spawnTimer;
    private readonly List<ArcSlot> _arcSlots = new(MaxArcSlots);

    private bool _isCharging;
    private bool _isExpanded;
    private bool _isRunning;
    private bool _isFadingOut;
    private bool _disposed;
    private double _boundsWidth = 440.0;
    private double _boundsHeight = 240.0;

    public bool IsRunning => _isRunning;
    public int ActiveArcCount => _arcSlots.Count(s => s.IsActive);

    public ChargingAtmosphereController(
        Grid hostGrid,
        Canvas arcCanvas,
        UIElement ambientLeftGlow,
        UIElement ambientRightGlow,
        Random? random = null)
    {
        _hostGrid = hostGrid ?? throw new ArgumentNullException(nameof(hostGrid));
        _arcCanvas = arcCanvas ?? throw new ArgumentNullException(nameof(arcCanvas));
        _ambientLeftGlow = ambientLeftGlow ?? throw new ArgumentNullException(nameof(ambientLeftGlow));
        _ambientRightGlow = ambientRightGlow ?? throw new ArgumentNullException(nameof(ambientRightGlow));
        _random = random ?? new Random();

        _spawnTimer = new DispatcherTimer();
        _spawnTimer.Tick += OnSpawnTimerTick;

        InitializeArcSlots();
    }

    public void SetChargingState(bool isCharging)
    {
        if (_disposed || _isCharging == isCharging) return;
        _isCharging = isCharging;

        if (_isCharging && _isExpanded)
        {
            Start();
        }
        else if (!_isCharging && _isRunning)
        {
            // Charger disconnected while expanded: stop new arcs immediately, let active arcs finish, fade out host
            FadeOutOnUnplug();
        }
    }

    public void SetExpandedState(bool isExpanded)
    {
        if (_disposed || _isExpanded == isExpanded) return;
        _isExpanded = isExpanded;

        if (_isExpanded && _isCharging)
        {
            Start();
        }
        else if (!_isExpanded)
        {
            // Dashboard collapsed: stop all animations immediately and clear resources
            Stop();
        }
    }

    public void UpdateBounds(double width, double height, Geometry? clipGeometry)
    {
        if (_disposed) return;

        if (width > 1.0) _boundsWidth = width;
        if (height > 1.0) _boundsHeight = height;

        _hostGrid.Clip = clipGeometry;
    }

    public void Start()
    {
        if (_disposed || !_isCharging || !_isExpanded) return;

        _isFadingOut = false;
        _hostGrid.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        _hostGrid.BeginAnimation(UIElement.OpacityProperty, fadeIn);

        if (!_isRunning)
        {
            _isRunning = true;
            StartAmbientAnimations();
        }

        if (!_spawnTimer.IsEnabled)
        {
            // Spawn initial currents immediately on expansion, then keep a lively flow
            TrySpawnArc();
            TrySpawnArc();
            _spawnTimer.Interval = TimeSpan.FromMilliseconds(_random.Next(320, 750));
            _spawnTimer.Start();
        }
    }

    public void Stop()
    {
        if (_disposed) return;

        _isRunning = false;
        _isFadingOut = false;
        _spawnTimer.Stop();

        StopAmbientAnimations();

        foreach (var slot in _arcSlots)
        {
            slot.Stop(_arcCanvas);
        }

        _hostGrid.BeginAnimation(UIElement.OpacityProperty, null);
        _hostGrid.Opacity = 0.0;
        _hostGrid.Visibility = Visibility.Collapsed;
    }

    private void FadeOutOnUnplug()
    {
        if (_isFadingOut) return;
        _isFadingOut = true;
        _isRunning = false;
        _spawnTimer.Stop();

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(550))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (_isFadingOut && (!_isCharging || !_isExpanded))
            {
                Stop();
            }
        };
        _hostGrid.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private void StartAmbientAnimations()
    {
        var sine = new SineEase { EasingMode = EasingMode.EaseInOut };

        var leftPulse = new DoubleAnimation(0.45, 0.95, TimeSpan.FromSeconds(6.2))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = sine
        };
        _ambientLeftGlow.BeginAnimation(UIElement.OpacityProperty, leftPulse);

        var rightPulse = new DoubleAnimation(0.85, 0.35, TimeSpan.FromSeconds(7.8))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = sine
        };
        _ambientRightGlow.BeginAnimation(UIElement.OpacityProperty, rightPulse);
    }

    private void StopAmbientAnimations()
    {
        _ambientLeftGlow.BeginAnimation(UIElement.OpacityProperty, null);
        _ambientRightGlow.BeginAnimation(UIElement.OpacityProperty, null);
        _ambientLeftGlow.Opacity = 0.0;
        _ambientRightGlow.Opacity = 0.0;
    }

    private void OnSpawnTimerTick(object? sender, EventArgs e)
    {
        _spawnTimer.Stop();
        if (_disposed || !_isRunning || !_isCharging || !_isExpanded) return;

        TrySpawnArc();
        if (ActiveArcCount < 4 && _random.NextDouble() < 0.45)
        {
            TrySpawnArc();
        }

        // Schedule next bolt/current at a lively, varied interval (350ms - 950ms)
        _spawnTimer.Interval = TimeSpan.FromMilliseconds(_random.Next(350, 950));
        _spawnTimer.Start();
    }

    private void TrySpawnArc()
    {
        // Keep active bolts/currents bounded (typically 3-5 simultaneous, max 7)
        int activeCount = ActiveArcCount;
        if (activeCount >= MaxArcSlots || (activeCount >= 5 && _random.NextDouble() < 0.5))
        {
            return;
        }

        var slot = _arcSlots.FirstOrDefault(s => !s.IsActive);
        if (slot == null) return;

        var arc = GenerateArcPath(_boundsWidth, _boundsHeight, _random);
        slot.Play(_arcCanvas, arc, _random);
    }

    private void InitializeArcSlots()
    {
        for (int i = 0; i < MaxArcSlots; i++)
        {
            var slot = new ArcSlot(BrushArcGlow, BrushArcCore, ArcGlowEffect);
            _arcSlots.Add(slot);
            _arcCanvas.Children.Add(slot.GlowPath);
            _arcCanvas.Children.Add(slot.CorePath);
            _arcCanvas.Children.Add(slot.BranchGlowPath);
            _arcCanvas.Children.Add(slot.BranchCorePath);
        }
    }

    internal readonly record struct GeneratedArc(
        Geometry MainGeometry,
        double MainLength,
        Geometry? BranchGeometry,
        double BranchLength,
        double DriftX,
        double DriftY,
        int DurationMs);

    internal static GeneratedArc GenerateArcPath(double width, double height, Random random)
    {
        double w = Math.Max(160.0, width);
        double h = Math.Max(80.0, height);

        // Pick an organic region (bias slightly toward edges/corners and lower background)
        double startX = random.NextDouble() * (w * 0.80) + (w * 0.10);
        double startY = random.NextDouble() * (h * 0.72) + (h * 0.16);

        double angle = random.NextDouble() * Math.PI * 2.0;
        double span = 85.0 + random.NextDouble() * 115.0; // 85 - 200 DIPs
        double endX = Math.Clamp(startX + Math.Cos(angle) * span, 10.0, w - 10.0);
        double endY = Math.Clamp(startY + Math.Sin(angle) * span, 10.0, h - 10.0);

        int segments = random.Next(6, 10);
        var mainPoints = BuildJaggedPolyline(startX, startY, endX, endY, segments, jitter: 9.5, random);
        var (mainGeom, mainLen) = BuildFrozenGeometry(mainPoints);

        Geometry? branchGeom = null;
        double branchLen = 0.0;

        // ~65% chance of an organic branching bolt/fork
        if (random.NextDouble() < 0.65 && mainPoints.Count >= 4)
        {
            var forkOrigin = mainPoints[random.Next(1, mainPoints.Count - 2)];
            double branchAngle = angle + (random.NextDouble() < 0.5 ? 1 : -1) * (0.40 + random.NextDouble() * 0.55);
            double branchSpan = 34.0 + random.NextDouble() * 44.0;
            double branchEndX = Math.Clamp(forkOrigin.X + Math.Cos(branchAngle) * branchSpan, 8.0, w - 8.0);
            double branchEndY = Math.Clamp(forkOrigin.Y + Math.Sin(branchAngle) * branchSpan, 8.0, h - 8.0);

            var branchPoints = BuildJaggedPolyline(forkOrigin.X, forkOrigin.Y, branchEndX, branchEndY, 4, jitter: 5.5, random);
            (branchGeom, branchLen) = BuildFrozenGeometry(branchPoints);
        }

        double driftDist = 10.0 + random.NextDouble() * 12.0;
        double driftX = Math.Cos(angle) * driftDist;
        double driftY = Math.Sin(angle) * driftDist;
        int durationMs = random.Next(1150, 1850);

        return new GeneratedArc(mainGeom, mainLen, branchGeom, branchLen, driftX, driftY, durationMs);
    }

    private static List<Point> BuildJaggedPolyline(
        double x0, double y0, double x1, double y1,
        int segments, double jitter, Random random)
    {
        var pts = new List<Point>(segments + 1) { new(x0, y0) };
        double dx = x1 - x0;
        double dy = y1 - y0;
        double len = Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
        double nx = -dy / len;
        double ny = dx / len;

        for (int i = 1; i < segments; i++)
        {
            double t = (double)i / segments;
            double offset = (random.NextDouble() * 2.0 - 1.0) * jitter;
            pts.Add(new Point(x0 + dx * t + nx * offset, y0 + dy * t + ny * offset));
        }
        pts.Add(new Point(x1, y1));
        return pts;
    }

    private static (Geometry Geometry, double Length) BuildFrozenGeometry(IReadOnlyList<Point> points)
    {
        var geom = new StreamGeometry();
        double totalLength = 0.0;

        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
            for (int i = 1; i < points.Count; i++)
            {
                ctx.LineTo(points[i], isStroked: true, isSmoothJoin: false);
                totalLength += (points[i] - points[i - 1]).Length;
            }
        }
        geom.Freeze();
        return (geom, Math.Max(1.0, totalLength));
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect CreateFrozenGlow()
    {
        var effect = new DropShadowEffect
        {
            Color = Color.FromRgb(0x00, 0xD4, 0xFF),
            BlurRadius = 7,
            ShadowDepth = 0,
            Opacity = 0.85
        };
        effect.Freeze();
        return effect;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        _spawnTimer.Tick -= OnSpawnTimerTick;
    }

    private sealed class ArcSlot
    {
        private readonly TranslateTransform _transform = new();
        private Storyboard? _storyboard;

        public Path GlowPath { get; }
        public Path CorePath { get; }
        public Path BranchGlowPath { get; }
        public Path BranchCorePath { get; }
        public bool IsActive { get; private set; }

        public ArcSlot(Brush glowBrush, Brush coreBrush, Effect glowEffect)
        {
            GlowPath = CreatePath(glowBrush, 2.6, glowEffect);
            CorePath = CreatePath(coreBrush, 1.2, null);
            BranchGlowPath = CreatePath(glowBrush, 1.9, glowEffect);
            BranchCorePath = CreatePath(coreBrush, 0.9, null);
        }

        private Path CreatePath(Brush stroke, double thickness, Effect? effect)
        {
            return new Path
            {
                Stroke = stroke,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Effect = effect,
                RenderTransform = _transform,
                Opacity = 0.0,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
        }

        public void Play(FrameworkElement scope, GeneratedArc arc, Random random)
        {
            Stop(scope);
            IsActive = true;

            double dashLen = Math.Max(14.0, arc.MainLength * 0.42);
            SetupPath(GlowPath, arc.MainGeometry, dashLen, arc.MainLength, 2.6);
            SetupPath(CorePath, arc.MainGeometry, dashLen, arc.MainLength, 1.2);

            bool hasBranch = arc.BranchGeometry != null && arc.BranchLength > 4.0;
            if (hasBranch)
            {
                double branchDash = Math.Max(8.0, arc.BranchLength * 0.55);
                SetupPath(BranchGlowPath, arc.BranchGeometry!, branchDash, arc.BranchLength, 1.9);
                SetupPath(BranchCorePath, arc.BranchGeometry!, branchDash, arc.BranchLength, 0.9);
            }
            else
            {
                BranchGlowPath.Visibility = Visibility.Collapsed;
                BranchCorePath.Visibility = Visibility.Collapsed;
            }

            var sb = new Storyboard();
            var duration = TimeSpan.FromMilliseconds(arc.DurationMs);
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };

            // Fade in -> hold -> fade out envelope
            var opacityKeyFrames = new DoubleAnimationUsingKeyFrames { Duration = duration };
            double peakGlow = 0.58 + random.NextDouble() * 0.24;
            opacityKeyFrames.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.0)));
            opacityKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(peakGlow, KeyTime.FromPercent(0.22), ease));
            opacityKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(peakGlow * 0.85, KeyTime.FromPercent(0.65), ease));
            opacityKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), ease));

            var coreOpacityKeyFrames = new DoubleAnimationUsingKeyFrames { Duration = duration };
            double peakCore = 0.78 + random.NextDouble() * 0.18;
            coreOpacityKeyFrames.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.0)));
            coreOpacityKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(peakCore, KeyTime.FromPercent(0.22), ease));
            coreOpacityKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(peakCore * 0.85, KeyTime.FromPercent(0.65), ease));
            coreOpacityKeyFrames.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), ease));

            AddAnim(sb, GlowPath, UIElement.OpacityProperty, opacityKeyFrames);
            AddAnim(sb, CorePath, UIElement.OpacityProperty, coreOpacityKeyFrames);

            // Travelling dash offset along main jagged path
            double startOffset = dashLen / 2.6;
            double endOffset = -(arc.MainLength / 2.6);
            AddAnim(sb, GlowPath, Shape.StrokeDashOffsetProperty, new DoubleAnimation(startOffset, endOffset, duration));
            AddAnim(sb, CorePath, Shape.StrokeDashOffsetProperty, new DoubleAnimation(dashLen / 1.2, -(arc.MainLength / 1.2), duration));

            if (hasBranch)
            {
                AddAnim(sb, BranchGlowPath, UIElement.OpacityProperty, opacityKeyFrames.Clone());
                AddAnim(sb, BranchCorePath, UIElement.OpacityProperty, coreOpacityKeyFrames.Clone());
                double bDash = Math.Max(8.0, arc.BranchLength * 0.55);
                AddAnim(sb, BranchGlowPath, Shape.StrokeDashOffsetProperty, new DoubleAnimation(bDash / 1.9, -(arc.BranchLength / 1.9), duration));
                AddAnim(sb, BranchCorePath, Shape.StrokeDashOffsetProperty, new DoubleAnimation(bDash / 0.9, -(arc.BranchLength / 0.9), duration));
            }

            // Subtle drift
            _transform.X = 0;
            _transform.Y = 0;
            AddAnim(sb, _transform, TranslateTransform.XProperty, new DoubleAnimation(0.0, arc.DriftX, duration) { EasingFunction = ease });
            AddAnim(sb, _transform, TranslateTransform.YProperty, new DoubleAnimation(0.0, arc.DriftY, duration) { EasingFunction = ease });

            sb.Completed += (_, _) =>
            {
                if (_storyboard == sb)
                {
                    Stop(scope);
                }
            };

            _storyboard = sb;
            sb.Begin(scope, isControllable: true);
        }

        public void Stop(FrameworkElement scope)
        {
            if (_storyboard != null)
            {
                try { _storyboard.Stop(scope); } catch { }
                _storyboard = null;
            }
            IsActive = false;
            GlowPath.Visibility = Visibility.Collapsed;
            CorePath.Visibility = Visibility.Collapsed;
            BranchGlowPath.Visibility = Visibility.Collapsed;
            BranchCorePath.Visibility = Visibility.Collapsed;
            GlowPath.Opacity = 0.0;
            CorePath.Opacity = 0.0;
            BranchGlowPath.Opacity = 0.0;
            BranchCorePath.Opacity = 0.0;
        }

        private static void SetupPath(Path path, Geometry geometry, double dashLen, double totalLen, double thickness)
        {
            path.Data = geometry;
            path.StrokeDashArray = new DoubleCollection { dashLen / thickness, (totalLen * 2.0) / thickness };
            path.StrokeDashOffset = dashLen / thickness;
            path.Opacity = 0.0;
            path.Visibility = Visibility.Visible;
        }

        private static void AddAnim(Storyboard sb, DependencyObject target, DependencyProperty prop, AnimationTimeline anim)
        {
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, new PropertyPath(prop));
            sb.Children.Add(anim);
        }
    }
}
