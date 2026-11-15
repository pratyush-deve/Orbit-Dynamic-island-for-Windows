using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfRectangle = System.Windows.Shapes.Rectangle;
using MediaColor = System.Windows.Media.Color;

namespace Orbit.UI.Components;

/// <summary>
/// Lightweight, smooth 60 FPS symmetrical audio waveform visualizer for Material 3 Expressive Voice Assistant.
/// Symmetrically renders two groups of 5 vertical rounded capsule bars reacting to real microphone RMS intensity.
/// Reuses pre-created UI elements to prevent garbage collection churn.
/// </summary>
public partial class VoiceWaveformControl : UserControl
{
    private const int SideBarCount = 5;
    private const double BarWidth = 3.2;
    private const double CenterY = 36.0;

    // Symmetrical horizontal centers for the 5 bars on the left and 5 on the right
    // Outer circular mic container is centered at X=100 with diameter 44 (spanning X=78 to X=122)
    private static readonly double[] LeftBarX = { 42.0, 48.5, 55.0, 61.5, 68.0 };
    private static readonly double[] RightBarX = { 158.0, 151.5, 145.0, 138.5, 132.0 };

    // Natural acoustic curve: outermost dot, rising to peak in the middle, then tapering toward mic container
    private static readonly double[] RestingHeights = { 4.0, 6.0, 10.0, 7.5, 5.0 };
    private static readonly double[] MaxHeights = { 8.0, 15.0, 24.0, 18.0, 12.0 };

    private readonly WpfRectangle[] _leftBars = new WpfRectangle[SideBarCount];
    private readonly WpfRectangle[] _rightBars = new WpfRectangle[SideBarCount];
    private readonly double[] _currentHeights = new double[SideBarCount];
    private readonly double[] _targetHeights = new double[SideBarCount];

    private static readonly SolidColorBrush OutermostDotBrush = CreateBrush(MediaColor.FromArgb(0xCC, 0xD0, 0xBC, 0xFF));
    private static readonly SolidColorBrush StandardBarBrush = CreateBrush(MediaColor.FromRgb(0xD0, 0xBC, 0xFF));
    private static readonly SolidColorBrush PeakBarBrush = CreateBrush(MediaColor.FromRgb(0xEE, 0xE0, 0xFF));

    private float _latestIntensity = 0f;
    private bool _isRendering = false;
    private double _phase = 0.0;

    private static SolidColorBrush CreateBrush(MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public VoiceWaveformControl()
    {
        InitializeComponent();
        InitializeBars();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    private void InitializeBars()
    {
        WaveformCanvas.Children.Clear();

        for (int k = 0; k < SideBarCount; k++)
        {
            SolidColorBrush brush = k == 0 ? OutermostDotBrush : (k == 2 ? PeakBarBrush : StandardBarBrush);

            var leftRect = new WpfRectangle
            {
                Width = BarWidth,
                Height = RestingHeights[k],
                RadiusX = BarWidth / 2.0,
                RadiusY = BarWidth / 2.0,
                Fill = brush
            };

            var rightRect = new WpfRectangle
            {
                Width = BarWidth,
                Height = RestingHeights[k],
                RadiusX = BarWidth / 2.0,
                RadiusY = BarWidth / 2.0,
                Fill = brush
            };

            _leftBars[k] = leftRect;
            _rightBars[k] = rightRect;
            _currentHeights[k] = RestingHeights[k];
            _targetHeights[k] = RestingHeights[k];

            WaveformCanvas.Children.Add(leftRect);
            WaveformCanvas.Children.Add(rightRect);
        }

        LayoutBars();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        StartRendering();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopRendering();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        LayoutBars();
    }

    public void StartRendering()
    {
        if (_isRendering) return;
        _isRendering = true;
        CompositionTarget.Rendering += OnRenderingFrame;
    }

    public void StopRendering()
    {
        if (!_isRendering) return;
        _isRendering = false;
        CompositionTarget.Rendering -= OnRenderingFrame;

        // Reset bars smoothly to resting heights
        for (int k = 0; k < SideBarCount; k++)
        {
            _currentHeights[k] = RestingHeights[k];
            _targetHeights[k] = RestingHeights[k];
            _leftBars[k].Height = RestingHeights[k];
            _rightBars[k].Height = RestingHeights[k];
        }
        LayoutBars();
    }

    /// <summary>
    /// Updates the visualizer with the latest normalized RMS audio intensity (0.0 to 1.0).
    /// </summary>
    public void SetAudioIntensity(float intensity)
    {
        _latestIntensity = Math.Clamp(intensity, 0f, 1f);
    }

    private void OnRenderingFrame(object? sender, EventArgs e)
    {
        if (!_isRendering) return;

        _phase += 0.055;
        double intensity = _latestIntensity;

        for (int k = 0; k < SideBarCount; k++)
        {
            double resting = RestingHeights[k];
            double max = MaxHeights[k];

            // Subtle flowing idle breathing wave during silence state
            double idleBreathing = Math.Sin(_phase + k * 0.75) * 1.2;

            // When user speaks, react dynamically and proportionally to actual RMS intensity
            double speechFactor = Math.Min(1.0, intensity * 3.4);
            double voiceJitter = 1.0 + Math.Sin(_phase * 2.2 + k * 1.1) * 0.15;
            double speechHeight = speechFactor * (max - resting) * voiceJitter;

            double target = resting + Math.Max(idleBreathing, speechHeight);
            _targetHeights[k] = Math.Clamp(target, resting - 0.5, max);

            // Responsive exponential smoothing (lerp) towards target height
            _currentHeights[k] += (_targetHeights[k] - _currentHeights[k]) * 0.36;

            double h = _currentHeights[k];
            double top = CenterY - (h / 2.0);

            _leftBars[k].Height = h;
            Canvas.SetTop(_leftBars[k], top);

            _rightBars[k].Height = h;
            Canvas.SetTop(_rightBars[k], top);
        }
    }

    private void LayoutBars()
    {
        for (int k = 0; k < SideBarCount; k++)
        {
            Canvas.SetLeft(_leftBars[k], LeftBarX[k] - BarWidth / 2.0);
            Canvas.SetTop(_leftBars[k], CenterY - _leftBars[k].Height / 2.0);

            Canvas.SetLeft(_rightBars[k], RightBarX[k] - BarWidth / 2.0);
            Canvas.SetTop(_rightBars[k], CenterY - _rightBars[k].Height / 2.0);
        }
    }
}
