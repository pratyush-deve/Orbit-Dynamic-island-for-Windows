using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Orbit.Platform.Windows;

namespace Orbit.UI.Mascot;

public enum MascotInteractionOverlay
{
    None,
    Clipboard,
    Petting,
    DragAndDrop,
    Irritated
}

public enum MascotIdleSleepStage
{
    Awake,
    Drowsy,
    Asleep
}

public enum DragContentKind
{
    Unsupported,
    File,
    Image,
    Text,
    Url
}

public enum ClipboardContentCategory
{
    None,
    SmallText,
    LargeText,
    Url,
    Image,
    File
}

public sealed class MascotInteractionConfig
{
    public TimeSpan PettingWindow { get; set; } = TimeSpan.FromMilliseconds(2200);
    public int PettingStage1Strokes { get; set; } = 2;
    public int PettingStage2Strokes { get; set; } = 4;
    public int PettingStage3Strokes { get; set; } = 6;
    public TimeSpan PettingCooldown { get; set; } = TimeSpan.FromMilliseconds(1600);

    public TimeSpan ClickWindow { get; set; } = TimeSpan.FromMilliseconds(1600);
    public int IrritationStage1Clicks { get; set; } = 2;
    public int IrritationStage2Clicks { get; set; } = 3;
    public int IrritationStage3Clicks { get; set; } = 5;
    public TimeSpan IrritationCooldown { get; set; } = TimeSpan.FromMilliseconds(2200);

    public TimeSpan DragDropReactionDuration { get; set; } = TimeSpan.FromMilliseconds(2200);
    public TimeSpan DragCancelReactionDuration { get; set; } = TimeSpan.FromMilliseconds(550);
    public TimeSpan ClipboardReactionDuration { get; set; } = TimeSpan.FromMilliseconds(700);
    public TimeSpan ClipboardReactionThrottle { get; set; } = TimeSpan.FromMilliseconds(2500);
}

/// <summary>
/// Interaction logic for EyeMascot.xaml.
/// Controls expressive pupil tracking within the window and organic idle gaze/blinking.
/// </summary>
public partial class EyeMascot : UserControl
{
    private readonly DispatcherTimer _blinkTimer;
    private readonly DispatcherTimer _glanceTimer;
    private readonly Random _random = new();

    private static readonly System.Windows.Media.Color ColorIdle = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A855F7");
    private static readonly System.Windows.Media.Color ColorWorking = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C084FC");
    private static readonly System.Windows.Media.Color ColorCompleted = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");
    private static readonly System.Windows.Media.Color ColorAttention = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444");
    private static readonly System.Windows.Media.Color ColorEyePurple = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A855F7");
    private static readonly System.Windows.Media.Color ColorGlowPurple = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C084FC");
    private static readonly System.Windows.Media.Color ColorEyeWhite = System.Windows.Media.Colors.White;
    private static readonly System.Windows.Media.Color ColorAiWorking = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");

    private static readonly System.Windows.Media.SolidColorBrush BrushWorkingBorder = new(ColorWorking);
    private static readonly System.Windows.Media.SolidColorBrush BrushCompletedBorder = new(ColorCompleted);
    private static readonly System.Windows.Media.SolidColorBrush BrushAttentionBorder = new(ColorAttention);
    private static readonly System.Windows.Media.SolidColorBrush BrushWorkingMouth = new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E9D5FF"));
    private static readonly System.Windows.Media.SolidColorBrush BrushAiWorkingEye = new(ColorAiWorking);
    private static readonly System.Windows.Media.SolidColorBrush BrushAiWorkingMouth = new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A7F3D0"));

    private bool _isAiGeneratingMode = false;

    // Expressions for ORBIT Mascot's tiny expressive mouth
    private static readonly System.Windows.Media.Geometry GeometryMouthIdle = System.Windows.Media.Geometry.Parse("M 0,0 Q 4,2.2 8,0");
    private static readonly System.Windows.Media.Geometry GeometryMouthWorking = System.Windows.Media.Geometry.Parse("M 0,2 L 8,2");
    private static readonly System.Windows.Media.Geometry GeometryMouthError = System.Windows.Media.Geometry.Parse("M 0,2.5 Q 4,0.2 8,2.5");
    private static readonly System.Windows.Media.Geometry GeometryMouthAttention = System.Windows.Media.Geometry.Parse("M 0,2 L 2,0.5 L 4,2 L 6,0.5 L 8,2");
    private static readonly System.Windows.Media.Geometry GeometryMouthCompleted = System.Windows.Media.Geometry.Parse("M 0,0 Q 4,2.8 8,0");
    private static readonly System.Windows.Media.Geometry GeometryMouthSurprised = System.Windows.Media.Geometry.Parse("M 2,1 A 2,2 0 1 1 6,1 A 2,2 0 1 1 2,1");

    // Geometries for Layer 3 Temporary System Feedback (Volume & Brightness)
    private static readonly System.Windows.Media.Geometry GeometryVolumeMuted = CreateFrozenGeometry("M 3,7 L 7,7 L 12,3 L 12,15 L 7,11 L 3,11 Z M 15.5,6.5 L 20.5,11.5 M 20.5,6.5 L 15.5,11.5");
    private static readonly System.Windows.Media.Geometry GeometryVolumeLow = CreateFrozenGeometry("M 3,7 L 7,7 L 12,3 L 12,15 L 7,11 L 3,11 Z M 15.5,6.8 Q 17.5,9 15.5,11.2");
    private static readonly System.Windows.Media.Geometry GeometryVolumeMedium = CreateFrozenGeometry("M 3,7 L 7,7 L 12,3 L 12,15 L 7,11 L 3,11 Z M 15.2,6.8 Q 17.2,9 15.2,11.2 M 17.8,4.8 Q 20.8,9 17.8,13.2");
    private static readonly System.Windows.Media.Geometry GeometryVolumeHigh = CreateFrozenGeometry("M 3,7 L 7,7 L 12,3 L 12,15 L 7,11 L 3,11 Z M 14.8,7 Q 16.5,9 14.8,11 M 17.3,5.2 Q 19.8,9 17.3,12.8 M 19.8,3.4 Q 23.1,9 19.8,14.6");
    private static readonly System.Windows.Media.Geometry GeometryBrightnessSun = CreateFrozenGeometry("M 12,5.5 A 3.5,3.5 0 1 1 11.99,5.5 Z M 12,1.5 L 12,3.5 M 12,14.5 L 12,16.5 M 4.5,9 L 6.5,9 M 17.5,9 L 19.5,9 M 6.7,3.7 L 8.1,5.1 M 15.9,12.9 L 17.3,14.3 M 17.3,3.7 L 15.9,5.1 M 8.1,12.9 L 6.7,14.3");
    private static readonly System.Windows.Media.Geometry GeometryAccentTickLeft = CreateFrozenGeometry("M 0,4 L 2,0 M 4,5 L 6,2");
    private static readonly System.Windows.Media.Geometry GeometryAccentTickRight = CreateFrozenGeometry("M 2,0 L 4,4 M 0,2 L 2,5");
    private static readonly System.Windows.Media.Geometry GeometryAccentSparkle = CreateFrozenGeometry("M 3,0 L 3.8,2.2 L 6,3 L 3.8,3.8 L 3,6 L 2.2,3.8 L 0,3 L 2.2,2.2 Z");
    private static readonly System.Windows.Media.SolidColorBrush BrushVolumeAccent = CreateFrozenBrush("#E879F9");
    private static readonly System.Windows.Media.SolidColorBrush BrushBrightnessAccent = CreateFrozenBrush("#FACC15");

    private static System.Windows.Media.Geometry CreateFrozenGeometry(string data)
    {
        var g = System.Windows.Media.Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(string hex)
    {
        var b = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private Orbit.Models.AgentState _currentMouthState = Orbit.Models.AgentState.Idle;
    private Orbit.Models.AgentState _underlyingState = Orbit.Models.AgentState.Idle;
    private MascotInteractionOverlay _activeOverlay = MascotInteractionOverlay.None;
    private int _pettingStage = 0;
    private int _irritationStage = 0;
    private DragContentKind _activeDragKind = DragContentKind.Unsupported;
    private ClipboardContentCategory _activeClipboardCategory = ClipboardContentCategory.None;
    private bool _isSleeping = false;
    private bool _isChargingVisualActive = false;
    private bool _isSystemFeedbackActive = false;
    private bool _isLowBattery = false;
    private bool _isSevereLowBattery = false;
    private MascotIdleSleepStage _idleSleepStage = MascotIdleSleepStage.Awake;
    private Func<uint> _idleTimeProvider = NativeMethods.GetSystemIdleTimeMs;
    private DateTime? _lastYawnUtc;
    private const uint DrowsyIdleThresholdMs = 120_000; // 2 minutes
    private const uint AsleepIdleThresholdMs = 300_000; // 5 minutes
    private bool _isInteractionSubscribed = false;
    private bool _isShowingDropSuccess = false;

    private readonly DispatcherTimer _pettingWindowTimer;
    private readonly DispatcherTimer _pettingCooldownTimer;
    private readonly DispatcherTimer _irritationCooldownTimer;
    private readonly DispatcherTimer _dragReactionTimer;
    private readonly DispatcherTimer _clipboardReactionTimer;
    private readonly Queue<DateTime> _recentClickTimestamps = new();
    private DateTime? _lastPettingStrokeUtc;
    private DateTime? _lastClipboardReactionUtc;
    private uint? _lastClipboardSequenceNumber;
    private bool _isPointerInsideMascot = false;
    private int _pettingStrokeCount = 0;
    private Storyboard? _activeOverlayStoryboard;

    public MascotInteractionConfig InteractionConfig { get; } = new();
    public Orbit.Models.AgentState UnderlyingState => _underlyingState;
    public MascotInteractionOverlay ActiveOverlay => _activeOverlay;
    public int PettingStage => _pettingStage;
    public int IrritationStage => _irritationStage;
    public DragContentKind ActiveDragKind => _activeDragKind;
    public ClipboardContentCategory ActiveClipboardCategory => _activeClipboardCategory;
    public bool IsSleeping => _isSleeping;
    public bool IsChargingVisualActive => _isChargingVisualActive;
    public bool IsSystemFeedbackActive => _isSystemFeedbackActive;
    public bool IsLowBattery => _isLowBattery;
    public MascotIdleSleepStage IdleSleepStage => _idleSleepStage;
    private bool IsCriticalSystemState => _underlyingState is Orbit.Models.AgentState.Attention or Orbit.Models.AgentState.Error;

    /// <summary>
    /// Raised whenever the mascot visual state changes or when the Completed (DONE) hold expires back to Idle.
    /// Synchronizes external elements like the notch bottom border with the mascot expression.
    /// </summary>
    public event Action<Orbit.Models.AgentState>? VisualStateChanged;

    /// <summary>
    /// Raised when the user clicks directly on the mascot's left eye.
    /// Dedicated trigger for opening the Quick Actions hover tray without triggering general expansion.
    /// </summary>
    public event MouseButtonEventHandler? LeftEyeMouseDown;

    private void OnLeftEyeMouseDown(object sender, MouseButtonEventArgs e)
    {
        LeftEyeMouseDown?.Invoke(this, e);
    }

    /// <summary>
    /// Gets whether the mascot is currently holding the Completed (DONE) green visual state.
    /// </summary>
    public bool IsHoldingDoneState => _isHoldingDoneState;

    private DispatcherTimer? _donePersistenceTimer;
    private int _doneTimerToken = 0;
    private bool _isHoldingDoneState = false;
    private bool _isDoneExpired = false;
    private string? _lastCompletedMessage;

    private bool _isGlowEnabled = true;
    private bool _isTrackingCursor = false;
    private bool _isMicModeActive = false;

    public bool IsMicModeActive => _isMicModeActive;

    /// <summary>
    /// Replaces the mascot's eyes with a glowing pulsing microphone while the mic is active,
    /// and restores normal eyes when microphone capture stops.
    /// </summary>
    public void SetMicMode(bool active)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetMicMode(active));
            return;
        }

        if (_isMicModeActive == active) return;
        _isMicModeActive = active;

        if (active)
        {
            EyesRowPanel.Visibility = Visibility.Collapsed;
            MouthPath.Visibility = Visibility.Collapsed;
            MicIndicatorContainer.Visibility = Visibility.Visible;
            MicIndicatorContainer.Opacity = 1.0;

            var pulse = new DoubleAnimation(0.95, 1.12, TimeSpan.FromMilliseconds(700))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            MicIndicatorScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pulse);
            MicIndicatorScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pulse);
        }
        else
        {
            MicIndicatorScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
            MicIndicatorScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
            MicIndicatorScale.ScaleX = 1.0;
            MicIndicatorScale.ScaleY = 1.0;
            MicIndicatorContainer.Opacity = 0.0;
            MicIndicatorContainer.Visibility = Visibility.Collapsed;

            EyesRowPanel.Visibility = Visibility.Visible;
            MouthPath.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Pure facial features mascot component (eyes, purple iris glow, and tiny smile).
    /// </summary>
    public bool IsEmbeddedInNotch { get; set; } = true;

    /// <summary>
    /// Indicates whether the parent companion is in expanded dashboard mode.
    /// When true, gaze motion extends expressively across the full mascot notch boundary,
    /// while strictly clamped from escaping the notch or entering the main parent box.
    /// </summary>
    public bool IsExpanded { get; set; } = false;

    private double _lastTargetLeftX = 0.0;
    private double _lastTargetLeftY = 0.0;
    private double _lastTargetRightX = 0.0;
    private double _lastTargetRightY = 0.0;
    private double _lastEyeballLeftX = 0.0;
    private double _lastEyeballLeftY = 0.0;
    private double _lastEyeballRightX = 0.0;
    private double _lastEyeballRightY = 0.0;

    // Periodic global cursor awareness & mouse-inactivity state
    private NativeMethods.POINT _lastSampledCursorPos = new(0, 0);
    private int _consecutiveInactiveTicks = 0;

    public EyeMascot()
    {
        InitializeComponent();

        _blinkTimer = new DispatcherTimer();
        _blinkTimer.Interval = TimeSpan.FromSeconds(3.5);
        _blinkTimer.Tick += (s, e) => TriggerBlink();

        _glanceTimer = new DispatcherTimer();
        _glanceTimer.Interval = TimeSpan.FromSeconds(2.8);
        _glanceTimer.Tick += (s, e) => TriggerGlance();

        _pettingWindowTimer = new DispatcherTimer();
        _pettingWindowTimer.Tick += OnPettingWindowExpired;

        _pettingCooldownTimer = new DispatcherTimer();
        _pettingCooldownTimer.Tick += OnPettingCooldownExpired;

        _irritationCooldownTimer = new DispatcherTimer();
        _irritationCooldownTimer.Tick += OnIrritationCooldownExpired;

        _dragReactionTimer = new DispatcherTimer();
        _dragReactionTimer.Tick += OnDragReactionTimerExpired;

        _clipboardReactionTimer = new DispatcherTimer();
        _clipboardReactionTimer.Tick += OnClipboardReactionTimerExpired;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (MouthPath != null && MouthPath.Data == null)
        {
            MouthPath.Data = GeometryMouthIdle;
        }
        SubscribeInteractionEvents();
        StartAnimations();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeInteractionEvents();
        StopAnimations();
    }

    private void SubscribeInteractionEvents()
    {
        if (_isInteractionSubscribed) return;
        MouseEnter += OnMascotMouseEnter;
        MouseLeave += OnMascotMouseLeave;
        PreviewMouseLeftButtonDown += OnMascotPreviewMouseLeftButtonDown;
        _isInteractionSubscribed = true;
    }

    private void UnsubscribeInteractionEvents()
    {
        if (!_isInteractionSubscribed) return;
        MouseEnter -= OnMascotMouseEnter;
        MouseLeave -= OnMascotMouseLeave;
        PreviewMouseLeftButtonDown -= OnMascotPreviewMouseLeftButtonDown;
        _isInteractionSubscribed = false;
    }

    public void StartAnimations()
    {
        _blinkTimer.Start();
        _glanceTimer.Start();
        StartIdleGlow();
    }

    public void StopAnimations()
    {
        _blinkTimer.Stop();
        _glanceTimer.Stop();
        _pettingWindowTimer.Stop();
        _pettingCooldownTimer.Stop();
        _irritationCooldownTimer.Stop();
        _dragReactionTimer.Stop();
        _clipboardReactionTimer.Stop();
        _activeDragKind = DragContentKind.Unsupported;
        _activeClipboardCategory = ClipboardContentCategory.None;
        _dragReactionTimer.Stop();
        _clipboardReactionTimer.Stop();
        StopOverlayAnimations();
        HideChargingEyes(immediate: true);
        _isChargingVisualActive = false;
        HideSystemFeedback(immediate: true);
        StopIdleSleepBreathing();
        _idleSleepStage = MascotIdleSleepStage.Awake;
        CancelDoneHold();
    }

    public void SetGlowEnabled(bool enabled)
    {
        _isGlowEnabled = enabled;
        if (LeftClosedGlow != null) LeftClosedGlow.Opacity = enabled ? 0.95 : 0.0;
        if (RightClosedGlow != null) RightClosedGlow.Opacity = enabled ? 0.95 : 0.0;
        if (LeftChargingGlow != null) LeftChargingGlow.Opacity = enabled ? 0.95 : 0.0;
        if (RightChargingGlow != null) RightChargingGlow.Opacity = enabled ? 0.95 : 0.0;
        if (SystemFeedbackIconGlow != null) SystemFeedbackIconGlow.Opacity = enabled ? 0.85 : 0.0;
    }

    /// <summary>
    /// Gracefully closes the mascot eyes into serene sleeping downward arches (︶ ︶) during hover expansion.
    /// </summary>
    public void GracefullyCloseEyes(TimeSpan duration)
    {
        if (LeftClosedEye == null || RightClosedEye == null ||
            LeftEyePill == null || RightEyePill == null) return;

        // Never close eyes or alter visuals if in Working, Completed, or alert state
        if (_underlyingState != Orbit.Models.AgentState.Idle || _isHoldingDoneState) return;

        _isSleeping = true;
        StopIdleSleepBreathing();
        _idleSleepStage = MascotIdleSleepStage.Awake;
        HideChargingEyes(immediate: true);
        HideSystemFeedbackContainer(immediate: true);
        if (_activeOverlay != MascotInteractionOverlay.None)
        {
            ClearInteractionOverlay(immediate: true);
        }
        ResetInteractionCounters();

        _glanceTimer.Stop();
        _blinkTimer.Stop();

        var fadeEase = new QuadraticEase { EasingMode = EasingMode.EaseInOut };

        // Fade out open capsule eyes
        var pillFadeOut = new DoubleAnimation(0.0, duration) { EasingFunction = fadeEase };
        LeftEyePill.BeginAnimation(OpacityProperty, pillFadeOut);
        RightEyePill.BeginAnimation(OpacityProperty, pillFadeOut);

        // Fade in closed sleeping eye arches
        var closedFadeIn = new DoubleAnimation(1.0, duration) { EasingFunction = fadeEase };
        LeftClosedEye.BeginAnimation(OpacityProperty, closedFadeIn);
        RightClosedEye.BeginAnimation(OpacityProperty, closedFadeIn);
    }

    /// <summary>
    /// Restores normal open capsule eyes and re-enables organic glance and blinking.
    /// In Working or Completed state, preserves the determined working eyes or completed smile without exposing white pupils.
    /// </summary>
    public void RestoreNormalEyes(TimeSpan duration)
    {
        if (LeftClosedEye == null || RightClosedEye == null ||
            LeftEyePill == null || RightEyePill == null) return;

        _isSleeping = false;
        if (_activeOverlay != MascotInteractionOverlay.None)
        {
            return;
        }

        // In Working state: strictly keep white capsule pills hidden and focused purple working eyes active
        if (_underlyingState == Orbit.Models.AgentState.Working)
        {
            LeftClosedEye.BeginAnimation(OpacityProperty, null);
            RightClosedEye.BeginAnimation(OpacityProperty, null);
            LeftClosedEye.Opacity = 0.0;
            RightClosedEye.Opacity = 0.0;

            LeftEyePill.BeginAnimation(OpacityProperty, null);
            RightEyePill.BeginAnimation(OpacityProperty, null);
            LeftEyePill.Opacity = 0.0;
            RightEyePill.Opacity = 0.0;

            if (LeftSmilingEye != null && RightSmilingEye != null)
            {
                LeftSmilingEye.BeginAnimation(OpacityProperty, null);
                RightSmilingEye.BeginAnimation(OpacityProperty, null);
                LeftSmilingEye.Opacity = 0.0;
                RightSmilingEye.Opacity = 0.0;
            }

            if (LeftWorkingEye != null && RightWorkingEye != null)
            {
                LeftWorkingEye.BeginAnimation(OpacityProperty, null);
                RightWorkingEye.BeginAnimation(OpacityProperty, null);
                LeftWorkingEye.Opacity = 1.0;
                RightWorkingEye.Opacity = 1.0;
            }

            _glanceTimer.Stop();
            _blinkTimer.Stop();
            return;
        }

        // In Completed state: strictly keep white capsule pills hidden and smiling eyes active
        if (_underlyingState == Orbit.Models.AgentState.Completed || _isHoldingDoneState)
        {
            LeftClosedEye.BeginAnimation(OpacityProperty, null);
            RightClosedEye.BeginAnimation(OpacityProperty, null);
            LeftClosedEye.Opacity = 0.0;
            RightClosedEye.Opacity = 0.0;

            LeftEyePill.BeginAnimation(OpacityProperty, null);
            RightEyePill.BeginAnimation(OpacityProperty, null);
            LeftEyePill.Opacity = 0.0;
            RightEyePill.Opacity = 0.0;

            if (LeftWorkingEye != null && RightWorkingEye != null)
            {
                LeftWorkingEye.BeginAnimation(OpacityProperty, null);
                RightWorkingEye.BeginAnimation(OpacityProperty, null);
                LeftWorkingEye.Opacity = 0.0;
                RightWorkingEye.Opacity = 0.0;
            }

            if (LeftSmilingEye != null && RightSmilingEye != null)
            {
                LeftSmilingEye.BeginAnimation(OpacityProperty, null);
                RightSmilingEye.BeginAnimation(OpacityProperty, null);
                LeftSmilingEye.Opacity = 1.0;
                RightSmilingEye.Opacity = 1.0;
            }

            _glanceTimer.Stop();
            _blinkTimer.Stop();
            return;
        }

        if (ShouldDisplayChargingEyes())
        {
            if (duration <= TimeSpan.Zero)
            {
                LeftClosedEye.BeginAnimation(OpacityProperty, null);
                RightClosedEye.BeginAnimation(OpacityProperty, null);
                LeftClosedEye.Opacity = 0.0;
                RightClosedEye.Opacity = 0.0;
            }
            else
            {
                var fadeEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };
                var closedFadeOut = new DoubleAnimation(0.0, duration) { EasingFunction = fadeEase };
                LeftClosedEye.BeginAnimation(OpacityProperty, closedFadeOut);
                RightClosedEye.BeginAnimation(OpacityProperty, closedFadeOut);
            }
            ShowChargingEyes(animate: duration > TimeSpan.Zero);
            return;
        }

        if (duration <= TimeSpan.Zero)
        {
            LeftClosedEye.BeginAnimation(OpacityProperty, null);
            RightClosedEye.BeginAnimation(OpacityProperty, null);
            LeftClosedEye.Opacity = 0.0;
            RightClosedEye.Opacity = 0.0;

            LeftEyePill.BeginAnimation(OpacityProperty, null);
            RightEyePill.BeginAnimation(OpacityProperty, null);
            LeftEyePill.Opacity = 1.0;
            RightEyePill.Opacity = 1.0;
        }
        else
        {
            var fadeEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            var closedFadeOut = new DoubleAnimation(0.0, duration) { EasingFunction = fadeEase };
            LeftClosedEye.BeginAnimation(OpacityProperty, closedFadeOut);
            RightClosedEye.BeginAnimation(OpacityProperty, closedFadeOut);

            var pillFadeIn = new DoubleAnimation(1.0, duration) { EasingFunction = fadeEase };
            LeftEyePill.BeginAnimation(OpacityProperty, pillFadeIn);
            RightEyePill.BeginAnimation(OpacityProperty, pillFadeIn);
        }

        if (!_isTrackingCursor)
        {
            _glanceTimer.Start();
        }
        _blinkTimer.Start();
    }

    /// <summary>
    /// Smooth organic blinking using cubic ease animations on vertical sclera scale.
    /// Operates concurrently with pupil translation.
    /// </summary>
    public void TriggerBlink(bool isDoubleBlink = false)
    {
        if (_underlyingState == Orbit.Models.AgentState.Working ||
            _activeOverlay != MascotInteractionOverlay.None ||
            _isSleeping ||
            _idleSleepStage == MascotIdleSleepStage.Asleep ||
            _isSystemFeedbackActive ||
            ShouldDisplayChargingEyes())
        {
            return; // Maintain rock-solid, focused concentration during active work or interaction overlays
        }

        double restScaleY = GetTargetIdleEyeScaleY();
        var blinkAnimation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(180)
        };

        // Keyframe sequence: Open -> Closed -> Open
        blinkAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(restScaleY, KeyTime.FromPercent(0.0)));
        blinkAnimation.KeyFrames.Add(new SplineDoubleKeyFrame(0.06, KeyTime.FromPercent(0.45), new KeySpline(0.4, 0.0, 0.2, 1.0)));
        blinkAnimation.KeyFrames.Add(new SplineDoubleKeyFrame(restScaleY, KeyTime.FromPercent(1.0), new KeySpline(0.1, 0.0, 0.2, 1.0)));

        LeftEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, blinkAnimation);
        RightEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, blinkAnimation);

        // Reset timer with organic variation (slower when drowsy)
        double baseBlink = _idleSleepStage == MascotIdleSleepStage.Drowsy ? 4.8 : 2.5;
        _blinkTimer.Interval = TimeSpan.FromSeconds(baseBlink + (_random.NextDouble() * 3.5));

        // Occasional natural double-blink (15% chance)
        if (!isDoubleBlink && _random.NextDouble() < 0.15)
        {
            var doubleBlinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            doubleBlinkTimer.Tick += (s, e) =>
            {
                doubleBlinkTimer.Stop();
                TriggerBlink(true);
            };
            doubleBlinkTimer.Start();
        }
    }

    /// <summary>
    /// Follows the mouse cursor smoothly while inside the ORBIT window.
    /// Calculates direction vector from each eye's centre and clamps within the sclera.
    /// Fast and responsive with micro-easing to eliminate lag while avoiding jitter.
    /// <summary>
    /// Follows the mouse cursor smoothly while inside the ORBIT window.
    /// Calculates direction vector from each eye's centre and clamps within the notch.
    /// In expanded form, the black eyeballs follow the cursor with even greater flexibility and agility.
    /// </summary>
    public void TrackCursor(Point cursorRelativeToMascot)
    {
        if (_underlyingState == Orbit.Models.AgentState.Working ||
            _activeOverlay != MascotInteractionOverlay.None ||
            _isSleeping ||
            _isChargingVisualActive ||
            _isSystemFeedbackActive ||
            _isHoldingDoneState)
        {
            return; // Maintain rock-solid, focused concentration during active work, charging, system feedback, or interaction overlays
        }

        if (_idleSleepStage != MascotIdleSleepStage.Awake)
        {
            WakeFromIdleSleep();
        }

        bool wasIdle = !_isTrackingCursor;
        _isTrackingCursor = true;
        _glanceTimer.Stop();

        // Eye centres relative to EyeMascot surface (Left eye at ~11,13; Right eye at ~43,13)
        var (leftX, leftY) = CalculatePupilOffset(cursorRelativeToMascot.X - 11.0, cursorRelativeToMascot.Y - 13.0);
        var (rightX, rightY) = CalculatePupilOffset(cursorRelativeToMascot.X - 43.0, cursorRelativeToMascot.Y - 13.0);

        var (leftEyeballX, leftEyeballY) = CalculateEyeballOffset(cursorRelativeToMascot.X - 11.0, cursorRelativeToMascot.Y - 13.0);
        var (rightEyeballX, rightEyeballY) = CalculateEyeballOffset(cursorRelativeToMascot.X - 43.0, cursorRelativeToMascot.Y - 13.0);

        if (wasIdle)
        {
            // Initial acquisition: smooth 100ms glide from wherever the idle gaze was
            _lastTargetLeftX = leftX;
            _lastTargetLeftY = leftY;
            _lastTargetRightX = rightX;
            _lastTargetRightY = rightY;
            _lastEyeballLeftX = leftEyeballX;
            _lastEyeballLeftY = leftEyeballY;
            _lastEyeballRightX = rightEyeballX;
            _lastEyeballRightY = rightEyeballY;

            AnimatePupilsIndividual(leftX, leftY, rightX, rightY, 
                leftEyeballX, leftEyeballY, rightEyeballX, rightEyeballY, 
                TimeSpan.FromMilliseconds(100));
            return;
        }

        // Active tracking: fast, fluid response with micro-threshold to prevent redundant redraws
        if (Math.Abs(leftX - _lastTargetLeftX) > 0.04 || Math.Abs(leftY - _lastTargetLeftY) > 0.04 ||
            Math.Abs(leftEyeballX - _lastEyeballLeftX) > 0.04 || Math.Abs(leftEyeballY - _lastEyeballLeftY) > 0.04)
        {
            _lastTargetLeftX = leftX;
            _lastTargetLeftY = leftY;
            _lastTargetRightX = rightX;
            _lastTargetRightY = rightY;
            _lastEyeballLeftX = leftEyeballX;
            _lastEyeballLeftY = leftEyeballY;
            _lastEyeballRightX = rightEyeballX;
            _lastEyeballRightY = rightEyeballY;

            AnimatePupilsIndividual(leftX, leftY, rightX, rightY, 
                leftEyeballX, leftEyeballY, rightEyeballX, rightEyeballY, 
                TimeSpan.FromMilliseconds(20));
        }
    }

    /// <summary>
    /// Smoothly transitions away from cursor tracking back to playful idle gaze.
    /// </summary>
    public void OnWindowMouseLeave()
    {
        if (!_isTrackingCursor) return;

        _isTrackingCursor = false;
        _lastTargetLeftX = 0.0;
        _lastTargetLeftY = 0.0;
        _lastTargetRightX = 0.0;
        _lastTargetRightY = 0.0;
        _lastEyeballLeftX = 0.0;
        _lastEyeballLeftY = 0.0;
        _lastEyeballRightX = 0.0;
        _lastEyeballRightY = 0.0;
        _consecutiveInactiveTicks = 0;

        if (_activeOverlay == MascotInteractionOverlay.None &&
            !_isSleeping &&
            !_isChargingVisualActive &&
            !_isSystemFeedbackActive &&
            _underlyingState != Orbit.Models.AgentState.Working &&
            !_isHoldingDoneState)
        {
            // Smoothly glide both white capsules and black eyeballs to resting center
            AnimatePupilsIndividual(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, TimeSpan.FromMilliseconds(280));

            _glanceTimer.Interval = TimeSpan.FromSeconds(2.0 + (_random.NextDouble() * 1.5));
            _glanceTimer.Start();
        }
    }

    /// <summary>
    /// Clamps white capsule displacement within an elliptic boundary inside the notch cradle.
    /// In closed form: retains exact subtle deflection (4.0px X, 2.6px Y).
    /// In expanded form: allows full expressive motion across the mascot boundary (7.5px X, 4.5px Y down),
    /// strictly clamped so eyes and mouth never leave the mascot notch boundary or enter the parent box.
    /// </summary>
    private (double x, double y) CalculatePupilOffset(double deltaX, double deltaY)
    {
        double maxRadiusX = IsExpanded ? 7.5 : 4.0;
        double maxRadiusYUp = IsExpanded ? 2.5 : 2.6;
        double maxRadiusYDown = IsExpanded ? 4.5 : 2.6;

        double dist = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        if (dist < 0.1) return (0.0, 0.0);

        // Normalize direction vector
        double dirX = deltaX / dist;
        double dirY = deltaY / dist;

        // Snappy distance response: reaches full gaze deflection smoothly
        double reachDistance = IsExpanded ? 50.0 : 30.0;
        double intensity = Math.Min(1.0, dist / reachDistance);

        double maxRadiusY = dirY >= 0 ? maxRadiusYDown : maxRadiusYUp;

        // Elliptically clamped offsets
        double targetX = dirX * maxRadiusX * intensity;
        double targetY = dirY * maxRadiusY * intensity;

        return (targetX, targetY);
    }

    /// <summary>
    /// Calculates the displacement for the tiny black eyeballs nested inside the white eye capsules.
    /// In idle/collapsed form: moves towards the edges in unison with glances (max 2.5px X, 2.0px Y).
    /// In expanded form: tracks the cursor with maximum flexibility and agile responsiveness (max 3.5px X, 4.2px Y down, 2.4px Y up),
    /// eagerly leading the gaze towards the cursor across the dashboard cards.
    /// </summary>
    private (double x, double y) CalculateEyeballOffset(double deltaX, double deltaY)
    {
        double maxEyeballX = IsExpanded ? 3.5 : 2.5;
        double maxEyeballYUp = IsExpanded ? 2.4 : 1.8;
        double maxEyeballYDown = IsExpanded ? 4.2 : 2.2;

        double dist = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        if (dist < 0.1) return (0.0, 0.0);

        double dirX = deltaX / dist;
        double dirY = deltaY / dist;

        // In expanded form, black eyeballs are extra agile and snappy (reach full deflection faster than the white eyes)
        double reachDistance = IsExpanded ? 32.0 : 25.0;
        double intensity = Math.Min(1.0, dist / reachDistance);

        double maxEyeballY = dirY >= 0 ? maxEyeballYDown : maxEyeballYUp;

        double targetX = dirX * maxEyeballX * intensity;
        double targetY = dirY * maxEyeballY * intensity;

        return (targetX, targetY);
    }

    /// <summary>
    /// Periodic global cursor awareness and organic autonomous gaze behavior.
    /// Reuses the existing 2–4 second glance timer with zero mouse hooks or continuous polling.
    /// Samples GetCursorPos() periodically to gently glance toward user activity on the desktop,
    /// while transitioning into relaxed autonomous glances when the mouse is inactive (8–12 seconds).
    /// </summary>
    private void TriggerGlance()
    {
        if (_isTrackingCursor ||
            _underlyingState == Orbit.Models.AgentState.Working ||
            _activeOverlay != MascotInteractionOverlay.None ||
            _isSleeping) return;

        // Evaluate system-wide idle time (keyboard + mouse) for Drowsy / Sleepy Mode
        if (CanEvaluateIdleSleep())
        {
            uint idleMs = _idleTimeProvider();
            if (idleMs >= AsleepIdleThresholdMs)
            {
                TransitionIdleSleepStage(MascotIdleSleepStage.Asleep);
                return;
            }
            if (idleMs >= DrowsyIdleThresholdMs)
            {
                TransitionIdleSleepStage(MascotIdleSleepStage.Drowsy);
                MaybeTriggerDrowsyYawn();
            }
            else if (_idleSleepStage != MascotIdleSleepStage.Awake)
            {
                WakeFromIdleSleep();
            }
        }
        else if (_idleSleepStage != MascotIdleSleepStage.Awake)
        {
            WakeFromIdleSleep();
        }

        if (_idleSleepStage == MascotIdleSleepStage.Asleep)
        {
            return;
        }

        // Sample global cursor position via Win32 (sub-microsecond instantaneous check)
        bool hasCursor = NativeMethods.GetCursorPos(out NativeMethods.POINT cursorPt);

        if (hasCursor)
        {
            int dx = Math.Abs(cursorPt.X - _lastSampledCursorPos.X);
            int dy = Math.Abs(cursorPt.Y - _lastSampledCursorPos.Y);
            if (dx > 6 || dy > 6)
            {
                _consecutiveInactiveTicks = 0;
                _lastSampledCursorPos = cursorPt;
            }
            else
            {
                _consecutiveInactiveTicks++;
            }
        }

        // Mouse inactivity threshold: 3 consecutive ticks (~8–12 seconds) without movement
        bool isMouseInactive = _consecutiveInactiveTicks >= 3;

        double targetX = 0.0;
        double targetY = 0.0;
        TimeSpan animDuration = TimeSpan.FromMilliseconds(300);

        if (hasCursor && !isMouseInactive && _random.Next(100) < 55)
        {
            // --- 55% CHANCE: Organic glance toward user's desktop cursor activity ---
            Point mascotScreenPos;
            try
            {
                mascotScreenPos = IsLoaded && PresentationSource.FromVisual(this) != null
                    ? PointToScreen(new Point(ActualWidth / 2.0, ActualHeight / 2.0))
                    : new Point(SystemParameters.PrimaryScreenWidth / 2.0, 16.0);
            }
            catch
            {
                mascotScreenPos = new Point(SystemParameters.PrimaryScreenWidth / 2.0, 16.0);
            }

            double deltaX = cursorPt.X - mascotScreenPos.X;
            double deltaY = cursorPt.Y - mascotScreenPos.Y;

            // Clamped deflection toward cursor position
            var (eyeX, eyeY) = CalculatePupilOffset(deltaX, deltaY);
            var (ballX, ballY) = CalculateEyeballOffset(deltaX, deltaY);

            // Subtle organic variation factor so gaze is alive and not robotic
            double organicSoftness = 0.85 + (_random.NextDouble() * 0.15);
            targetX = eyeX * organicSoftness;
            targetY = eyeY * organicSoftness;

            AnimatePupilsIndividual(
                targetX, targetY, 
                targetX, targetY, 
                ballX * organicSoftness, ballY * organicSoftness, 
                ballX * organicSoftness, ballY * organicSoftness, 
                animDuration);
        }
        else
        {
            // --- AUTONOMOUS RELAXED BEHAVIOR / INACTIVITY ---
            // When mouse is inactive (>8–12s) or during natural idle variation:
            // Relaxed casual glances around the desktop or resting neutral forward gaze
            int roll = _random.Next(100);

            if (roll < 45)
            {
                // 45% chance: Look straight ahead (centered neutral position)
                targetX = 0.0;
                targetY = 0.0;
            }
            else if (roll < 65)
            {
                // 20% chance: Look left (black eyeballs shift naturally towards the left edge)
                targetX = -2.8 - (_random.NextDouble() * 0.8);
                targetY = (_random.NextDouble() * 1.2) - 0.6;
            }
            else if (roll < 85)
            {
                // 20% chance: Look right (black eyeballs shift naturally towards the right edge)
                targetX = 2.8 + (_random.NextDouble() * 0.8);
                targetY = (_random.NextDouble() * 1.2) - 0.6;
            }
            else if (roll < 93)
            {
                // 8% chance: Look slightly up
                targetX = (_random.NextDouble() * 1.6) - 0.8;
                targetY = -2.0 - (_random.NextDouble() * 0.6);
            }
            else
            {
                // 7% chance: Look slightly down
                targetX = (_random.NextDouble() * 1.6) - 0.8;
                targetY = 1.4 + (_random.NextDouble() * 0.6);
            }

            AnimatePupilsIndividual(targetX, targetY, targetX, targetY, animDuration);
        }

        // Randomize next sampling / glance interval between 2.2s and 3.8s
        _glanceTimer.Interval = TimeSpan.FromSeconds(2.2 + (_random.NextDouble() * 1.6));
    }

    private void AnimatePupilsIndividual(
        double leftX, double leftY, 
        double rightX, double rightY, 
        double leftEyeballX, double leftEyeballY, 
        double rightEyeballX, double rightEyeballY, 
        TimeSpan duration)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        var animLeftX = new DoubleAnimation(leftX, duration) { EasingFunction = ease };
        var animLeftY = new DoubleAnimation(leftY, duration) { EasingFunction = ease };
        var animRightX = new DoubleAnimation(rightX, duration) { EasingFunction = ease };
        var animRightY = new DoubleAnimation(rightY, duration) { EasingFunction = ease };

        LeftEyeTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animLeftX);
        LeftEyeTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animLeftY);

        RightEyeTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animRightX);
        RightEyeTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animRightY);

        // Black eyeballs deflection inside the white capsules
        var animLeftPupilX = new DoubleAnimation(leftEyeballX, duration) { EasingFunction = ease };
        var animLeftPupilY = new DoubleAnimation(leftEyeballY, duration) { EasingFunction = ease };
        var animRightPupilX = new DoubleAnimation(rightEyeballX, duration) { EasingFunction = ease };
        var animRightPupilY = new DoubleAnimation(rightEyeballY, duration) { EasingFunction = ease };

        LeftPupilTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animLeftPupilX);
        LeftPupilTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animLeftPupilY);
        RightPupilTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animRightPupilX);
        RightPupilTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animRightPupilY);

        // Move the mouth smoothly in unison with eye gaze so eyes never overlap the mouth
        double mouthTargetX = (leftX + rightX) * 0.5 * 0.70;
        double mouthTargetY = (leftY + rightY) * 0.5 * 0.55;
        var animMouthX = new DoubleAnimation(mouthTargetX, duration) { EasingFunction = ease };
        var animMouthY = new DoubleAnimation(mouthTargetY, duration) { EasingFunction = ease };

        MouthTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animMouthX);
        MouthTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animMouthY);
    }

    private void AnimatePupilsIndividual(double leftX, double leftY, double rightX, double rightY, TimeSpan duration)
    {
        // For idle glances: black eyeballs move towards the edges in the direction of the gaze
        double factorX = 0.72;
        double factorY = 0.80;
        AnimatePupilsIndividual(
            leftX, leftY, 
            rightX, rightY, 
            leftX * factorX, leftY * factorY, 
            rightX * factorX, rightY * factorY, 
            duration);
    }

    private void StartIdleGlow()
    {
        // Standalone facial features: glow is managed by the surrounding notch container
    }

    /// <summary>
    /// Updates the mascot eye visual state according to real-time AI agent status.
    /// Manages Working eye rings, Completed smiling eyes, and 15–20s DONE persistence.
    /// </summary>
    public void SetAiState(Orbit.Models.AgentState state, string message = "")
    {
        var colorEase = new SineEase { EasingMode = EasingMode.EaseInOut };

        // Handle Attention Badge (!)
        if (state == Orbit.Models.AgentState.Attention)
        {
            AttentionBadge.Visibility = Visibility.Visible;
            var badgeFade = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200));
            AttentionBadge.BeginAnimation(OpacityProperty, badgeFade);

            var pulseAnim = new DoubleAnimation
            {
                From = 1.0,
                To = 1.25,
                Duration = TimeSpan.FromMilliseconds(700),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = colorEase
            };
            AttentionBadgeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pulseAnim);
            AttentionBadgeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pulseAnim);
        }
        else
        {
            if (AttentionBadge.Visibility == Visibility.Visible)
            {
                var badgeFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200));
                badgeFadeOut.Completed += (s, e) =>
                {
                    AttentionBadge.Visibility = Visibility.Collapsed;
                    AttentionBadgeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                    AttentionBadgeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
                };
                AttentionBadge.BeginAnimation(OpacityProperty, badgeFadeOut);
            }
        }

        // Manage DONE (Completed) State Persistence & Transitions
        if (state == Orbit.Models.AgentState.Working)
        {
            // Any new working task immediately cancels previous DONE persistence
            CancelDoneHold();
            _isDoneExpired = false;
            _lastCompletedMessage = null;
            _underlyingState = Orbit.Models.AgentState.Working;
            if (_activeOverlay == MascotInteractionOverlay.None && !_isSleeping)
            {
                ApplyVisualState(Orbit.Models.AgentState.Working);
            }
            return;
        }

        if (state == Orbit.Models.AgentState.Attention || state == Orbit.Models.AgentState.Error)
        {
            // Attention/Error cancels any DONE hold and lower-priority interaction overlays immediately
            CancelDoneHold();
            _underlyingState = state;
            if (_activeOverlay != MascotInteractionOverlay.None)
            {
                ClearInteractionOverlay(immediate: true);
                ResetInteractionCounters();
            }
            if (!_isSleeping)
            {
                ApplyVisualState(state);
            }
            return;
        }

        if (state == Orbit.Models.AgentState.Completed)
        {
            // Avoid re-triggering if this specific completion already timed out into Idle
            if (_isDoneExpired && _lastCompletedMessage == message)
            {
                _underlyingState = Orbit.Models.AgentState.Idle;
                if (_activeOverlay == MascotInteractionOverlay.None && !_isSleeping)
                {
                    ApplyVisualState(Orbit.Models.AgentState.Idle);
                }
                return;
            }

            _lastCompletedMessage = message;
            _isDoneExpired = false;
            _isHoldingDoneState = true;
            _underlyingState = Orbit.Models.AgentState.Completed;
            StartDoneTimer();
            if (_activeOverlay == MascotInteractionOverlay.None && !_isSleeping)
            {
                ApplyVisualState(Orbit.Models.AgentState.Completed);
            }
            return;
        }

        // State is Idle (or Default)
        if (_isHoldingDoneState)
        {
            // Keep green DONE indicator visible for the remainder of the 15-20s timeout
            _underlyingState = Orbit.Models.AgentState.Completed;
            return;
        }

        CancelDoneHold();
        _underlyingState = Orbit.Models.AgentState.Idle;
        if (_activeOverlay == MascotInteractionOverlay.None && !_isSleeping)
        {
            ApplyVisualState(Orbit.Models.AgentState.Idle);
        }
    }

    private void StartDoneTimer()
    {
        _donePersistenceTimer?.Stop();
        int token = ++_doneTimerToken;

        _donePersistenceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(18) // ~18 seconds persistence (within 15–20s requirement)
        };
        _donePersistenceTimer.Tick += (s, e) =>
        {
            _donePersistenceTimer?.Stop();
            _donePersistenceTimer = null;

            // Stale timer verification
            if (_doneTimerToken != token) return;

            _isHoldingDoneState = false;
            _isDoneExpired = true;
            _underlyingState = Orbit.Models.AgentState.Idle;

            // Return to Idle state if no interaction overlay is active
            if (_activeOverlay == MascotInteractionOverlay.None && !_isSleeping)
            {
                ApplyVisualState(Orbit.Models.AgentState.Idle);
            }
        };
        _donePersistenceTimer.Start();
    }

    private void CancelDoneHold()
    {
        _doneTimerToken++;
        if (_donePersistenceTimer != null)
        {
            _donePersistenceTimer.Stop();
            _donePersistenceTimer = null;
        }
        _isHoldingDoneState = false;
    }

    /// <summary>
    /// Smoothly transitions ORBIT Mascot's tiny expressive mouth between AgentState expressions.
    /// </summary>
    private void SetMouthExpression(Orbit.Models.AgentState state)
    {
        if (MouthPath == null) return;

        var targetGeometry = state switch
        {
            Orbit.Models.AgentState.Working => GeometryMouthWorking,
            Orbit.Models.AgentState.Completed => GeometryMouthCompleted,
            Orbit.Models.AgentState.Attention => GeometryMouthAttention,
            Orbit.Models.AgentState.Error => GeometryMouthError,
            _ => (_isLowBattery && !_isChargingVisualActive) ? GeometryMouthError : GeometryMouthIdle
        };

        if (_currentMouthState == state && MouthPath.Data == targetGeometry)
        {
            return;
        }

        _currentMouthState = state;

        if (!IsLoaded || MouthPath.Data == null)
        {
            MouthPath.Data = targetGeometry;
            return;
        }

        // Smooth subtle fade/scale transition
        var fadeOut = new DoubleAnimation(0.2, TimeSpan.FromMilliseconds(90))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var scaleOut = new DoubleAnimation(0.85, TimeSpan.FromMilliseconds(90))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };

        fadeOut.Completed += (s, e) =>
        {
            MouthPath.Data = targetGeometry;

            var fadeIn = new DoubleAnimation(0.85, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            var scaleIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };

            MouthPath.BeginAnimation(OpacityProperty, fadeIn);
            MouthScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scaleIn);
            MouthScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scaleIn);
        };

        MouthPath.BeginAnimation(OpacityProperty, fadeOut);
        MouthScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scaleOut);
        MouthScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scaleOut);
    }

    private void ApplyVisualState(Orbit.Models.AgentState state)
    {
        if (ShouldDisplaySystemFeedback())
        {
            ShowSystemFeedbackContainer(animate: IsLoaded);
            VisualStateChanged?.Invoke(state);
            return;
        }

        SetMouthExpression(state);
        if (MouthPath != null)
        {
            MouthPath.BeginAnimation(OpacityProperty, null);
            MouthPath.Opacity = 1.0;
        }
        ApplyEyeMicroInteractions(state);
        VisualStateChanged?.Invoke(state);
    }

    private void ApplyEyeMicroInteractions(Orbit.Models.AgentState state)
    {
        if (LeftSmilingEye == null || RightSmilingEye == null ||
            LeftEyePill == null || RightEyePill == null)
        {
            return;
        }

        var fadeEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        switch (state)
        {
            case Orbit.Models.AgentState.Working:
            {
                // WORKING: Determined focused eye expression (narrowed, inward-angled upper lid) with vibrant neon purple glow
                _glanceTimer.Stop();
                _blinkTimer.Stop();
                HideChargingEyes(immediate: !IsLoaded);
                AnimatePupilsIndividual(0.0, 0.0, 0.0, 0.0, TimeSpan.FromMilliseconds(180));

                LeftSmilingEye.BeginAnimation(OpacityProperty, null);
                RightSmilingEye.BeginAnimation(OpacityProperty, null);
                LeftSmilingEye.Opacity = 0.0;
                RightSmilingEye.Opacity = 0.0;

                if (LeftClosedEye != null)
                {
                    LeftClosedEye.BeginAnimation(OpacityProperty, null);
                    LeftClosedEye.Opacity = 0.0;
                }
                if (RightClosedEye != null)
                {
                    RightClosedEye.BeginAnimation(OpacityProperty, null);
                    RightClosedEye.Opacity = 0.0;
                }

                // Hide relaxed normal pill eyes immediately to eliminate any white pupil artifacts
                LeftEyePill.BeginAnimation(OpacityProperty, null);
                RightEyePill.BeginAnimation(OpacityProperty, null);
                LeftEyePill.Opacity = 0.0;
                RightEyePill.Opacity = 0.0;

                // Reveal focused working eyes
                if (LeftWorkingEye != null && RightWorkingEye != null)
                {
                    var workingBrush = _isAiGeneratingMode ? BrushAiWorkingEye : BrushWorkingBorder;
                    var workingGlowColor = _isAiGeneratingMode ? ColorAiWorking : ColorWorking;
                    LeftWorkingEye.Fill = workingBrush;
                    RightWorkingEye.Fill = workingBrush;
                    if (LeftWorkingGlow != null) LeftWorkingGlow.Color = workingGlowColor;
                    if (RightWorkingGlow != null) RightWorkingGlow.Color = workingGlowColor;

                    if (!IsLoaded)
                    {
                        LeftWorkingEye.BeginAnimation(OpacityProperty, null);
                        RightWorkingEye.BeginAnimation(OpacityProperty, null);
                        LeftWorkingEye.Opacity = 1.0;
                        RightWorkingEye.Opacity = 1.0;
                    }
                    else
                    {
                        var workingFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = fadeEase };
                        LeftWorkingEye.BeginAnimation(OpacityProperty, workingFadeIn);
                        RightWorkingEye.BeginAnimation(OpacityProperty, workingFadeIn);

                        // Subtle, premium glow breathing pulse on drop shadow
                        var glowPulse = new DoubleAnimation
                        {
                            From = 10.0,
                            To = 14.0,
                            Duration = TimeSpan.FromMilliseconds(1200),
                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever,
                            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                        };
                        LeftWorkingGlow?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, glowPulse);
                        RightWorkingGlow?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, glowPulse);
                    }
                }

                // Concentrated flat horizontal mouth stroke
                if (MouthPath != null) MouthPath.Stroke = _isAiGeneratingMode ? BrushAiWorkingMouth : BrushWorkingMouth;
                break;
            }

            case Orbit.Models.AgentState.Completed:
            {
                // COMPLETED: Smiling eye arches (◠ ◠) in emerald green (#10B981) + uplifted friendly green smile
                StopEyeRings();
                ResetWorkingEyeState();
                HideChargingEyes(immediate: !IsLoaded);

                if (!IsLoaded)
                {
                    LeftEyePill.BeginAnimation(OpacityProperty, null);
                    RightEyePill.BeginAnimation(OpacityProperty, null);
                    LeftEyePill.Opacity = 0.0;
                    RightEyePill.Opacity = 0.0;

                    LeftSmilingEye.BeginAnimation(OpacityProperty, null);
                    RightSmilingEye.BeginAnimation(OpacityProperty, null);
                    LeftSmilingEye.Opacity = 1.0;
                    RightSmilingEye.Opacity = 1.0;
                }
                else
                {
                    var pillFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = fadeEase };
                    LeftEyePill.BeginAnimation(OpacityProperty, pillFadeOut);
                    RightEyePill.BeginAnimation(OpacityProperty, pillFadeOut);

                    var smileFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = fadeEase };
                    LeftSmilingEye.BeginAnimation(OpacityProperty, smileFadeIn);
                    RightSmilingEye.BeginAnimation(OpacityProperty, smileFadeIn);

                    // Uplift mouth slightly in Done state
                    MouthTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(-4.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = fadeEase });
                }

                if (MouthPath != null) MouthPath.Stroke = BrushCompletedBorder;
                break;
            }

            case Orbit.Models.AgentState.Attention:
            case Orbit.Models.AgentState.Error:
            {
                // ATTENTION / ERROR: Normal eyes with red attention badge/glow
                StopEyeRings();
                ResetWorkingEyeState();
                RestoreNormalEyes();
                if (MouthPath != null) MouthPath.Stroke = System.Windows.Media.Brushes.White;
                break;
            }

            default:
            {
                // IDLE: Standard expressive white eyes, gentle smile, organic glance (or Layer 2 charging eyes if active)
                StopEyeRings();
                ResetWorkingEyeState();
                if (ShouldDisplayChargingEyes())
                {
                    ShowChargingEyes(animate: true);
                    if (MouthPath != null) MouthPath.Stroke = System.Windows.Media.Brushes.White;
                    break;
                }
                RestoreNormalEyes();
                if (MouthPath != null) MouthPath.Stroke = System.Windows.Media.Brushes.White;
                if (!_isTrackingCursor)
                {
                    _glanceTimer.Start();
                }
                break;
            }
        }
    }

    private void StopEyeRings()
    {
    }

    private void RestoreNormalEyes()
    {
        if (LeftSmilingEye == null || RightSmilingEye == null ||
            LeftEyePill == null || RightEyePill == null) return;

        LeftSmilingEye.BeginAnimation(OpacityProperty, null);
        RightSmilingEye.BeginAnimation(OpacityProperty, null);
        LeftSmilingEye.Opacity = 0.0;
        RightSmilingEye.Opacity = 0.0;

        if (LeftClosedEye != null)
        {
            LeftClosedEye.BeginAnimation(OpacityProperty, null);
            LeftClosedEye.Opacity = 0.0;
        }
        if (RightClosedEye != null)
        {
            RightClosedEye.BeginAnimation(OpacityProperty, null);
            RightClosedEye.Opacity = 0.0;
        }

        if (ShouldDisplayChargingEyes())
        {
            ShowChargingEyes(animate: true);
            return;
        }
        HideChargingEyes(immediate: true);

        if (LeftWorkingEye != null)
        {
            LeftWorkingEye.BeginAnimation(OpacityProperty, null);
            LeftWorkingEye.Opacity = 0.0;
        }
        if (RightWorkingEye != null)
        {
            RightWorkingEye.BeginAnimation(OpacityProperty, null);
            RightWorkingEye.Opacity = 0.0;
        }

        var pillFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200));
        LeftEyePill.BeginAnimation(OpacityProperty, pillFadeIn);
        RightEyePill.BeginAnimation(OpacityProperty, pillFadeIn);
    }

    private void ResetWorkingEyeState()
    {
        // Stop pulse animation and fade out working eyes
        if (LeftWorkingEye != null && RightWorkingEye != null)
        {
            LeftWorkingEye.BeginAnimation(OpacityProperty, null);
            RightWorkingEye.BeginAnimation(OpacityProperty, null);
            LeftWorkingEye.Opacity = 0.0;
            RightWorkingEye.Opacity = 0.0;

            LeftWorkingGlow?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, null);
            RightWorkingGlow?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, null);
        }

        // Smoothly restore eye colors to normal white
        var whiteColorAnim = new ColorAnimation(ColorEyeWhite, TimeSpan.FromMilliseconds(200));
        LeftEyeBrush?.BeginAnimation(System.Windows.Media.SolidColorBrush.ColorProperty, whiteColorAnim);
        RightEyeBrush?.BeginAnimation(System.Windows.Media.SolidColorBrush.ColorProperty, whiteColorAnim);
        LeftEyeGlow?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.ColorProperty, whiteColorAnim);
        RightEyeGlow?.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.ColorProperty, whiteColorAnim);

        // Reset any mouth uplift animation
        MouthTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);

        if (_isAiGeneratingMode)
        {
            ResetAiWorkingEyeColors();
        }
    }

    /// <summary>
    /// Activates or deactivates the dedicated AI generation visual state,
    /// recoloring the existing focused Working-state eyes and mouth to emerald green.
    /// </summary>
    public void SetAiGenerating(bool isGenerating)
    {
        _isAiGeneratingMode = isGenerating;
        if (isGenerating)
        {
            SetAiState(Orbit.Models.AgentState.Working, "AI Thinking");
        }
        else
        {
            ResetAiWorkingEyeColors();
        }
    }

    private void ResetAiWorkingEyeColors()
    {
        _isAiGeneratingMode = false;
        if (LeftWorkingEye != null) LeftWorkingEye.Fill = BrushWorkingBorder;
        if (RightWorkingEye != null) RightWorkingEye.Fill = BrushWorkingBorder;
        if (LeftWorkingGlow != null) LeftWorkingGlow.Color = ColorWorking;
        if (RightWorkingGlow != null) RightWorkingGlow.Color = ColorWorking;
        if (MouthPath != null) MouthPath.Stroke = BrushWorkingMouth;
    }

    /// <summary>
    /// Forcibly resets the mascot back to its default Idle state,
    /// cancelling any active Done/Completed hold and restoring normal white eyes.
    /// </summary>
    public void ResetToIdle(bool immediate = false)
    {
        _isSleeping = false;
        _underlyingState = Orbit.Models.AgentState.Idle;
        ClearInteractionOverlay(immediate: true);
        ResetInteractionCounters();
        CancelDoneHold();
        _isAiGeneratingMode = false;
        ResetAiWorkingEyeColors();
        ApplyVisualState(Orbit.Models.AgentState.Idle);
        RestoreNormalEyes(immediate ? TimeSpan.Zero : TimeSpan.FromMilliseconds(200));
    }

    /// <summary>
    /// Updates low-battery visual state (gentle eye droop when severe &lt;= 15% and Idle).
    /// </summary>
    public void SetLowBatteryState(bool isLowBattery, bool isSevereLowBattery)
    {
        if (_isLowBattery == isLowBattery && _isSevereLowBattery == isSevereLowBattery) return;
        _isLowBattery = isLowBattery;
        _isSevereLowBattery = isSevereLowBattery;

        if (_activeOverlay == MascotInteractionOverlay.None &&
            !_isSleeping &&
            !_isChargingVisualActive &&
            !_isSystemFeedbackActive &&
            _underlyingState == Orbit.Models.AgentState.Idle &&
            !_isHoldingDoneState)
        {
            SetMouthExpression(Orbit.Models.AgentState.Idle);
            if (_idleSleepStage == MascotIdleSleepStage.Awake)
            {
                ApplyIdleEyeScaleY(GetTargetIdleEyeScaleY());
            }
        }
    }

    internal void SetIdleTimeProviderForTesting(Func<uint> provider)
    {
        _idleTimeProvider = provider ?? NativeMethods.GetSystemIdleTimeMs;
    }

    internal void EvaluateIdleSleepForTesting()
    {
        if (!CanEvaluateIdleSleep())
        {
            if (_idleSleepStage != MascotIdleSleepStage.Awake)
            {
                WakeFromIdleSleep();
            }
            return;
        }

        uint idleMs = _idleTimeProvider();
        if (idleMs >= AsleepIdleThresholdMs)
        {
            TransitionIdleSleepStage(MascotIdleSleepStage.Asleep);
        }
        else if (idleMs >= DrowsyIdleThresholdMs)
        {
            TransitionIdleSleepStage(MascotIdleSleepStage.Drowsy);
        }
        else if (_idleSleepStage != MascotIdleSleepStage.Awake)
        {
            WakeFromIdleSleep();
        }
    }

    private bool CanEvaluateIdleSleep()
    {
        return _underlyingState == Orbit.Models.AgentState.Idle &&
               !_isHoldingDoneState &&
               _activeOverlay == MascotInteractionOverlay.None &&
               !_isSleeping &&
               !_isChargingVisualActive &&
               !_isSystemFeedbackActive;
    }

    private double GetTargetIdleEyeScaleY()
    {
        if (_idleSleepStage == MascotIdleSleepStage.Drowsy) return 0.65;
        if (_isSevereLowBattery) return 0.82;
        return 1.0;
    }

    private void ApplyIdleEyeScaleY(double targetScaleY)
    {
        if (LeftEyeScale == null || RightEyeScale == null) return;
        if (!IsLoaded)
        {
            LeftEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
            RightEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
            LeftEyeScale.ScaleY = targetScaleY;
            RightEyeScale.ScaleY = targetScaleY;
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseInOut };
        var anim = new DoubleAnimation(targetScaleY, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease };
        LeftEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, anim);
        RightEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, anim);
    }

    private void TransitionIdleSleepStage(MascotIdleSleepStage nextStage)
    {
        if (_idleSleepStage == nextStage) return;
        _idleSleepStage = nextStage;

        if (nextStage == MascotIdleSleepStage.Drowsy)
        {
            StopIdleSleepBreathing();
            ApplyIdleEyeScaleY(0.65);
            if (IsLoaded && LeftClosedEye != null && RightClosedEye != null && LeftEyePill != null && RightEyePill != null)
            {
                LeftClosedEye.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
                RightClosedEye.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
                LeftEyePill.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)));
                RightEyePill.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)));
            }
        }
        else if (nextStage == MascotIdleSleepStage.Asleep)
        {
            _blinkTimer.Stop();
            AnimatePupilsIndividual(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, TimeSpan.FromMilliseconds(240));
            if (LeftEyePill != null && RightEyePill != null && LeftClosedEye != null && RightClosedEye != null)
            {
                if (!IsLoaded)
                {
                    LeftEyePill.Opacity = 0.0;
                    RightEyePill.Opacity = 0.0;
                    LeftClosedEye.Opacity = 1.0;
                    RightClosedEye.Opacity = 1.0;
                }
                else
                {
                    var ease = new QuadraticEase { EasingMode = EasingMode.EaseInOut };
                    var dur = TimeSpan.FromMilliseconds(380);
                    LeftEyePill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
                    RightEyePill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
                    LeftClosedEye.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
                    RightClosedEye.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
                }
            }
            StartIdleSleepBreathing();
        }
    }

    public void WakeFromIdleSleep()
    {
        if (_idleSleepStage == MascotIdleSleepStage.Awake) return;
        _idleSleepStage = MascotIdleSleepStage.Awake;
        StopIdleSleepBreathing();

        if (_activeOverlay == MascotInteractionOverlay.None &&
            !_isSleeping &&
            !_isChargingVisualActive &&
            !_isSystemFeedbackActive &&
            _underlyingState == Orbit.Models.AgentState.Idle &&
            !_isHoldingDoneState)
        {
            ApplyIdleEyeScaleY(GetTargetIdleEyeScaleY());
            RestoreNormalEyes(IsLoaded ? TimeSpan.FromMilliseconds(220) : TimeSpan.Zero);
        }
    }

    private void StartIdleSleepBreathing()
    {
        if (!IsLoaded || MascotOverlayScale == null) return;
        var sine = new SineEase { EasingMode = EasingMode.EaseInOut };
        var breathe = new DoubleAnimation(1.0, 1.035, TimeSpan.FromSeconds(1.8))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = sine
        };
        MascotOverlayScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, breathe);
        MascotOverlayScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, breathe);
    }

    private void StopIdleSleepBreathing()
    {
        if (MascotOverlayScale == null) return;
        MascotOverlayScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
        MascotOverlayScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
        MascotOverlayScale.ScaleX = 1.0;
        MascotOverlayScale.ScaleY = 1.0;
    }

    private void MaybeTriggerDrowsyYawn()
    {
        if (!IsLoaded || MouthPath == null || _idleSleepStage != MascotIdleSleepStage.Drowsy) return;
        var now = DateTime.UtcNow;
        if (_lastYawnUtc.HasValue && (now - _lastYawnUtc.Value).TotalSeconds < 25) return;
        if (_random.NextDouble() > 0.25) return;

        _lastYawnUtc = now;
        MouthPath.Data = GeometryMouthSurprised;
        var yawnTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        yawnTimer.Tick += (_, _) =>
        {
            yawnTimer.Stop();
            if (_activeOverlay == MascotInteractionOverlay.None && !_isSystemFeedbackActive && MouthPath != null)
            {
                MouthPath.Data = (_isLowBattery && !_isChargingVisualActive) ? GeometryMouthError : GeometryMouthIdle;
            }
        };
        yawnTimer.Start();
    }

    #region Layer 2: Charging Visuals

    /// <summary>
    /// Activates or deactivates the independent Layer 2 electric-blue charging facial expression.
    /// Never interrupts or resets active petting/irritation/drag overlays or their storyboards.
    /// </summary>
    public void SetChargingVisualActive(bool active)
    {
        if (_isChargingVisualActive == active) return;
        _isChargingVisualActive = active;

        if (_activeOverlay != MascotInteractionOverlay.None || _isSleeping || _isSystemFeedbackActive)
        {
            // Keep Layer 2 state updated, but let active Layer 3 overlay / system feedback / sleep finish undisturbed
            if (!active)
            {
                HideChargingEyes(immediate: true);
            }
            return;
        }

        if (active)
        {
            if (ShouldDisplayChargingEyes())
            {
                SetMouthExpression(Orbit.Models.AgentState.Idle);
                ShowChargingEyes(animate: IsLoaded);
            }
        }
        else
        {
            HideChargingEyes(immediate: !IsLoaded);
            if (_underlyingState == Orbit.Models.AgentState.Idle && !_isHoldingDoneState)
            {
                RestoreNormalEyes();
                if (!_isTrackingCursor)
                {
                    _glanceTimer.Start();
                }
                _blinkTimer.Start();
            }
        }
    }

    private bool ShouldDisplayChargingEyes()
    {
        return _isChargingVisualActive &&
               !_isSystemFeedbackActive &&
               _activeOverlay == MascotInteractionOverlay.None &&
               !_isSleeping &&
               _underlyingState == Orbit.Models.AgentState.Idle &&
               !_isHoldingDoneState;
    }

    #region Layer 3: Temporary System Feedback (Volume & Brightness)

    /// <summary>
    /// Temporarily displays a centered speaker or sun icon in place of ORBIT's eyes.
    /// Never interrupts or resets active petting, irritation, or drag overlays.
    /// </summary>
    public void ShowSystemFeedback(Orbit.Services.SystemControls.SystemControlType controlType, int percentage, bool isMuted = false)
    {
        bool wasActive = _isSystemFeedbackActive;
        _isSystemFeedbackActive = true;

        UpdateSystemFeedbackIconGeometry(controlType, percentage, isMuted);

        if (_activeOverlay != MascotInteractionOverlay.None || _isSleeping)
        {
            // Defer visual icon while petting/irritation/drag is active
            return;
        }

        ShowSystemFeedbackContainer(animate: !wasActive && IsLoaded);
    }

    /// <summary>
    /// Hides the temporary system feedback icon and smoothly restores Layer 1 or Layer 2 eyes.
    /// </summary>
    public void HideSystemFeedback(bool immediate = false)
    {
        if (!_isSystemFeedbackActive) return;
        _isSystemFeedbackActive = false;

        HideSystemFeedbackContainer(immediate || !IsLoaded);

        if (_activeOverlay == MascotInteractionOverlay.None && !_isSleeping)
        {
            var targetState = _isHoldingDoneState ? Orbit.Models.AgentState.Completed : _underlyingState;
            ApplyVisualState(targetState);
        }
    }

    private bool ShouldDisplaySystemFeedback()
    {
        return _isSystemFeedbackActive &&
               _activeOverlay == MascotInteractionOverlay.None &&
               !_isSleeping;
    }

    private void UpdateSystemFeedbackIconGeometry(Orbit.Services.SystemControls.SystemControlType controlType, int percentage, bool isMuted)
    {
        if (SystemFeedbackIconPath == null) return;

        int clamped = Math.Clamp(percentage, 0, 100);
        if (controlType == Orbit.Services.SystemControls.SystemControlType.SystemVolume)
        {
            SystemFeedbackIconPath.Data = (isMuted || clamped == 0)
                ? GeometryVolumeMuted
                : clamped <= 33
                    ? GeometryVolumeLow
                    : clamped <= 75
                        ? GeometryVolumeMedium
                        : GeometryVolumeHigh;

            if (SystemFeedbackIconGlow != null)
            {
                SystemFeedbackIconGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E879F9");
            }

            if (SystemFeedbackAccentLeft != null && SystemFeedbackAccentRight != null)
            {
                bool showAccent = !isMuted && clamped == 100;
                SystemFeedbackAccentLeft.Data = GeometryAccentTickLeft;
                SystemFeedbackAccentRight.Data = GeometryAccentTickRight;
                SystemFeedbackAccentLeft.Stroke = BrushVolumeAccent;
                SystemFeedbackAccentRight.Stroke = BrushVolumeAccent;
                SystemFeedbackAccentLeft.Fill = System.Windows.Media.Brushes.Transparent;
                SystemFeedbackAccentRight.Fill = System.Windows.Media.Brushes.Transparent;
                SystemFeedbackAccentLeft.Opacity = showAccent ? 0.9 : 0.0;
                SystemFeedbackAccentRight.Opacity = showAccent ? 0.9 : 0.0;
            }
        }
        else if (controlType == Orbit.Services.SystemControls.SystemControlType.Brightness)
        {
            SystemFeedbackIconPath.Data = GeometryBrightnessSun;
            if (SystemFeedbackIconGlow != null)
            {
                SystemFeedbackIconGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FACC15");
            }

            if (SystemFeedbackAccentLeft != null && SystemFeedbackAccentRight != null)
            {
                bool showSparkles = clamped == 100;
                SystemFeedbackAccentLeft.Data = GeometryAccentSparkle;
                SystemFeedbackAccentRight.Data = GeometryAccentSparkle;
                SystemFeedbackAccentLeft.Stroke = System.Windows.Media.Brushes.Transparent;
                SystemFeedbackAccentRight.Stroke = System.Windows.Media.Brushes.Transparent;
                SystemFeedbackAccentLeft.Fill = BrushBrightnessAccent;
                SystemFeedbackAccentRight.Fill = BrushBrightnessAccent;
                SystemFeedbackAccentLeft.Opacity = showSparkles ? 0.95 : 0.0;
                SystemFeedbackAccentRight.Opacity = showSparkles ? 0.95 : 0.0;
            }
        }
    }

    private void ShowSystemFeedbackContainer(bool animate)
    {
        if (SystemFeedbackContainer == null) return;

        _blinkTimer.Stop();
        _glanceTimer.Stop();

        HideBaseEyesForOverlay();
        if (MouthPath != null)
        {
            MouthPath.BeginAnimation(OpacityProperty, null);
            MouthPath.Opacity = 0.0;
        }

        SystemFeedbackContainer.Visibility = Visibility.Visible;
        if (!animate)
        {
            SystemFeedbackContainer.BeginAnimation(OpacityProperty, null);
            SystemFeedbackContainer.Opacity = 1.0;
            if (SystemFeedbackScale != null)
            {
                SystemFeedbackScale.ScaleX = 1.0;
                SystemFeedbackScale.ScaleY = 1.0;
            }
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        SystemFeedbackContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        if (SystemFeedbackScale != null)
        {
            var scaleIn = new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
            SystemFeedbackScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scaleIn);
            SystemFeedbackScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scaleIn);
        }
    }

    private void HideSystemFeedbackContainer(bool immediate)
    {
        if (SystemFeedbackContainer == null) return;

        if (immediate)
        {
            SystemFeedbackContainer.BeginAnimation(OpacityProperty, null);
            SystemFeedbackContainer.Opacity = 0.0;
            SystemFeedbackContainer.Visibility = Visibility.Collapsed;
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isSystemFeedbackActive && SystemFeedbackContainer != null)
            {
                SystemFeedbackContainer.Visibility = Visibility.Collapsed;
            }
        };
        SystemFeedbackContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    #endregion

    private void ShowChargingEyes(bool animate)
    {
        if (LeftChargingEye == null || RightChargingEye == null ||
            LeftEyePill == null || RightEyePill == null)
        {
            return;
        }

        _blinkTimer.Stop();
        _glanceTimer.Stop();

        if (!animate || !IsLoaded)
        {
            LeftEyePill.BeginAnimation(OpacityProperty, null);
            RightEyePill.BeginAnimation(OpacityProperty, null);
            LeftEyePill.Opacity = 0.0;
            RightEyePill.Opacity = 0.0;

            LeftChargingEye.BeginAnimation(OpacityProperty, null);
            RightChargingEye.BeginAnimation(OpacityProperty, null);
            LeftChargingEye.Opacity = 1.0;
            RightChargingEye.Opacity = 1.0;

            if (LeftChargingEyeScale != null && RightChargingEyeScale != null)
            {
                LeftChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                LeftChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
                RightChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                RightChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, null);
                LeftChargingEyeScale.ScaleX = 1.0;
                LeftChargingEyeScale.ScaleY = 1.0;
                RightChargingEyeScale.ScaleX = 1.0;
                RightChargingEyeScale.ScaleY = 1.0;
            }
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var fadeOutDur = TimeSpan.FromMilliseconds(140);
        var fadeInDur = TimeSpan.FromMilliseconds(180);

        LeftEyePill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, fadeOutDur) { EasingFunction = ease });
        RightEyePill.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, fadeOutDur) { EasingFunction = ease });

        LeftChargingEye.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, fadeInDur) { EasingFunction = ease });
        RightChargingEye.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, fadeInDur) { EasingFunction = ease });

        if (LeftChargingEyeScale != null && RightChargingEyeScale != null)
        {
            var scaleIn = new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
            LeftChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scaleIn);
            LeftChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scaleIn);
            RightChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scaleIn);
            RightChargingEyeScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scaleIn);
        }
    }

    private void HideChargingEyes(bool immediate)
    {
        if (LeftChargingEye == null || RightChargingEye == null) return;

        if (immediate || !IsLoaded)
        {
            LeftChargingEye.BeginAnimation(OpacityProperty, null);
            RightChargingEye.BeginAnimation(OpacityProperty, null);
            LeftChargingEye.Opacity = 0.0;
            RightChargingEye.Opacity = 0.0;
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        LeftChargingEye.BeginAnimation(OpacityProperty, fadeOut);
        RightChargingEye.BeginAnimation(OpacityProperty, fadeOut);
    }

    #endregion

    #region Petting & Irritated Interaction Overlays

    private void OnMascotMouseEnter(object sender, MouseEventArgs e)
    {
        HandlePettingMouseEnter();
    }

    private void OnMascotMouseLeave(object sender, MouseEventArgs e)
    {
        HandlePettingMouseLeave();
    }

    private void OnMascotPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        HandleMascotClick();
    }

    /// <summary>
    /// Records pointer entry for petting stroke detection.
    /// </summary>
    public void HandlePettingMouseEnter(DateTime? utcNow = null)
    {
        if (_isSleeping) return;
        if (_idleSleepStage != MascotIdleSleepStage.Awake)
        {
            WakeFromIdleSleep();
        }

        var now = utcNow ?? DateTime.UtcNow;
        if (_lastPettingStrokeUtc.HasValue && (now - _lastPettingStrokeUtc.Value) > InteractionConfig.PettingWindow)
        {
            _pettingStrokeCount = 0;
        }

        _isPointerInsideMascot = true;
    }

    /// <summary>
    /// Records pointer exit and counts a completed petting stroke when preceded by an entry.
    /// </summary>
    public void HandlePettingMouseLeave(DateTime? utcNow = null)
    {
        if (!_isPointerInsideMascot) return;
        _isPointerInsideMascot = false;

        if (_isSleeping || IsCriticalSystemState || _activeOverlay >= MascotInteractionOverlay.DragAndDrop)
        {
            return;
        }

        var now = utcNow ?? DateTime.UtcNow;
        if (_lastPettingStrokeUtc.HasValue && (now - _lastPettingStrokeUtc.Value) > InteractionConfig.PettingWindow)
        {
            _pettingStrokeCount = 0;
        }

        _lastPettingStrokeUtc = now;
        _pettingStrokeCount++;

        _pettingWindowTimer.Stop();
        _pettingWindowTimer.Interval = InteractionConfig.PettingWindow;
        _pettingWindowTimer.Start();

        int stage = _pettingStrokeCount >= InteractionConfig.PettingStage3Strokes ? 3
            : _pettingStrokeCount >= InteractionConfig.PettingStage2Strokes ? 2
            : _pettingStrokeCount >= InteractionConfig.PettingStage1Strokes ? 1
            : 0;

        if (stage > 0)
        {
            ActivatePettingStage(stage);
        }
    }

    /// <summary>
    /// Records a click on the mascot and escalates irritation if rapid clicks occur within the configured window.
    /// </summary>
    public void HandleMascotClick(DateTime? utcNow = null)
    {
        if (_isSleeping || IsCriticalSystemState) return;
        if (_idleSleepStage != MascotIdleSleepStage.Awake)
        {
            WakeFromIdleSleep();
        }

        var now = utcNow ?? DateTime.UtcNow;
        _recentClickTimestamps.Enqueue(now);

        while (_recentClickTimestamps.Count > 0 &&
               (now - _recentClickTimestamps.Peek()) > InteractionConfig.ClickWindow)
        {
            _recentClickTimestamps.Dequeue();
        }

        int clicks = _recentClickTimestamps.Count;
        int stage = clicks >= InteractionConfig.IrritationStage3Clicks ? 3
            : clicks >= InteractionConfig.IrritationStage2Clicks ? 2
            : clicks >= InteractionConfig.IrritationStage1Clicks ? 1
            : 0;

        if (stage > 0)
        {
            ActivateIrritationStage(stage);
        }
    }

    /// <summary>
    /// Ends any active petting or irritation overlay and smoothly restores the preserved underlying state.
    /// </summary>
    public void EndInteractionOverlay(bool immediate = false)
    {
        if (_activeOverlay == MascotInteractionOverlay.None) return;

        ClearInteractionOverlay(immediate);
        ResetInteractionCounters();

        if (!_isSleeping)
        {
            var targetState = _isHoldingDoneState
                ? Orbit.Models.AgentState.Completed
                : _underlyingState;
            ApplyVisualState(targetState);
        }
    }

    private void OnPettingWindowExpired(object? sender, EventArgs e)
    {
        _pettingWindowTimer.Stop();
        _pettingStrokeCount = 0;
        _lastPettingStrokeUtc = null;
    }

    private void OnPettingCooldownExpired(object? sender, EventArgs e)
    {
        _pettingCooldownTimer.Stop();
        if (_activeOverlay == MascotInteractionOverlay.Petting)
        {
            EndInteractionOverlay(immediate: false);
        }
    }

    private void OnIrritationCooldownExpired(object? sender, EventArgs e)
    {
        _irritationCooldownTimer.Stop();
        _recentClickTimestamps.Clear();
        if (_activeOverlay == MascotInteractionOverlay.Irritated)
        {
            EndInteractionOverlay(immediate: false);
        }
    }

    private void ResetInteractionCounters()
    {
        _isPointerInsideMascot = false;
        _pettingStrokeCount = 0;
        _lastPettingStrokeUtc = null;
        _recentClickTimestamps.Clear();
        _pettingWindowTimer.Stop();
        _pettingCooldownTimer.Stop();
        _irritationCooldownTimer.Stop();
        _dragReactionTimer.Stop();
        _clipboardReactionTimer.Stop();
        _activeDragKind = DragContentKind.Unsupported;
        _activeClipboardCategory = ClipboardContentCategory.None;
    }

    private void ActivatePettingStage(int stage)
    {
        if (_activeOverlay >= MascotInteractionOverlay.DragAndDrop || _isSleeping || IsCriticalSystemState) return;

        if (_activeOverlay == MascotInteractionOverlay.Clipboard)
        {
            _clipboardReactionTimer.Stop();
            _activeClipboardCategory = ClipboardContentCategory.None;
        }

        _activeOverlay = MascotInteractionOverlay.Petting;
        _pettingStage = stage;
        _irritationStage = 0;

        _blinkTimer.Stop();
        _glanceTimer.Stop();

        _pettingCooldownTimer.Stop();
        _pettingCooldownTimer.Interval = InteractionConfig.PettingCooldown;
        _pettingCooldownTimer.Start();

        ApplyPettingVisuals(stage);
    }

    private void ActivateIrritationStage(int stage)
    {
        if (_isSleeping || IsCriticalSystemState) return;

        // Click irritation takes priority over DragAndDrop, Petting, and Clipboard
        if (_activeOverlay == MascotInteractionOverlay.Petting ||
            _activeOverlay == MascotInteractionOverlay.DragAndDrop ||
            _activeOverlay == MascotInteractionOverlay.Clipboard)
        {
            _pettingCooldownTimer.Stop();
            _pettingWindowTimer.Stop();
            _dragReactionTimer.Stop();
            _clipboardReactionTimer.Stop();
            _pettingStrokeCount = 0;
            _lastPettingStrokeUtc = null;
            _pettingStage = 0;
            _activeDragKind = DragContentKind.Unsupported;
            _activeClipboardCategory = ClipboardContentCategory.None;
        }

        _activeOverlay = MascotInteractionOverlay.Irritated;
        _irritationStage = stage;

        _blinkTimer.Stop();
        _glanceTimer.Stop();

        _irritationCooldownTimer.Stop();
        _irritationCooldownTimer.Interval = InteractionConfig.IrritationCooldown;
        _irritationCooldownTimer.Start();

        ApplyIrritationVisuals(stage);
    }

    private void ApplyPettingVisuals(int stage)
    {
        StopOverlayAnimations();
        HideBaseEyesForOverlay();
        HideIrritationOverlays(immediate: true);

        var easeOut = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        // Happy crescent eyes
        double eyeOpacity = stage == 1 ? 0.90 : 1.0;
        double eyeScale = stage switch { 1 => 0.94, 2 => 1.0, _ => 1.10 };
        double glowBlur = stage switch { 1 => 13.0, 2 => 15.0, _ => 17.0 };

        if (LeftHappyEye != null && RightHappyEye != null)
        {
            AddOverlayAnimation(sb, LeftHappyEye, OpacityProperty, new DoubleAnimation(eyeOpacity, TimeSpan.FromMilliseconds(160)) { EasingFunction = easeOut });
            AddOverlayAnimation(sb, RightHappyEye, OpacityProperty, new DoubleAnimation(eyeOpacity, TimeSpan.FromMilliseconds(160)) { EasingFunction = easeOut });
        }
        if (LeftHappyEyeScale != null && RightHappyEyeScale != null)
        {
            AddOverlayAnimation(sb, LeftHappyEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(eyeScale, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeOut });
            AddOverlayAnimation(sb, LeftHappyEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(eyeScale, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeOut });
            AddOverlayAnimation(sb, RightHappyEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(eyeScale, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeOut });
            AddOverlayAnimation(sb, RightHappyEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(eyeScale, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeOut });
        }
        if (LeftHappyGlow != null && RightHappyGlow != null)
        {
            var glowColor = stage >= 2
                ? (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FDE68A")
                : (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F9A8D4");
            AddOverlayAnimation(sb, LeftHappyGlow, System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(glowBlur, TimeSpan.FromMilliseconds(180)));
            AddOverlayAnimation(sb, RightHappyGlow, System.Windows.Media.Effects.DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(glowBlur, TimeSpan.FromMilliseconds(180)));
            AddOverlayAnimation(sb, LeftHappyGlow, System.Windows.Media.Effects.DropShadowEffect.ColorProperty, new ColorAnimation(glowColor, TimeSpan.FromMilliseconds(180)));
            AddOverlayAnimation(sb, RightHappyGlow, System.Windows.Media.Effects.DropShadowEffect.ColorProperty, new ColorAnimation(glowColor, TimeSpan.FromMilliseconds(180)));
        }

        // Cheek blush (Stage 2+)
        double blushOpacity = stage >= 3 ? 0.85 : (stage == 2 ? 0.65 : 0.0);
        if (LeftBlush != null && RightBlush != null)
        {
            AddOverlayAnimation(sb, LeftBlush, OpacityProperty, new DoubleAnimation(blushOpacity, TimeSpan.FromMilliseconds(200)));
            AddOverlayAnimation(sb, RightBlush, OpacityProperty, new DoubleAnimation(blushOpacity, TimeSpan.FromMilliseconds(200)));
        }

        // Mouth expression: happy curve
        if (MouthPath != null)
        {
            // Immediately shut the surprised 'o' mouth into a satisfied closed smile after feeding
            MouthPath.Data = GeometryMouthIdle;
            MouthPath.Stroke = System.Windows.Media.Brushes.White;
        }
        if (LeftBlush != null && RightBlush != null)
        {
            AddOverlayAnimation(sb, LeftBlush, OpacityProperty, new DoubleAnimation(0.55, TimeSpan.FromMilliseconds(220)));
            AddOverlayAnimation(sb, RightBlush, OpacityProperty, new DoubleAnimation(0.55, TimeSpan.FromMilliseconds(220)));
        }

        // Motion per stage (all on MascotContainer overlay transforms)
        if (stage == 1 && MascotOverlayTranslate != null)
        {
            var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-2.5, KeyTime.FromPercent(0.45), easeOut));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), easeOut));
            AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, bounce);
        }
        else if (stage == 2 && MascotOverlayTranslate != null && MascotOverlayScale != null)
        {
            var sine = new SineEase { EasingMode = EasingMode.EaseInOut };
            AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0.0, -2.0, TimeSpan.FromMilliseconds(320))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = sine
            });
            AddOverlayAnimation(sb, MascotOverlayScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.93, TimeSpan.FromMilliseconds(320))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = sine
            });
        }
        else if (stage >= 3 && MascotOverlayTranslate != null && MascotOverlayRotate != null)
        {
            var sine = new SineEase { EasingMode = EasingMode.EaseInOut };
            AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0.0, -2.5, TimeSpan.FromMilliseconds(260))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = sine
            });
            AddOverlayAnimation(sb, MascotOverlayRotate, System.Windows.Media.RotateTransform.AngleProperty, new DoubleAnimation(-4.0, 4.0, TimeSpan.FromMilliseconds(280))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = sine
            });

            if (PetSparkle1 != null && PetSparkle2 != null && PetSparkle1Scale != null && PetSparkle2Scale != null)
            {
                AddOverlayAnimation(sb, PetSparkle1, OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(350)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                AddOverlayAnimation(sb, PetSparkle2, OpacityProperty, new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(350)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                AddOverlayAnimation(sb, PetSparkle1Scale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, 1.05, TimeSpan.FromMilliseconds(350)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                AddOverlayAnimation(sb, PetSparkle1Scale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, 1.05, TimeSpan.FromMilliseconds(350)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                AddOverlayAnimation(sb, PetSparkle2Scale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, 0.6, TimeSpan.FromMilliseconds(350)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
                AddOverlayAnimation(sb, PetSparkle2Scale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, 0.6, TimeSpan.FromMilliseconds(350)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            }
        }

        _activeOverlayStoryboard = sb;
        sb.Begin(this, true);
    }

    private void ApplyIrritationVisuals(int stage)
    {
        StopOverlayAnimations();
        HidePettingOverlays(immediate: true);

        var easeOut = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        if (stage == 1)
        {
            // Mild irritation / suspicious: slightly narrowed normal eyes + subtle downward angle
            if (LeftWorkingEye != null) LeftWorkingEye.Opacity = 0.0;
            if (RightWorkingEye != null) RightWorkingEye.Opacity = 0.0;
            if (LeftSmilingEye != null) LeftSmilingEye.Opacity = 0.0;
            if (RightSmilingEye != null) RightSmilingEye.Opacity = 0.0;
            if (LeftClosedEye != null) LeftClosedEye.Opacity = 0.0;
            if (RightClosedEye != null) RightClosedEye.Opacity = 0.0;
            if (LeftAngryEye != null) LeftAngryEye.Opacity = 0.0;
            if (RightAngryEye != null) RightAngryEye.Opacity = 0.0;

            if (LeftEyePill != null && RightEyePill != null)
            {
                AddOverlayAnimation(sb, LeftEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
                AddOverlayAnimation(sb, RightEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
            }
            if (LeftEyeScale != null && RightEyeScale != null)
            {
                AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.68, TimeSpan.FromMilliseconds(140)) { EasingFunction = easeOut });
                AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.68, TimeSpan.FromMilliseconds(140)) { EasingFunction = easeOut });
            }
            if (MascotOverlayTranslate != null && MascotOverlayRotate != null)
            {
                AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
                AddOverlayAnimation(sb, MascotOverlayRotate, System.Windows.Media.RotateTransform.AngleProperty, new DoubleAnimation(-2.5, TimeSpan.FromMilliseconds(140)));
            }
            if (MouthPath != null)
            {
                MouthPath.Data = GeometryMouthWorking;
                MouthPath.Stroke = System.Windows.Media.Brushes.White;
            }
        }
        else
        {
            // Annoyed (stage 2) & Extremely Irritated (stage 3): angry eye paths
            HideBaseEyesForOverlay();
            if (LeftEyeScale != null && RightEyeScale != null)
            {
                LeftEyeScale.ScaleY = 1.0;
                RightEyeScale.ScaleY = 1.0;
            }

            var angryColor = stage >= 3
                ? (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444")
                : (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FCA5A5");

            if (LeftAngryEye != null && RightAngryEye != null)
            {
                LeftAngryEye.Fill = new System.Windows.Media.SolidColorBrush(angryColor);
                RightAngryEye.Fill = new System.Windows.Media.SolidColorBrush(angryColor);
                AddOverlayAnimation(sb, LeftAngryEye, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
                AddOverlayAnimation(sb, RightAngryEye, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
            }
            if (LeftAngryEyeScale != null && RightAngryEyeScale != null)
            {
                double squintY = stage >= 3 ? 0.78 : 0.88;
                AddOverlayAnimation(sb, LeftAngryEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(squintY, TimeSpan.FromMilliseconds(140)));
                AddOverlayAnimation(sb, RightAngryEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(squintY, TimeSpan.FromMilliseconds(140)));
            }

            if (stage == 2 && MascotOverlayTranslate != null)
            {
                var shift = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
                shift.KeyFrames.Add(new EasingDoubleKeyFrame(-2.0, KeyTime.FromPercent(0.35), easeOut));
                shift.KeyFrames.Add(new EasingDoubleKeyFrame(1.5, KeyTime.FromPercent(0.75), easeOut));
                shift.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), easeOut));
                AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.XProperty, shift);
                if (MouthPath != null)
                {
                    MouthPath.Data = GeometryMouthError;
                    MouthPath.Stroke = BrushAttentionBorder;
                }
            }
            else if (stage >= 3 && MascotOverlayTranslate != null)
            {
                var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(-3.5, KeyTime.FromPercent(0.15)));
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(3.5, KeyTime.FromPercent(0.35)));
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(-2.5, KeyTime.FromPercent(0.55)));
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(2.5, KeyTime.FromPercent(0.75)));
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));
                AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.XProperty, shake);

                if (IrritationPuff != null && IrritationPuffScale != null && IrritationPuffTranslate != null)
                {
                    var puffOpacity = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(520) };
                    puffOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.2)));
                    puffOpacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));
                    AddOverlayAnimation(sb, IrritationPuff, OpacityProperty, puffOpacity);
                    AddOverlayAnimation(sb, IrritationPuffTranslate, System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0.0, -4.0, TimeSpan.FromMilliseconds(520)));
                    AddOverlayAnimation(sb, IrritationPuffScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0.7, 1.15, TimeSpan.FromMilliseconds(520)));
                    AddOverlayAnimation(sb, IrritationPuffScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.7, 1.15, TimeSpan.FromMilliseconds(520)));
                }

                if (MouthPath != null)
                {
                    MouthPath.Data = GeometryMouthAttention;
                    MouthPath.Stroke = BrushAttentionBorder;
                }
            }
        }

        _activeOverlayStoryboard = sb;
        sb.Begin(this, true);
    }

    private void ClearInteractionOverlay(bool immediate)
    {
        _activeOverlay = MascotInteractionOverlay.None;
        _pettingStage = 0;
        _irritationStage = 0;
        _isShowingDropSuccess = false;
        _activeDragKind = DragContentKind.Unsupported;
        _activeClipboardCategory = ClipboardContentCategory.None;

        StopOverlayAnimations();
        HidePettingOverlays(immediate);
        HideIrritationOverlays(immediate);

        if (immediate)
        {
            if (MascotOverlayScale != null) { MascotOverlayScale.ScaleX = 1.0; MascotOverlayScale.ScaleY = 1.0; }
            if (MascotOverlayRotate != null) { MascotOverlayRotate.Angle = 0.0; }
            if (MascotOverlayTranslate != null) { MascotOverlayTranslate.X = 0.0; MascotOverlayTranslate.Y = 0.0; }
            if (LeftEyeScale != null) { LeftEyeScale.ScaleX = 1.0; LeftEyeScale.ScaleY = 1.0; }
            if (RightEyeScale != null) { RightEyeScale.ScaleX = 1.0; RightEyeScale.ScaleY = 1.0; }
            if (LeftPupilScale != null) { LeftPupilScale.ScaleX = 1.0; LeftPupilScale.ScaleY = 1.0; }
            if (RightPupilScale != null) { RightPupilScale.ScaleX = 1.0; RightPupilScale.ScaleY = 1.0; }
            if (MouthTransform != null) { MouthTransform.Y = 0.0; }
        }
        else
        {
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(220);
            MascotOverlayScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            MascotOverlayScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            MascotOverlayRotate?.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
            MascotOverlayTranslate?.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
            MascotOverlayTranslate?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
            LeftEyeScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            LeftEyeScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            RightEyeScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            RightEyeScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            LeftPupilScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            LeftPupilScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            RightPupilScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            RightPupilScale?.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur) { EasingFunction = ease });
            MouthTransform?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0.0, dur) { EasingFunction = ease });
        }

        if (!_isSleeping && _underlyingState != Orbit.Models.AgentState.Working && !_isHoldingDoneState && !ShouldDisplayChargingEyes())
        {
            _blinkTimer.Start();
            if (!_isTrackingCursor)
            {
                _glanceTimer.Start();
            }
        }
    }

    private void StopOverlayAnimations()
    {
        if (_activeOverlayStoryboard != null)
        {
            _activeOverlayStoryboard.Stop(this);
            _activeOverlayStoryboard = null;
        }
    }

    private void HideBaseEyesForOverlay()
    {
        if (LeftEyePill != null) { LeftEyePill.BeginAnimation(OpacityProperty, null); LeftEyePill.Opacity = 0.0; }
        if (RightEyePill != null) { RightEyePill.BeginAnimation(OpacityProperty, null); RightEyePill.Opacity = 0.0; }
        if (LeftWorkingEye != null) { LeftWorkingEye.BeginAnimation(OpacityProperty, null); LeftWorkingEye.Opacity = 0.0; }
        if (RightWorkingEye != null) { RightWorkingEye.BeginAnimation(OpacityProperty, null); RightWorkingEye.Opacity = 0.0; }
        if (LeftSmilingEye != null) { LeftSmilingEye.BeginAnimation(OpacityProperty, null); LeftSmilingEye.Opacity = 0.0; }
        if (RightSmilingEye != null) { RightSmilingEye.BeginAnimation(OpacityProperty, null); RightSmilingEye.Opacity = 0.0; }
        if (LeftClosedEye != null) { LeftClosedEye.BeginAnimation(OpacityProperty, null); LeftClosedEye.Opacity = 0.0; }
        if (RightClosedEye != null) { RightClosedEye.BeginAnimation(OpacityProperty, null); RightClosedEye.Opacity = 0.0; }
        if (LeftChargingEye != null) { LeftChargingEye.BeginAnimation(OpacityProperty, null); LeftChargingEye.Opacity = 0.0; }
        if (RightChargingEye != null) { RightChargingEye.BeginAnimation(OpacityProperty, null); RightChargingEye.Opacity = 0.0; }
        if (_activeOverlay != MascotInteractionOverlay.None && SystemFeedbackContainer != null)
        {
            SystemFeedbackContainer.BeginAnimation(OpacityProperty, null);
            SystemFeedbackContainer.Opacity = 0.0;
            SystemFeedbackContainer.Visibility = Visibility.Collapsed;
        }
    }

    private void HidePettingOverlays(bool immediate)
    {
        var dur = TimeSpan.FromMilliseconds(200);
        SetElementOpacity(LeftHappyEye, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(RightHappyEye, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(LeftBlush, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(RightBlush, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(PetSparkle1, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(PetSparkle2, 0.0, immediate ? TimeSpan.Zero : dur);
    }

    private void HideIrritationOverlays(bool immediate)
    {
        var dur = TimeSpan.FromMilliseconds(200);
        SetElementOpacity(LeftAngryEye, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(RightAngryEye, 0.0, immediate ? TimeSpan.Zero : dur);
        SetElementOpacity(IrritationPuff, 0.0, immediate ? TimeSpan.Zero : dur);
    }

    private static void SetElementOpacity(UIElement? element, double targetOpacity, TimeSpan duration)
    {
        if (element == null) return;
        element.BeginAnimation(OpacityProperty, null);
        if (duration <= TimeSpan.Zero)
        {
            element.Opacity = targetOpacity;
        }
        else
        {
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, duration));
        }
    }

    private static void AddOverlayAnimation(Storyboard sb, DependencyObject target, DependencyProperty property, AnimationTimeline animation)
    {
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, new PropertyPath(property));
        sb.Children.Add(animation);
    }

    #endregion

    #region Drag-and-Drop & Clipboard Curiosity Overlays

    /// <summary>
    /// Activates the drag anticipation (or confused unsupported) expression when a drag enters Orbit.
    /// </summary>
    public void HandleDragEnter(DragContentKind kind)
    {
        if (_isSleeping || IsCriticalSystemState || _activeOverlay > MascotInteractionOverlay.DragAndDrop)
        {
            return;
        }

        if (_activeOverlay == MascotInteractionOverlay.Petting || _activeOverlay == MascotInteractionOverlay.Clipboard)
        {
            _pettingCooldownTimer.Stop();
            _pettingWindowTimer.Stop();
            _clipboardReactionTimer.Stop();
            _pettingStrokeCount = 0;
            _pettingStage = 0;
            _activeClipboardCategory = ClipboardContentCategory.None;
        }

        _dragReactionTimer.Stop();
        _isShowingDropSuccess = false;
        _activeOverlay = MascotInteractionOverlay.DragAndDrop;
        _activeDragKind = kind;
        _blinkTimer.Stop();
        _glanceTimer.Stop();

        if (kind == DragContentKind.Unsupported)
        {
            ApplyDragConfusedVisuals();
        }
        else
        {
            ApplyDragAnticipationVisuals();
        }
    }

    /// <summary>
    /// Smoothly tracks the dragged pointer within the mascot boundaries.
    /// </summary>
    public void HandleDragOver(Point cursorRelativeToMascot, bool isSupported)
    {
        if (_isSleeping || IsCriticalSystemState || _activeOverlay > MascotInteractionOverlay.DragAndDrop)
        {
            return;
        }

        if (_activeOverlay != MascotInteractionOverlay.DragAndDrop)
        {
            HandleDragEnter(isSupported ? DragContentKind.File : DragContentKind.Unsupported);
        }

        if (!isSupported) return;

        var (leftX, leftY) = CalculatePupilOffset(cursorRelativeToMascot.X - 11.0, cursorRelativeToMascot.Y - 13.0);
        var (rightX, rightY) = CalculatePupilOffset(cursorRelativeToMascot.X - 43.0, cursorRelativeToMascot.Y - 13.0);
        var (leftEyeballX, leftEyeballY) = CalculateEyeballOffset(cursorRelativeToMascot.X - 11.0, cursorRelativeToMascot.Y - 13.0);
        var (rightEyeballX, rightEyeballY) = CalculateEyeballOffset(cursorRelativeToMascot.X - 43.0, cursorRelativeToMascot.Y - 13.0);

        AnimatePupilsIndividual(leftX, leftY, rightX, rightY,
            leftEyeballX, leftEyeballY, rightEyeballX, rightEyeballY,
            TimeSpan.FromMilliseconds(35));
    }

    /// <summary>
    /// Handles drag leave or cancellation with a brief confused expression before restoring state.
    /// </summary>
    public void HandleDragLeaveOrCancel()
    {
        if (_isShowingDropSuccess || _activeOverlay != MascotInteractionOverlay.DragAndDrop || _isSleeping || IsCriticalSystemState)
        {
            return;
        }

        ApplyDragConfusedVisuals();
        _dragReactionTimer.Stop();
        _dragReactionTimer.Interval = InteractionConfig.DragCancelReactionDuration;
        _dragReactionTimer.Start();
    }

    /// <summary>
    /// Handles a drop event: swallow + happy crescent reaction for supported content, or confused reaction for unsupported content.
    /// </summary>
    public void HandleDrop(bool isSupported)
    {
        if (_isSleeping || IsCriticalSystemState || _activeOverlay > MascotInteractionOverlay.DragAndDrop)
        {
            return;
        }

        if (_activeOverlay == MascotInteractionOverlay.Petting || _activeOverlay == MascotInteractionOverlay.Clipboard)
        {
            _pettingCooldownTimer.Stop();
            _pettingWindowTimer.Stop();
            _clipboardReactionTimer.Stop();
            _pettingStrokeCount = 0;
            _pettingStage = 0;
            _activeClipboardCategory = ClipboardContentCategory.None;
        }

        _activeOverlay = MascotInteractionOverlay.DragAndDrop;
        _blinkTimer.Stop();
        _glanceTimer.Stop();

        if (isSupported)
        {
            _isShowingDropSuccess = true;
            ApplyDragDropSuccessVisuals();
            _dragReactionTimer.Stop();
            _dragReactionTimer.Interval = InteractionConfig.DragDropReactionDuration;
            _dragReactionTimer.Start();
        }
        else
        {
            _isShowingDropSuccess = false;
            _activeDragKind = DragContentKind.Unsupported;
            ApplyDragConfusedVisuals();
            _dragReactionTimer.Stop();
            _dragReactionTimer.Interval = InteractionConfig.DragCancelReactionDuration;
            _dragReactionTimer.Start();
        }
    }

    /// <summary>
    /// Triggers a brief, throttled curiosity reaction to clipboard metadata changes (never stores or logs clipboard content).
    /// </summary>
    public bool HandleClipboardReaction(ClipboardContentCategory category, uint? sequenceNumber = null, DateTime? utcNow = null)
    {
        if (category == ClipboardContentCategory.None ||
            _isSleeping ||
            IsCriticalSystemState ||
            _activeOverlay > MascotInteractionOverlay.Clipboard)
        {
            return false;
        }

        if (sequenceNumber.HasValue && _lastClipboardSequenceNumber == sequenceNumber.Value)
        {
            return false;
        }

        var now = utcNow ?? DateTime.UtcNow;
        if (_lastClipboardReactionUtc.HasValue &&
            (now - _lastClipboardReactionUtc.Value) < InteractionConfig.ClipboardReactionThrottle)
        {
            return false;
        }

        if (sequenceNumber.HasValue)
        {
            _lastClipboardSequenceNumber = sequenceNumber.Value;
        }
        _lastClipboardReactionUtc = now;

        _activeOverlay = MascotInteractionOverlay.Clipboard;
        _activeClipboardCategory = category;
        _blinkTimer.Stop();
        _glanceTimer.Stop();

        ApplyClipboardVisuals(category);

        _clipboardReactionTimer.Stop();
        _clipboardReactionTimer.Interval = InteractionConfig.ClipboardReactionDuration;
        _clipboardReactionTimer.Start();
        return true;
    }

    private void OnDragReactionTimerExpired(object? sender, EventArgs e)
    {
        _dragReactionTimer.Stop();
        if (_activeOverlay == MascotInteractionOverlay.DragAndDrop)
        {
            EndInteractionOverlay(immediate: false);
        }
    }

    private void OnClipboardReactionTimerExpired(object? sender, EventArgs e)
    {
        _clipboardReactionTimer.Stop();
        if (_activeOverlay == MascotInteractionOverlay.Clipboard)
        {
            EndInteractionOverlay(immediate: false);
        }
    }

    private void ApplyDragAnticipationVisuals()
    {
        StopOverlayAnimations();
        HidePettingOverlays(immediate: true);
        HideIrritationOverlays(immediate: true);

        if (LeftWorkingEye != null) LeftWorkingEye.Opacity = 0.0;
        if (RightWorkingEye != null) RightWorkingEye.Opacity = 0.0;
        if (LeftSmilingEye != null) LeftSmilingEye.Opacity = 0.0;
        if (RightSmilingEye != null) RightSmilingEye.Opacity = 0.0;
        if (LeftClosedEye != null) LeftClosedEye.Opacity = 0.0;
        if (RightClosedEye != null) RightClosedEye.Opacity = 0.0;

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        if (LeftEyePill != null && RightEyePill != null)
        {
            AddOverlayAnimation(sb, LeftEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
            AddOverlayAnimation(sb, RightEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
        }
        if (LeftEyeScale != null && RightEyeScale != null)
        {
            AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.12, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.14, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.12, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.14, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        }
        if (LeftPupilScale != null && RightPupilScale != null)
        {
            AddOverlayAnimation(sb, LeftPupilScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.18, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, LeftPupilScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.18, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, RightPupilScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.18, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, RightPupilScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.18, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        }
        if (MascotOverlayTranslate != null)
        {
            var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(280) };
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-2.5, KeyTime.FromPercent(0.45), ease));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), ease));
            AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, bounce);
        }
        if (MouthPath != null)
        {
            MouthPath.Data = GeometryMouthSurprised;
            MouthPath.Stroke = System.Windows.Media.Brushes.White;
        }

        _activeOverlayStoryboard = sb;
        sb.Begin(this, true);
    }

    private void ApplyDragDropSuccessVisuals()
    {
        StopOverlayAnimations();
        HideBaseEyesForOverlay();
        HideIrritationOverlays(immediate: true);

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        // Brief close -> happy crescent eyes + swallow mouth dip + sparkle
        // (Each eye/sparkle must have its own AnimationTimeline instance in WPF Storyboards.)
        if (LeftClosedEye != null && RightClosedEye != null)
        {
            var leftClosedPulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
            leftClosedPulse.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.2)));
            leftClosedPulse.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));

            var rightClosedPulse = leftClosedPulse.Clone();

            AddOverlayAnimation(sb, LeftClosedEye, OpacityProperty, leftClosedPulse);
            AddOverlayAnimation(sb, RightClosedEye, OpacityProperty, rightClosedPulse);
        }
        if (LeftHappyEye != null && RightHappyEye != null)
        {
            var leftHappyIn = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(360) };
            leftHappyIn.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.35)));
            leftHappyIn.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1.0), ease));

            var rightHappyIn = leftHappyIn.Clone();

            AddOverlayAnimation(sb, LeftHappyEye, OpacityProperty, leftHappyIn);
            AddOverlayAnimation(sb, RightHappyEye, OpacityProperty, rightHappyIn);
        }
        if (MouthPath != null)
        {
            // Immediately shut the surprised 'o' mouth into a satisfied closed smile after feeding
            MouthPath.Data = GeometryMouthIdle;
            MouthPath.Stroke = System.Windows.Media.Brushes.White;
        }
        if (LeftBlush != null && RightBlush != null)
        {
            AddOverlayAnimation(sb, LeftBlush, OpacityProperty, new DoubleAnimation(0.55, TimeSpan.FromMilliseconds(220)));
            AddOverlayAnimation(sb, RightBlush, OpacityProperty, new DoubleAnimation(0.55, TimeSpan.FromMilliseconds(220)));
        }
        if (MouthTransform != null)
        {
            var swallow = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(340) };
            swallow.KeyFrames.Add(new EasingDoubleKeyFrame(2.5, KeyTime.FromPercent(0.35), ease));
            swallow.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), ease));
            AddOverlayAnimation(sb, MouthTransform, System.Windows.Media.TranslateTransform.YProperty, swallow);
        }
        if (MascotOverlayTranslate != null)
        {
            var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(360) };
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(1.2, KeyTime.FromPercent(0.3), ease));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-2.0, KeyTime.FromPercent(0.65), ease));
            bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), ease));
            AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, bounce);
        }
        if (PetSparkle1 != null && PetSparkle2 != null)
        {
            var sparkle1 = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(550) };
            sparkle1.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.25)));
            sparkle1.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.55)));
            sparkle1.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));

            var sparkle2 = sparkle1.Clone();

            AddOverlayAnimation(sb, PetSparkle1, OpacityProperty, sparkle1);
            AddOverlayAnimation(sb, PetSparkle2, OpacityProperty, sparkle2);
        }

        _activeOverlayStoryboard = sb;
        sb.Begin(this, true);
    }

    private void ApplyDragConfusedVisuals()
    {
        StopOverlayAnimations();
        HidePettingOverlays(immediate: true);
        HideIrritationOverlays(immediate: true);

        if (LeftWorkingEye != null) LeftWorkingEye.Opacity = 0.0;
        if (RightWorkingEye != null) RightWorkingEye.Opacity = 0.0;
        if (LeftSmilingEye != null) LeftSmilingEye.Opacity = 0.0;
        if (RightSmilingEye != null) RightSmilingEye.Opacity = 0.0;
        if (LeftClosedEye != null) LeftClosedEye.Opacity = 0.0;
        if (RightClosedEye != null) RightClosedEye.Opacity = 0.0;

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        if (LeftEyePill != null && RightEyePill != null)
        {
            AddOverlayAnimation(sb, LeftEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(100)));
            AddOverlayAnimation(sb, RightEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(100)));
        }
        if (LeftEyeScale != null && RightEyeScale != null)
        {
            AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.04, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        }
        if (MascotOverlayRotate != null)
        {
            AddOverlayAnimation(sb, MascotOverlayRotate, System.Windows.Media.RotateTransform.AngleProperty, new DoubleAnimation(4.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        }
        if (MouthPath != null)
        {
            MouthPath.Data = GeometryMouthWorking;
            MouthPath.Stroke = System.Windows.Media.Brushes.White;
        }

        AnimatePupilsIndividual(-2.2, -0.4, -2.2, -0.4, -0.8, -0.2, -0.8, -0.2, TimeSpan.FromMilliseconds(140));

        _activeOverlayStoryboard = sb;
        sb.Begin(this, true);
    }

    private void ApplyClipboardVisuals(ClipboardContentCategory category)
    {
        StopOverlayAnimations();
        HidePettingOverlays(immediate: true);
        HideIrritationOverlays(immediate: true);

        if (LeftWorkingEye != null) LeftWorkingEye.Opacity = 0.0;
        if (RightWorkingEye != null) RightWorkingEye.Opacity = 0.0;
        if (LeftSmilingEye != null) LeftSmilingEye.Opacity = 0.0;
        if (RightSmilingEye != null) RightSmilingEye.Opacity = 0.0;
        if (LeftClosedEye != null) LeftClosedEye.Opacity = 0.0;
        if (RightClosedEye != null) RightClosedEye.Opacity = 0.0;

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        if (LeftEyePill != null && RightEyePill != null)
        {
            AddOverlayAnimation(sb, LeftEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(100)));
            AddOverlayAnimation(sb, RightEyePill, OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(100)));
        }

        switch (category)
        {
            case ClipboardContentCategory.SmallText:
            case ClipboardContentCategory.File:
                AnimatePupilsIndividual(2.2, 0.2, 2.2, 0.2, 0.8, 0.1, 0.8, 0.1, TimeSpan.FromMilliseconds(140));
                break;

            case ClipboardContentCategory.LargeText:
                if (LeftEyeScale != null && RightEyeScale != null)
                {
                    AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                    AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.10, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                    AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                    AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.10, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                }
                if (MascotOverlayTranslate != null)
                {
                    var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
                    bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-1.8, KeyTime.FromPercent(0.45), ease));
                    bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0), ease));
                    AddOverlayAnimation(sb, MascotOverlayTranslate, System.Windows.Media.TranslateTransform.YProperty, bounce);
                }
                if (MouthPath != null)
                {
                    MouthPath.Data = GeometryMouthSurprised;
                }
                break;

            case ClipboardContentCategory.Url:
                AnimatePupilsIndividual(-2.4, -0.5, -2.4, -0.5, -0.8, -0.2, -0.8, -0.2, TimeSpan.FromMilliseconds(140));
                if (MascotOverlayRotate != null)
                {
                    AddOverlayAnimation(sb, MascotOverlayRotate, System.Windows.Media.RotateTransform.AngleProperty, new DoubleAnimation(3.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
                }
                break;

            case ClipboardContentCategory.Image:
                if (LeftEyeScale != null && RightEyeScale != null)
                {
                    AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                    AddOverlayAnimation(sb, LeftEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.10, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                    AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                    AddOverlayAnimation(sb, RightEyeScale, System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(1.10, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
                }
                if (PetSparkle1 != null)
                {
                    var sparkle = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(450) };
                    sparkle.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.4)));
                    sparkle.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));
                    AddOverlayAnimation(sb, PetSparkle1, OpacityProperty, sparkle);
                }
                if (MouthPath != null)
                {
                    MouthPath.Data = GeometryMouthCompleted;
                }
                break;
        }

        _activeOverlayStoryboard = sb;
        sb.Begin(this, true);
    }

    #endregion
}
