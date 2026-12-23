using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Integrations.Desktop;
using Orbit.Models;
using Orbit.Platform.Windows;
using Orbit.Services;
using Orbit.Services.AiObserver;
using Orbit.Services.Commands;
using Orbit.Services.DevWorkspace;
using Orbit.Services.FileDock;
using Orbit.Services.Hubs;
using Orbit.Services.Notes;
using Orbit.Services.SystemControls;
using Orbit.Services.SystemMonitor;
using Orbit.Services.Voice;
using Orbit.Services.Ai;
using DragEventArgs = System.Windows.DragEventArgs;
using DragDropEffects = System.Windows.DragDropEffects;
using DataObject = System.Windows.DataObject;
using DataFormats = System.Windows.DataFormats;
using Border = System.Windows.Controls.Border;
using Brushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;

namespace Orbit;

public enum AnnotationToolMode
{
    Cursor,
    Pen,
    Eraser
}

/// <summary>
/// Main floating companion window for ORBIT 2.0.
/// Anchored top-centre on primary monitor with clean two-stage expansion and focus collapse.
/// Dragging has been completely removed for maximum stability.
/// </summary>
public partial class MainWindow : Window
{
    private const string LogCategory = "MAIN_WINDOW";

    // Standard dimensions (DIPs)
    public const double CollapsedWidth = 160.0;
    public const double CollapsedHeight = 38.0;
    public const double QuickActionsWidth = 200.0;
    public const double QuickActionsHeight = 96.0;
    public const double VoiceModeWidth = 200.0;
    public const double VoiceModeHeight = 72.0;
    public const double AnnotationToolbarWidth = 420.0;
    public const double AnnotationToolbarHeight = 46.0;
    public const double TuckedToolbarWidth = 72.0;
    public const double FileDockWidth = 320.0;
    public const double FileDockHeight = 175.0;
    public const double HoverActivationSeconds = 2.0;
    public const double CollapseDelayMilliseconds = 4500.0;
    public const double ExpandedWidth = 480.0;
    public const double ExpandedHeight = 168.0;
    public const double NotesWidth = 500.0;
    public const double NotesHeight = 280.0;
    public const double AiModeWidth = 720.0;
    public const double AiModeHeight = 460.0;
    public const double MobileModeWidth = 740.0;
    public const double MobileModeHeight = 415.0;
    public const double TopMargin = 0.0;

    private readonly IMonitorService _monitorService;
    private readonly ISettingsService _settingsService;
    private readonly IWindowsOverlayService _overlayService;
    private readonly IWindowPositionService _positionService;
    private readonly IWindowLifecycleService _lifecycleService;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly IWindowManager _windowManager;
    private readonly ISystemControlsService? _systemControlsService;
    private readonly IDevWorkspaceService? _devWorkspaceService;
    private readonly IAgentStateManager? _agentStateManager;
    private readonly IOrbitAttentionManager? _attentionManager;
    private readonly ISocialHubService? _socialHubService;
    private readonly IWorkHubService? _workHubService;
    private readonly INotesService? _notesService;
    private readonly ISystemMonitorService? _systemMonitorService;
    private readonly IBatteryMonitorService? _batteryMonitorService;
    private readonly IFileDockService _fileDockService;
    private readonly IVoiceSessionManager _voiceSessionManager;
    private readonly VoiceConversationCoordinator? _voiceConversationCoordinator;
    private readonly ICommandParser? _commandParser;
    private readonly IVoiceCommandExecutor? _commandExecutor;
    private readonly IAiAssistantService? _aiAssistantService;
    private readonly IOllamaServerManager? _ollamaServerManager;
    private readonly Orbit.UI.Panels.MobileDeviceViewModel? _mobileDeviceViewModel;
    private readonly Orbit.Services.Mobile.IWindowsClipboardMonitorService? _windowsClipboardMonitor;
    private readonly Orbit.Services.DesktopInteraction.IDesktopVisualOverlayService? _desktopVisualOverlay;
    private readonly Orbit.Services.DesktopInteraction.IDesktopActionExecutor? _desktopActionExecutor;
    private readonly Orbit.Services.DesktopInteraction.IAiCursorOverlayService? _aiCursorOverlay;
    private bool _aiCursorHaltedByUserOrStop = false;
    private bool _lastDesktopExecutorWorking = false;
    private bool _clipboardReactionsEnabled = false;
    private bool _hasMascotClipboardListener = false;
    private DispatcherTimer? _fileDockAutoCollapseTimer;
    private bool _pendingPostFeedMascotReaction = false;
    public const double FileDockPostFeedCollapseDelaySeconds = 3.0;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    // AI Response Bubble & Generation state management
    public const double AiResponseBubbleWidth = 380.0;
    public const int AiAutoCollapseDelayMs = 5000;
    private bool _isAiGenerating = false;
    private bool _isAiResponseBubbleOpen = false;
    private bool _isClarificationActive = false;
    private bool _isAwaitingVoiceReply = false;
    private DispatcherTimer? _aiDismissTimer;
    private DispatcherTimer? _dialogTimeoutTimer;
    private DateTime _aiDismissTargetUtc;
    private int _aiDismissRemainingMs = AiAutoCollapseDelayMs;
    public bool IsAiGenerating => _isAiGenerating;
    public bool IsAiResponseBubbleOpen => _isAiResponseBubbleOpen;

    // Smooth Typewriter delivery for AI bubble text
    private readonly DispatcherTimer _typewriterTimer = new(DispatcherPriority.Render);
    private readonly Queue<char> _typewriterQueue = new();
    private bool _typewriterCompleted = false;

    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _foregroundWinEventHook = IntPtr.Zero;
    private NativeMethods.WinEventDelegate? _foregroundWinEventDelegate;
    private Orbit.Models.AgentState _currentAgentState = Orbit.Models.AgentState.Idle;
    private string _currentAgentMessage = string.Empty;

    // File Dock & Quick Actions state management
    private bool _isFileDockOpen = false;
    private bool _isFileDockTransitioning = false;
    private bool _isClosingToFileDockCollapsed = false;
    private bool _isVoiceModeActive = false;
    private bool _isAnnotationModeActive = false;
    private AnnotationToolMode _currentAnnotationTool = AnnotationToolMode.Cursor;
    private string _currentAnnotationColorHex = "#EF4444";
    private MediaColor _currentAnnotationColor = MediaColor.FromRgb(0xEF, 0x44, 0x44);
    private double _currentStrokeWidth = 3.5;
    private Orbit.UI.DesktopAnnotationOverlayWindow? _annotationOverlayWindow;
    public bool IsFileDockOpen => _isFileDockOpen;
    public bool IsVoiceModeActive => _isVoiceModeActive;
    public bool IsAnnotationModeActive => _isAnnotationModeActive;
    public AnnotationToolMode CurrentAnnotationTool => _currentAnnotationTool;
    public string CurrentAnnotationColorHex => _currentAnnotationColorHex;
    public MediaColor CurrentAnnotationColor => _currentAnnotationColor;
    public double CurrentStrokeWidth => _currentStrokeWidth;
    public Orbit.UI.DesktopAnnotationOverlayWindow? AnnotationOverlayWindow => _annotationOverlayWindow;
    public IFileDockService FileDockService => _fileDockService;
    public IVoiceSessionManager VoiceSessionManager => _voiceSessionManager;

    // Hover-based quick actions expansion state management
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private bool _isHovering = false;
    private bool _isQuickActionsOpen = false;
    private bool _isHoverExpanding = false;
    private bool _isHoverCollapsing = false;
    private bool _isTransitioningToFullExpand = false;

    // Layer 2 Charging Animation & Progress Border State
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMPOWERSTATUSCHANGE = 0x000A;
    private readonly DispatcherTimer _chargingCelebrationTimer;
    private bool _isChargingCelebrationActive = false;
    private bool _isChargingHoverActive = false;
    private bool _isChargingBorderVisible = false;
    private bool _isChargingPulseRunning = false;
    private bool _isLowBatteryBorderVisible = false;
    private double _chargingNotchPathLength = 152.0;
    private Orbit.UI.Effects.ChargingAtmosphereController? _chargingAtmosphereController;

    // Layer 3 Temporary System Feedback (Volume & Brightness)
    private readonly DispatcherTimer _systemFeedbackTimer;
    private bool _isSystemFeedbackBorderVisible = false;
    private bool _hasSystemVolumeBaseline = false;
    private int _lastSystemVolumePct = -1;
    private bool _lastSystemVolumeMuted = false;
    private bool _hasSystemBrightnessBaseline = false;
    private int _lastSystemBrightnessPct = -1;
    private bool _isBrightnessFeedbackSupported = false;

    // Proximity Attention (cursor snap within approach halo around collapsed notch)
    private readonly DispatcherTimer _proximityCursorTimer;
    private bool _isCursorInProximityHalo = false;
    private NativeMethods.POINT _lastProximityCursorPt = new(0, 0);
    private int _proximityIdleTicks = 0;
    private const int ProximityIdleThresholdTicks = 45; // ~2.5s at 55ms cadence

    private static readonly System.Windows.Media.SolidColorBrush BrushVolumeFeedbackTrack = CreateFrozenBrush("#55A855F7");
    private static readonly System.Windows.Media.SolidColorBrush BrushVolumeFeedbackProgress = CreateFrozenBrush("#E879F9");
    private static readonly System.Windows.Media.SolidColorBrush BrushBrightnessFeedbackTrack = CreateFrozenBrush("#55CA8A04");
    private static readonly System.Windows.Media.SolidColorBrush BrushBrightnessFeedbackProgress = CreateFrozenBrush("#FACC15");
    private static readonly System.Windows.Media.Color ColorVolumeFeedbackGlow = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E879F9");
    private static readonly System.Windows.Media.Color ColorBrightnessFeedbackGlow = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FACC15");

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(string hex)
    {
        var b = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static readonly DependencyProperty SystemFeedbackProgressProperty =
        DependencyProperty.Register(
            nameof(SystemFeedbackProgress),
            typeof(double),
            typeof(MainWindow),
            new PropertyMetadata(0.0, OnSystemFeedbackProgressPropertyChanged));

    public double SystemFeedbackProgress
    {
        get => (double)GetValue(SystemFeedbackProgressProperty);
        set => SetValue(SystemFeedbackProgressProperty, value);
    }

    private static void OnSystemFeedbackProgressPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MainWindow window)
        {
            window.ApplySystemFeedbackDashArray((double)e.NewValue);
        }
    }

    public static readonly DependencyProperty ChargingPulsePhaseProperty =
        DependencyProperty.Register(
            nameof(ChargingPulsePhase),
            typeof(double),
            typeof(MainWindow),
            new PropertyMetadata(0.0, OnChargingPulsePhasePropertyChanged));

    public double ChargingPulsePhase
    {
        get => (double)GetValue(ChargingPulsePhaseProperty);
        set => SetValue(ChargingPulsePhaseProperty, value);
    }

    private static void OnChargingPulsePhasePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MainWindow window)
        {
            window.ApplyChargingPulse((double)e.NewValue);
        }
    }

    public static readonly DependencyProperty ChargingProgressProperty =
        DependencyProperty.Register(
            nameof(ChargingProgress),
            typeof(double),
            typeof(MainWindow),
            new PropertyMetadata(0.0, OnChargingProgressPropertyChanged));

    public double ChargingProgress
    {
        get => (double)GetValue(ChargingProgressProperty);
        set => SetValue(ChargingProgressProperty, value);
    }

    private static void OnChargingProgressPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MainWindow window)
        {
            window.ApplyChargingBorderDashArray((double)e.NewValue);
        }
    }

    // Notch outline & shelf brushes for synchronized state transitions (Idle/Working = Purple, Completed = Emerald Green, Attention/Error = Red)
    private static readonly LinearGradientBrush BrushPurpleNotchOutline = CreatePurpleOutlineBrush();
    private static readonly LinearGradientBrush BrushPurpleNotchShelf = CreatePurpleShelfBrush();
    private static readonly LinearGradientBrush BrushGreenNotchOutline = CreateGreenOutlineBrush();
    private static readonly LinearGradientBrush BrushGreenNotchShelf = CreateGreenShelfBrush();
    private static readonly LinearGradientBrush BrushRedNotchOutline = CreateRedOutlineBrush();
    private static readonly LinearGradientBrush BrushRedNotchShelf = CreateRedShelfBrush();
    private static readonly LinearGradientBrush BrushToolbarOutline = CreateToolbarOutlineBrush();

    private static LinearGradientBrush CreatePurpleOutlineBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0xA8, 0x55, 0xF7), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0xA8, 0x55, 0xF7), 0.10));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x25, 0xA8, 0x55, 0xF7), 0.45));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x60, 0xA8, 0x55, 0xF7), 0.80));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x90, 0xC0, 0x84, 0xFC), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreatePurpleShelfBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0xA8, 0x55, 0xF7), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x15, 0xA8, 0x55, 0xF7), 0.25));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x32, 0xA8, 0x55, 0xF7), 0.65));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x4F, 0xC0, 0x84, 0xFC), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateGreenOutlineBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0x10, 0xB9, 0x81), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0x10, 0xB9, 0x81), 0.10));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x35, 0x10, 0xB9, 0x81), 0.45));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x80, 0x10, 0xB9, 0x81), 0.80));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xC0, 0x34, 0xD3, 0x99), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateGreenShelfBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0x10, 0xB9, 0x81), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x20, 0x10, 0xB9, 0x81), 0.25));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x55, 0x10, 0xB9, 0x81), 0.65));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x90, 0x34, 0xD3, 0x99), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateRedOutlineBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0xEF, 0x44, 0x44), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0xEF, 0x44, 0x44), 0.10));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x35, 0xEF, 0x44, 0x44), 0.45));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x75, 0xEF, 0x44, 0x44), 0.80));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xA5, 0xF8, 0x71, 0x71), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateRedShelfBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x00, 0xEF, 0x44, 0x44), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x20, 0xEF, 0x44, 0x44), 0.25));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x50, 0xEF, 0x44, 0x44), 0.65));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x85, 0xEF, 0x44, 0x44), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateToolbarOutlineBrush()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x18, 0x94, 0x8B, 0xB8), 0.0));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x28, 0x94, 0x8B, 0xB8), 0.15));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x42, 0x84, 0x7B, 0xA8), 0.50));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x58, 0x75, 0x6D, 0x98), 0.85));
        brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x68, 0x82, 0x79, 0xA8), 1.0));
        brush.Freeze();
        return brush;
    }

    public MainWindow(
        IMonitorService monitorService,
        ISettingsService settingsService,
        IWindowsOverlayService overlayService,
        IWindowPositionService positionService,
        IWindowLifecycleService lifecycleService,
        IGlobalHotkeyService hotkeyService,
        IWindowManager windowManager,
        ISystemControlsService? systemControlsService = null,
        IDevWorkspaceService? devWorkspaceService = null,
        IAgentStateManager? agentStateManager = null,
        IOrbitAttentionManager? attentionManager = null,
        ISocialHubService? socialHubService = null,
        IWorkHubService? workHubService = null,
        INotesService? notesService = null,
        ISystemMonitorService? systemMonitorService = null,
        IFileDockService? fileDockService = null,
        IVoiceSessionManager? voiceSessionManager = null,
        ICommandParser? commandParser = null,
        IVoiceCommandExecutor? commandExecutor = null,
        IAiAssistantService? aiAssistantService = null,
        Orbit.Services.Ai.IOllamaServerManager? ollamaServerManager = null,
        Orbit.UI.Panels.MobileDeviceViewModel? mobileDeviceViewModel = null,
        Orbit.Services.Mobile.IWindowsClipboardMonitorService? windowsClipboardMonitor = null,
        IBatteryMonitorService? batteryMonitorService = null,
        Orbit.Services.Mobile.Voice.IMobileVoiceService? mobileVoiceService = null,
        Orbit.Services.DesktopInteraction.IDesktopActionExecutor? desktopActionExecutor = null,
        VoiceConversationCoordinator? voiceConversationCoordinator = null,
        Orbit.Services.DesktopInteraction.IDesktopVisualOverlayService? desktopVisualOverlay = null,
        Orbit.Services.DesktopInteraction.IAiCursorOverlayService? aiCursorOverlay = null)
    {
        InitializeComponent();

        _monitorService = monitorService;
        _settingsService = settingsService;
        _overlayService = overlayService;
        _positionService = positionService;
        _lifecycleService = lifecycleService;
        _hotkeyService = hotkeyService;
        _windowManager = windowManager;
        _systemControlsService = systemControlsService;
        _devWorkspaceService = devWorkspaceService;
        _agentStateManager = agentStateManager;
        _attentionManager = attentionManager;
        _socialHubService = socialHubService;
        _workHubService = workHubService;
        _notesService = notesService;
        _systemMonitorService = systemMonitorService;
        _batteryMonitorService = batteryMonitorService;
        _fileDockService = fileDockService ?? new FileDockService();
        _voiceSessionManager = voiceSessionManager ?? new VoiceSessionManager(new WasapiAudioCaptureService());
        _voiceConversationCoordinator = voiceConversationCoordinator;
        _commandParser = commandParser;
        _commandExecutor = commandExecutor;
        _aiAssistantService = aiAssistantService;
        _ollamaServerManager = ollamaServerManager;
        _mobileDeviceViewModel = mobileDeviceViewModel;
        _windowsClipboardMonitor = windowsClipboardMonitor;
        _desktopVisualOverlay = desktopVisualOverlay;
        _desktopActionExecutor = desktopActionExecutor;
        _aiCursorOverlay = aiCursorOverlay;

        _chargingCelebrationTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _chargingCelebrationTimer.Tick += OnChargingCelebrationTimerTick;

        _systemFeedbackTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _systemFeedbackTimer.Tick += OnSystemFeedbackTimerTick;

        _proximityCursorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(55)
        };
        _proximityCursorTimer.Tick += OnProximityCursorTimerTick;

        // Wire AI Assistant events
        if (_aiAssistantService != null)
        {
            _aiAssistantService.GenerationStarted += () => Dispatcher.BeginInvoke(OnAiGenerationStarted);
            _aiAssistantService.TokenReceived += chunk => Dispatcher.BeginInvoke(() => OnAiTokenReceived(chunk));
            _aiAssistantService.GenerationCompleted += full => Dispatcher.BeginInvoke(() => OnAiGenerationCompleted(full));
            _aiAssistantService.GenerationFailed += err => Dispatcher.BeginInvoke(() => OnAiGenerationFailed(err));
            _aiAssistantService.ClarificationRequested += intent => Dispatcher.BeginInvoke(() => OnAiClarificationRequested(intent));
            _aiAssistantService.ClarificationDismissed += () => Dispatcher.BeginInvoke(OnAiClarificationDismissed);
        }

        // Wire voice session events
        _voiceSessionManager.AudioLevelUpdated += OnVoiceAudioLevelUpdated;
        _voiceSessionManager.StateChanged += OnVoiceSessionStateChanged;
        _voiceSessionManager.UtteranceCompleted += OnVoiceUtteranceCompleted;
        _voiceSessionManager.TranscriptionReceived += OnVoiceTranscriptionReceived;

        // Wire Copilot key listener & Native Windows Voice Conversation Mode
        _hotkeyService.StartCopilotKeyListener();
        _hotkeyService.EscapeKeyPressed += OnGlobalEscapeKeyPressed;
        if (_voiceConversationCoordinator != null)
        {
            _voiceConversationCoordinator.MicActiveChanged += _ => Dispatcher.BeginInvoke(SyncVoiceConversationVisuals);
            _voiceConversationCoordinator.StateChanged += _ => Dispatcher.BeginInvoke(SyncVoiceConversationVisuals);
            _voiceConversationCoordinator.UtteranceQueued += _ => Dispatcher.BeginInvoke(SyncVoiceConversationVisuals);
            _voiceConversationCoordinator.UtteranceCompleted += (_, response) => Dispatcher.BeginInvoke(() =>
            {
                SyncVoiceConversationVisuals();
                string summary = FormatVoiceReplyForMascotToast(response);
                if (!string.IsNullOrWhiteSpace(summary) && DateTime.UtcNow >= _mascotErrorToastStickyUntilUtc)
                {
                    ShowMascotAnswerToast(summary);
                }
            });
            _voiceConversationCoordinator.ConversationError += err => Dispatcher.BeginInvoke(() =>
            {
                ShowMascotOneLineError(err);
                SyncVoiceConversationVisuals();
            });
        }

        // Initialize 2-second continuous hover recognition timer
        _hoverTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(HoverActivationSeconds)
        };
        _hoverTimer.Tick += OnHoverTimerTick;

        // Initialize fluid typewriter timer for silky smooth text delivery
        _typewriterTimer.Interval = TimeSpan.FromMilliseconds(16);
        _typewriterTimer.Tick += OnTypewriterTick;

        if (desktopActionExecutor != null)
        {
            desktopActionExecutor.StatusChanged += update =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    bool isErrorStatus = update.Status is
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Error or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.EmergencyStopped or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.InterruptedByUser or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Rejected;

                    if (isErrorStatus)
                    {
                        string reason = update.Status switch
                        {
                            Orbit.Services.DesktopInteraction.DesktopExecutionStatus.InterruptedByUser => "Paused: you took control (mouse/keyboard)",
                            Orbit.Services.DesktopInteraction.DesktopExecutionStatus.EmergencyStopped => "Stopped: emergency stop active",
                            Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Rejected => "Action rejected by user",
                            _ => string.IsNullOrWhiteSpace(update.ActivityText) ? "Desktop action failed" : update.ActivityText
                        };
                        ShowMascotOneLineError(reason);

                        if (update.Status is
                            Orbit.Services.DesktopInteraction.DesktopExecutionStatus.InterruptedByUser or
                            Orbit.Services.DesktopInteraction.DesktopExecutionStatus.EmergencyStopped)
                        {
                            _aiCursorHaltedByUserOrStop = true;
                            _aiCursorOverlay?.HideImmediate();
                        }
                    }

                    bool isDesktopWorkingNow = IsDesktopExecutorWorkingStatus(update.Status);
                    if (isDesktopWorkingNow && !_lastDesktopExecutorWorking && !(_desktopActionExecutor?.IsEmergencyStopped == true))
                    {
                        _aiCursorHaltedByUserOrStop = false;
                    }
                    _lastDesktopExecutorWorking = isDesktopWorkingNow;
                    SyncAiCursorWorkingState();

                    // While the voice/AI agent is actively working (and not in an error/takeover halt),
                    // keep the green binary working animation uninterrupted instead of flashing Idle/Completed mid-task.
                    if (!isErrorStatus && (IsVoiceConversationVisualActive || _isAiGenerating))
                    {
                        SyncVoiceConversationVisuals();
                        return;
                    }

                    var mapped = update.Status switch
                    {
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Completed => Orbit.Models.AgentState.Completed,
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Error or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.EmergencyStopped or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.InterruptedByUser or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Rejected => Orbit.Models.AgentState.Attention,
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Idle or
                        Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Cancelled => Orbit.Models.AgentState.Idle,
                        _ => Orbit.Models.AgentState.Working
                    };
                    _currentAgentState = mapped;
                    _currentAgentMessage = update.ActivityText;
                    PillMascot.SetAiState(mapped, update.ActivityText);
                    UpdateCompactNotchGlow(mapped);
                });
            };

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape &&
                    (System.Windows.Input.Keyboard.Modifiers & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift)) ==
                    (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift))
                {
                    desktopActionExecutor.TriggerEmergencyStop();
                    e.Handled = true;
                }
            };
        }

        if (mobileVoiceService != null)
        {
            mobileVoiceService.ListeningStateChanged += (isListening, label) =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (isListening)
                    {
                        _currentAgentState = Orbit.Models.AgentState.Working;
                        _currentAgentMessage = label ?? "Listening via Android";
                        PillMascot.SetAiState(Orbit.Models.AgentState.Working, _currentAgentMessage);
                        UpdateCompactNotchGlow(Orbit.Models.AgentState.Working);
                    }
                    else
                    {
                        _currentAgentState = Orbit.Models.AgentState.Idle;
                        _currentAgentMessage = string.Empty;
                        PillMascot.SetAiState(Orbit.Models.AgentState.Idle, string.Empty);
                        UpdateCompactNotchGlow(Orbit.Models.AgentState.Idle);
                    }
                });
            };
            mobileVoiceService.AiStateChanged += (stateName, activity) =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    var mapped = stateName switch
                    {
                        "Working" => Orbit.Models.AgentState.Working,
                        "Completed" => Orbit.Models.AgentState.Completed,
                        "Error" => Orbit.Models.AgentState.Attention,
                        _ => Orbit.Models.AgentState.Idle
                    };
                    _currentAgentState = mapped;
                    _currentAgentMessage = activity;
                    PillMascot.SetAiState(mapped, activity);
                    UpdateCompactNotchGlow(mapped);
                });
            };
        }

        // Initialize graceful collapse delay timer
        _collapseDelayTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(CollapseDelayMilliseconds)
        };
        _collapseDelayTimer.Tick += OnCollapseDelayTimerTick;

        // Wire lifecycle service events
        _lifecycleService.StateChanged += OnStateChanged;
        _lifecycleService.ResetPositionRequested += OnResetPositionRequested;
        _lifecycleService.ExitRequested += OnExitRequested;

        // Wire dedicated Left Eye click for Quick Actions tray activation
        PillMascot.LeftEyeMouseDown += OnPillMascotLeftEyeMouseDown;

        // CustomPopupPlacementCallback to precisely center the Color Palette Popup directly below the Dynamic Island
        AnnotationColorPalettePopup.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
        {
            double x = Math.Round((targetSize.Width - popupSize.Width) / 2.0);
            double y = Math.Round(targetSize.Height + 6.0);
            return new[] { new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(x, y), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal) };
        };

        // CustomPopupPlacementCallback to precisely center the Stroke Width Popup directly below the Stroke Width button
        AnnotationStrokeWidthPopup.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
        {
            double x = Math.Round((targetSize.Width - popupSize.Width) / 2.0);
            double y = Math.Round(targetSize.Height + 6.0);
            return new[] { new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(x, y), System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal) };
        };

        AnnotationColorPalettePopup.Opened += (s, e) =>
        {
            if (AnnotationColorPalettePopup.Child is UIElement child &&
                PresentationSource.FromVisual(child) is HwndSource source &&
                source.Handle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(source.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
        };

        AnnotationStrokeWidthPopup.Opened += (s, e) =>
        {
            if (AnnotationStrokeWidthPopup.Child is UIElement child &&
                PresentationSource.FromVisual(child) is HwndSource source &&
                source.Handle != IntPtr.Zero)
            {
                NativeMethods.SetWindowPos(source.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Deactivated += OnWindowDeactivated;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        OrbitLogger.Info(LogCategory, $"HWND initialized: 0x{_hwnd:X}");

        _overlayService.InitializeWindowHandle(_hwnd);

        _foregroundWinEventDelegate = OnSystemForegroundChanged;
        _foregroundWinEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _foregroundWinEventDelegate,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(ClipboardWndProc);
        }
        _windowsClipboardMonitor?.Initialize(_hwnd);
        _clipboardReactionsEnabled = _settingsService.CurrentSettings.ClipboardReactionsEnabled;
        if (_clipboardReactionsEnabled)
        {
            EnableMascotClipboardListener();
        }

        try
        {
            var iconUri = new Uri("pack://application:,,,/Assets/ORBIT.png", UriKind.Absolute);
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconUri);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Could not assign window icon: {ex.Message}");
        }
    }

    private IntPtr ClipboardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_POWERBROADCAST && wParam.ToInt32() == PBT_APMPOWERSTATUSCHANGE)
        {
            _batteryMonitorService?.NotifyPowerStatusChanged();
        }
        else if (msg == Orbit.Services.Mobile.WindowsClipboardMonitorService.WM_CLIPBOARDUPDATE)
        {
            _windowsClipboardMonitor?.OnClipboardUpdate();

            if (_clipboardReactionsEnabled)
            {
                uint seq = ClipboardMetadataDetector.GetClipboardSequenceNumber();
                var category = ClipboardMetadataDetector.DetectCurrentClipboardCategory();
                PillMascot?.HandleClipboardReaction(category, seq);
            }
        }
        return IntPtr.Zero;
    }

    public void SetClipboardReactionsEnabled(bool enabled)
    {
        _clipboardReactionsEnabled = enabled;
        _settingsService.UpdateClipboardReactions(enabled);

        if (enabled)
        {
            EnableMascotClipboardListener();
        }
        else
        {
            DisableMascotClipboardListener();
        }
    }

    private void EnableMascotClipboardListener()
    {
        if (_hwnd == IntPtr.Zero || _hasMascotClipboardListener) return;
        try
        {
            if (_windowsClipboardMonitor == null)
            {
                _hasMascotClipboardListener = AddClipboardFormatListener(_hwnd);
            }
            else
            {
                _hasMascotClipboardListener = true;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to enable mascot clipboard listener: {ex.Message}");
        }
    }

    private void DisableMascotClipboardListener()
    {
        if (_hwnd == IntPtr.Zero || !_hasMascotClipboardListener) return;
        try
        {
            if (_windowsClipboardMonitor == null)
            {
                RemoveClipboardFormatListener(_hwnd);
            }
        }
        catch { }
        _hasMascotClipboardListener = false;
    }

    private void EnsureOverlayZOrder()
    {
        if (_hwnd == IntPtr.Zero || _lifecycleService.CurrentState == CompanionState.Hidden)
        {
            return;
        }

        if (_isAnnotationModeActive && _annotationOverlayWindow != null && _annotationOverlayWindow.Hwnd != IntPtr.Zero)
        {
            _overlayService.ReapplyTopmost(_annotationOverlayWindow.Hwnd);
        }

        _overlayService.ReapplyTopmost(_hwnd);
    }

    private void OnSystemForegroundChanged(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (eventType != NativeMethods.EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero || hwnd == _hwnd)
        {
            return;
        }

        if (_lifecycleService.CurrentState == CompanionState.Hidden)
        {
            return;
        }

        EnsureOverlayZOrder();

        // Collapse Quick Actions toolbar when focus moves away from ORBIT to another application
        if (_isQuickActionsOpen && !_isTransitioningToFullExpand && !_isHoverCollapsing && !_isVoiceModeActive && !_isAnnotationModeActive && !_isAiGenerating && !_isAiResponseBubbleOpen)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_isQuickActionsOpen && !_isTransitioningToFullExpand && !_isHoverCollapsing && !_isVoiceModeActive && !_isAnnotationModeActive)
                {
                    if (_isFileDockOpen)
                    {
                        if (_fileDockService.CurrentMode != FileDockMode.Pinned || _fileDockService.Items.Count == 0)
                        {
                            CloseFileDock(toQuickActions: false);
                        }
                    }
                    else
                    {
                        ExecuteHoverCollapse();
                    }
                }
            });
        }

        // Packaged WinUI/MSIX apps (e.g. WhatsApp.Root) finish maximizing/re-parenting ~100ms after foreground activation
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(120);
            EnsureOverlayZOrder();
        });
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Embed compact mascot eyes seamlessly inside the carved notch cutout
        PillMascot.IsEmbeddedInNotch = true;

        // Anchor window to top-center of primary monitor
        PositionAtTopCenter(CollapsedWidth);
        UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

        // Apply saved eye glow preference
        var glow = _settingsService.CurrentSettings.EyeGlowEnabled;
        PillMascot.SetGlowEnabled(glow);
        IslandPanel.SetGlowStatus(glow);
        UpdateCompactNotchGlow(Orbit.Models.AgentState.Idle);

        // Keep notch perimeter outline & glow synchronized with Mascot visual state changes (e.g. 18s DONE hold)
        PillMascot.VisualStateChanged += state =>
        {
            Dispatcher.Invoke(() =>
            {
                if (_isVoiceModeActive)
                {
                    // While Voice Mode is active, maintain dedicated Voice purple outline and glow
                    UpdateCompactNotchGlow(Orbit.Models.AgentState.Idle);
                    return;
                }

                _currentAgentState = state;
                if (state != Orbit.Models.AgentState.Idle)
                {
                    CancelHoverTimer();
                    if (_isQuickActionsOpen && !_isTransitioningToFullExpand && !_isHoverCollapsing)
                    {
                        ExecuteHoverCollapse();
                    }
                }
                UpdateCompactNotchGlow(state);
                SyncLowBatteryVisualState();
            });
        };

        // Initialize active apps manager, system controls, dev workspace, AI agent monitor, social/work hubs, and responsive height changes
        IslandPanel.Initialize(_windowManager, _systemControlsService, _devWorkspaceService, _agentStateManager, _attentionManager, _socialHubService, _workHubService, _notesService, _systemMonitorService, _ollamaServerManager, _aiAssistantService, _settingsService, _mobileDeviceViewModel);
        IslandPanel.DesiredHeightChanged += OnIslandDesiredHeightChanged;
        IslandPanel.NotesModeChanged += OnNotesModeChanged;
        IslandPanel.AiModeChanged += OnAiModeChanged;
        IslandPanel.MobileModeChanged += OnMobileModeChanged;
        IslandPanel.ThemeSwitched += OnIslandThemeSwitched;
        IslandPanel.NotesActivityDetected += OnNotesUserActivityDetected;
        IslandPanel.NotesTranslucencySettingsChanged += OnNotesTranslucencySettingsChanged;

        MouseEnter += OnWindowMouseEnterForNotes;
        PreviewMouseMove += OnWindowPreviewMouseMoveForNotes;
        PreviewMouseDown += OnWindowPreviewMouseInputForNotes;
        PreviewMouseUp += OnWindowPreviewMouseInputForNotes;
        PreviewMouseWheel += OnWindowPreviewMouseInputForNotes;
        PreviewKeyDown += OnWindowPreviewKeyInputForNotes;
        PreviewKeyUp += OnWindowPreviewKeyInputForNotes;
        PreviewTextInput += OnWindowPreviewTextInputForNotes;

        if (_aiAssistantService != null)
        {
            _aiAssistantService.GenerationStarted += OnQwenTaskStarted;
            _aiAssistantService.GenerationCompleted += OnQwenTaskCompleted;
            _aiAssistantService.GenerationFailed += OnQwenTaskFailed;
        }

        FileDockPanel.Initialize(_fileDockService);
        FileDockPanel.FilesDropped += OnFileDockPanelFilesDropped;

        if (_batteryMonitorService != null)
        {
            _batteryMonitorService.ChargingStarted += OnBatteryChargingStarted;
            _batteryMonitorService.ChargingStopped += OnBatteryChargingStopped;
            _batteryMonitorService.BatteryPercentageChanged += OnBatteryPercentageChanged;
            _batteryMonitorService.Start();

            var initialBattery = _batteryMonitorService.CurrentState;
            if (initialBattery.HasBattery && initialBattery.BatteryPercent >= 0)
            {
                ChargingProgress = Math.Clamp(initialBattery.BatteryPercent / 100.0, 0.0, 1.0);
            }
            SyncLowBatteryVisualState();
        }

        if (ChargingAtmosphereHost != null &&
            ChargingAtmosphereArcCanvas != null &&
            ChargingAmbientLeftGlow != null &&
            ChargingAmbientRightGlow != null)
        {
            _chargingAtmosphereController = new Orbit.UI.Effects.ChargingAtmosphereController(
                ChargingAtmosphereHost,
                ChargingAtmosphereArcCanvas,
                ChargingAmbientLeftGlow,
                ChargingAmbientRightGlow);
            bool initialCharging = _batteryMonitorService?.CurrentState is { HasBattery: true, IsCharging: true };
            _chargingAtmosphereController.SetChargingState(initialCharging);
        }

        if (_attentionManager != null)
        {
            _attentionManager.MascotStateChanged += (state, msg) =>
            {
                Dispatcher.Invoke(() =>
                {
                    _currentAgentMessage = msg;
                    // If PillMascot is currently holding the Done state and incoming state is Idle,
                    // keep Done active until the Mascot's hold timer finishes.
                    if (state == Orbit.Models.AgentState.Idle && PillMascot.IsHoldingDoneState)
                    {
                        return;
                    }

                    _currentAgentState = state;
                    if (state != Orbit.Models.AgentState.Idle)
                    {
                        CancelHoverTimer();
                        if (_isQuickActionsOpen && !_isTransitioningToFullExpand && !_isHoverCollapsing)
                        {
                            ExecuteHoverCollapse();
                        }
                    }
                    PillMascot.SetAiState(state, msg);
                    UpdateCompactNotchGlow(state);
                });
            };
        }

        if (_systemControlsService != null)
        {
            _systemControlsService.SystemVolumeChanged += OnSystemVolumeChangedForMascot;
            _systemControlsService.BrightnessChanged += OnSystemBrightnessChangedForMascot;
            _ = InitializeSystemControlsAndSeedBaselineAsync();
        }

        if (_devWorkspaceService != null)
        {
            _ = _devWorkspaceService.InitializeAsync();
        }

        if (_socialHubService != null)
        {
            _ = _socialHubService.InitializeAsync();
        }

        if (_workHubService != null)
        {
            _ = _workHubService.InitializeAsync();
        }

        SyncProximityTimerState();

        OrbitLogger.Info(LogCategory, $"MainWindow loaded at top-centre [{Left:0.#}, {Top:0.#}]. State: {_lifecycleService.CurrentState}");
    }

    private void PositionAtTopCenter(double currentWidth)
    {
        var primary = _monitorService.GetPrimaryMonitor();
        var (centerX, topY) = _monitorService.GetTopCenterPosition(primary, currentWidth, TopMargin);
        Left = centerX;
        Top = topY;
    }

    private double GetActiveExpandedWidth()
    {
        double desired = IslandPanel.CurrentHomeExpandedWidth;
        var primary = _monitorService.GetPrimaryMonitor();
        double maxAvailable = Math.Max(ExpandedWidth, primary.WorkArea.Width - 24.0);
        return Math.Min(desired, maxAvailable);
    }

    private double GetActiveExpandedHeight()
    {
        double desired = IslandPanel.CalculateHomeDesiredHeight();
        var primary = _monitorService.GetPrimaryMonitor();
        double maxAvailable = Math.Max(ExpandedHeight, primary.WorkArea.Height - Top - 20.0);
        return Math.Min(desired, maxAvailable);
    }

    private void OnIslandThemeSwitched(HudTheme newTheme)
    {
        if (_lifecycleService.CurrentState != CompanionState.Expanded) return;
        if (IslandPanel.IsOnHomeView)
        {
            AnimateWindowToDimensions(GetActiveExpandedWidth(), GetActiveExpandedHeight());
        }
    }

    private void AnimateWindowToDimensions(double targetWidth, double targetHeight)
    {
        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, _) = _monitorService.GetTopCenterPosition(primary, targetWidth, TopMargin);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(240);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = targetWidth;
        if (double.IsNaN(Height)) Height = targetHeight;

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };

        widthAnim.Completed += (s, e) =>
        {
            if (_lifecycleService.CurrentState != CompanionState.Expanded &&
                _lifecycleService.CurrentState != CompanionState.Expanding) return;

            Width = targetWidth;
            Left = targetLeft;
            Height = targetHeight;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(HeightProperty, null);

            UpdateUnifiedIslandGeometry(targetWidth, targetHeight);
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
        BeginAnimation(HeightProperty, heightAnim);
    }

    private void OnIslandDesiredHeightChanged(double targetHeight)
    {
        if (_lifecycleService.CurrentState != CompanionState.Expanded) return;
        if (IslandPanel.IsNotesModeActive || IslandPanel.IsInMobileView || IslandPanel.IsInAiMonitorView) return;

        var primary = _monitorService.GetPrimaryMonitor();
        double maxAvailable = Math.Max(200, primary.WorkArea.Height - Top - 20);
        double clampedHeight = Math.Min(targetHeight, maxAvailable);

        if (IslandPanel.IsOnHomeView && Math.Abs(Width - GetActiveExpandedWidth()) > 1.0)
        {
            AnimateWindowToDimensions(GetActiveExpandedWidth(), clampedHeight);
            return;
        }

        var anim = new DoubleAnimation(clampedHeight, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(HeightProperty, anim);
    }

    private void OnNotesModeChanged(bool isActive)
    {
        if (isActive)
        {
            StartNotesTranslucencyMonitoring();
        }
        else
        {
            StopNotesTranslucencyAndRestore(immediate: false);
        }

        if (_lifecycleService.CurrentState != CompanionState.Expanded) return;

        var primary = _monitorService.GetPrimaryMonitor();
        double targetWidth = isActive ? NotesWidth : GetActiveExpandedWidth();
        double targetHeight = isActive ? NotesHeight : GetActiveExpandedHeight();

        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, targetWidth, TopMargin);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(240);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = targetWidth;
        if (double.IsNaN(Height)) Height = targetHeight;

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };

        widthAnim.Completed += (s, e) =>
        {
            if (_lifecycleService.CurrentState != CompanionState.Expanded &&
                _lifecycleService.CurrentState != CompanionState.Expanding) return;

            // Assign target values before detaching animations to prevent base-value snap-back
            Width = targetWidth;
            Left = targetLeft;
            Height = targetHeight;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(HeightProperty, null);

            UpdateUnifiedIslandGeometry(targetWidth, targetHeight);
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
        BeginAnimation(HeightProperty, heightAnim);
    }

    private void OnAiModeChanged(bool isActive)
    {
        if (isActive)
        {
            HideQwenTaskIndicator();
        }

        if (_lifecycleService.CurrentState != CompanionState.Expanded &&
            _lifecycleService.CurrentState != CompanionState.Expanding) return;

        var primary = _monitorService.GetPrimaryMonitor();
        double targetWidth = isActive ? AiModeWidth : GetActiveExpandedWidth();
        double targetHeight = isActive ? AiModeHeight : GetActiveExpandedHeight();

        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, targetWidth, TopMargin);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(240);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = targetWidth;
        if (double.IsNaN(Height)) Height = targetHeight;

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };

        widthAnim.Completed += (s, e) =>
        {
            if (_lifecycleService.CurrentState != CompanionState.Expanded &&
                _lifecycleService.CurrentState != CompanionState.Expanding) return;

            Width = targetWidth;
            Left = targetLeft;
            Height = targetHeight;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(HeightProperty, null);

            UpdateUnifiedIslandGeometry(targetWidth, targetHeight);
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
        BeginAnimation(HeightProperty, heightAnim);
    }

    private void OnMobileModeChanged(bool isActive)
    {
        if (_lifecycleService.CurrentState != CompanionState.Expanded &&
            _lifecycleService.CurrentState != CompanionState.Expanding) return;

        var primary = _monitorService.GetPrimaryMonitor();
        double targetWidth = isActive ? MobileModeWidth : GetActiveExpandedWidth();
        double targetHeight = isActive ? MobileModeHeight : GetActiveExpandedHeight();

        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, targetWidth, TopMargin);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(240);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = targetWidth;
        if (double.IsNaN(Height)) Height = targetHeight;

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };

        widthAnim.Completed += (s, e) =>
        {
            if (_lifecycleService.CurrentState != CompanionState.Expanded &&
                _lifecycleService.CurrentState != CompanionState.Expanding) return;

            Width = targetWidth;
            Left = targetLeft;
            Height = targetHeight;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(LeftProperty, null);
            BeginAnimation(HeightProperty, null);

            UpdateUnifiedIslandGeometry(targetWidth, targetHeight);
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
        BeginAnimation(HeightProperty, heightAnim);
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        OrbitLogger.Debug(LogCategory, $"Window deactivated. CurrentState = {_lifecycleService.CurrentState}");

        // Reapply topmost so ORBIT stays pinned to the top of the screen even when the user clicks into other applications
        EnsureOverlayZOrder();

        // While in AI Mode, keep window open! Never collapse on focus loss (only ESC or Hide collapses it)
        if (IslandPanel != null && IslandPanel.IsInAiMonitorView)
        {
            return;
        }

        // While in annotation mode, keep toolbar active but dismiss any open option popups when focus moves away
        if (_isAnnotationModeActive)
        {
            DismissAnnotationPopups();
            return;
        }

        // While AI is generating or voice mode is active, keep active
        if (_isAiGenerating || _isAiResponseBubbleOpen || _isVoiceModeActive)
        {
            return;
        }

        // If File Dock is open: collapse if focus is gone and there are no files present in it; keep open only when files are present in it
        if (_isFileDockOpen && !_isFileDockTransitioning)
        {
            if (_fileDockService.Items.Count == 0)
            {
                CloseFileDock(toQuickActions: false);
            }
            return;
        }

        // Collapse Quick Actions toolbar when focus moves away from ORBIT
        if (_isQuickActionsOpen && !_isTransitioningToFullExpand && !_isHoverCollapsing)
        {
            ExecuteHoverCollapse();
            return;
        }

        if (IslandPanel.IsNotesModeActive)
        {
            return;
        }

        // Only collapse full dashboard modal if explicitly in Expanded state
        if (_lifecycleService.CurrentState == CompanionState.Expanded)
        {
            _lifecycleService.RequestCollapse();
        }
    }

    private bool _isQwenTaskRunning = false;
    private DispatcherTimer? _qwenTaskCompletionTimer;

    private void OnMainWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (IslandPanel != null && IslandPanel.IsInAiMonitorView)
            {
                CollapseAiWindow();
                return;
            }

            if (IslandPanel != null && IslandPanel.IsInMobileView)
            {
                IslandPanel.ResetToHomeView();
                return;
            }

            if (_isVoiceModeActive)
            {
                ExitVoiceMode(cancelCapture: true, returnToMascot: true, immediate: true);
                return;
            }

            if (_isFileDockOpen)
            {
                CloseFileDock(toQuickActions: false);
                return;
            }

            if (_isTransitioningToFullExpand || _isHoverCollapsing || _isHoverExpanding || _isQuickActionsOpen)
            {
                OrbitLogger.Info(LogCategory, "ESC pressed during transient hover/expand state. Forcing collapse to collapsed mascot.");
                ForceCollapseToCollapsedMascot();
                return;
            }

            if (_lifecycleService.CurrentState == CompanionState.Expanded)
            {
                _lifecycleService.RequestCollapse();
                return;
            }
        }
    }

    private void ForceCollapseToCollapsedMascot()
    {
        CancelHoverTimer();
        CancelCollapseDelay();
        _isHovering = false;
        _isHoverExpanding = false;
        _isHoverCollapsing = false;
        _isQuickActionsOpen = false;
        _isTransitioningToFullExpand = false;

        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);

        var primary = _monitorService.GetPrimaryMonitor();
        var (collapsedLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);
        Width = CollapsedWidth;
        Height = CollapsedHeight;
        Left = collapsedLeft;
        Top = topY;

        QuickActionsBar.Visibility = Visibility.Collapsed;
        QuickActionsBar.Opacity = 0.0;
        QuickActionsBar.IsHitTestVisible = false;

        ExpandedView.Visibility = Visibility.Collapsed;
        ExpandedView.Opacity = 0.0;

        MascotContainerGrid.Visibility = Visibility.Visible;
        MascotContainerGrid.Opacity = 1.0;
        MascotContainerGrid.IsHitTestVisible = true;
        PillMascot.IsEmbeddedInNotch = true;
        PillMascot.IsExpanded = false;
        PillMascot.RestoreNormalEyes(TimeSpan.Zero);

        UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);
        UpdateCompactNotchGlow(_currentAgentState);

        _lifecycleService.SetState(CompanionState.Collapsed);
        _overlayService.ReapplyTopmost(_hwnd);
    }

    private void CollapseAiWindow()
    {
        OrbitLogger.Info(LogCategory, "ESC key pressed in AI Mode. Collapsing AI card to notch.");
        if (_lifecycleService.CurrentState == CompanionState.Expanded)
        {
            _lifecycleService.RequestCollapse();
        }
    }

    private void OnQwenTaskStarted()
    {
        Dispatcher.Invoke(() =>
        {
            _isQwenTaskRunning = true;
            _aiCursorHaltedByUserOrStop = false;
            _qwenTaskCompletionTimer?.Stop();
            SyncAiCursorWorkingState();

            if (_lifecycleService.CurrentState == CompanionState.Collapsed || (IslandPanel != null && !IslandPanel.IsInAiMonitorView))
            {
                ShowQwenTaskIndicatorWorking();
            }
        });
    }

    private void OnQwenTaskCompleted(string result)
    {
        Dispatcher.Invoke(() =>
        {
            _isQwenTaskRunning = false;
            SyncAiCursorWorkingState();

            if (QwenTaskStatusIndicator != null && QwenTaskStatusIndicator.Visibility == Visibility.Visible)
            {
                ShowQwenTaskIndicatorCompleted();
            }
        });
    }

    private void OnQwenTaskFailed(string error)
    {
        Dispatcher.Invoke(() =>
        {
            _isQwenTaskRunning = false;
            SyncAiCursorWorkingState();
            HideQwenTaskIndicator();
        });
    }

    private void ShowQwenTaskIndicatorWorking()
    {
        // Bottom indicator line suppressed; existing green working-state mascot and binary stream colors convey AI activity.
        HideQwenTaskIndicator();
    }

    private void ShowQwenTaskIndicatorCompleted()
    {
        HideQwenTaskIndicator();
    }

    private void HideQwenTaskIndicator()
    {
        _qwenTaskCompletionTimer?.Stop();
        if (QwenTaskStatusIndicator != null)
        {
            QwenTaskStatusIndicator.BeginAnimation(OpacityProperty, null);
            QwenTaskStatusIndicator.Visibility = Visibility.Collapsed;
            QwenTaskStatusIndicator.Opacity = 0.0;
        }
    }

    private bool _isConfirmHideDialogOpen = false;
    private bool _isAnnotationToolbarTucked = false;
    public bool IsAnnotationToolbarTucked => _isAnnotationToolbarTucked;
    private DateTime _lastToggleRequestTime = DateTime.MinValue;

    /// <summary>
    /// Handles an IPC toggle request from a secondary launch (e.g. HP Programmable Key).
    /// Alternates visibility between hidden and visible on screen (matching the mascot Hide button).
    /// </summary>
    public void HandleToggleRequest()
    {
        // Debounce rapid keyboard key bounces (150ms)
        if (DateTime.UtcNow - _lastToggleRequestTime < TimeSpan.FromMilliseconds(150))
        {
            OrbitLogger.Debug(LogCategory, "Ignored rapid duplicate toggle request (debounce 150ms).");
            return;
        }
        _lastToggleRequestTime = DateTime.UtcNow;

        OrbitLogger.Info(LogCategory, $"IPC Toggle requested. CurrentState={_lifecycleService.CurrentState}, IsVisible={IsVisible}, WindowVis={Visibility}");

        // 1. Safeguard against overlapping animations: safely ignore while transitioning
        if (_lifecycleService.CurrentState == CompanionState.Expanding ||
            _lifecycleService.CurrentState == CompanionState.Collapsing ||
            _isHoverExpanding || _isHoverCollapsing || _isTransitioningToFullExpand)
        {
            OrbitLogger.Debug(LogCategory, "Ignored toggle request while companion is transitioning.");
            return;
        }

        // 1b. Safeguard: If hide confirmation dialog is already open, ignore repeated HP key presses!
        if (_isConfirmHideDialogOpen)
        {
            OrbitLogger.Debug(LogCategory, "Ignored toggle request because hide confirmation dialog is already open.");
            return;
        }

        // 1c. If annotation mode is active and mascot is visible on screen:
        // Do NOT immediately hide ORBIT. Show confirmation dialog asking whether user wants to clear annotations and hide ORBIT.
        if (_isAnnotationModeActive && IsVisible && Visibility == Visibility.Visible && _lifecycleService.CurrentState != CompanionState.Hidden)
        {
            ShowAnnotationHideConfirmation();
            return;
        }

        // 2. If the mascot is currently hidden (via Hide button, tray, or window state), bring it to focus on screen
        if (_lifecycleService.CurrentState == CompanionState.Hidden || !IsVisible || Visibility != Visibility.Visible)
        {
            OrbitLogger.Info(LogCategory, "Mascot is hidden. Bringing mascot to focus on screen.");
            CancelHoverTimer();
            CancelCollapseDelay();

            // Force close any open File Dock, Voice Assistant, or Quick Actions bar
            if (_isVoiceModeActive)
            {
                ExitVoiceMode(cancelCapture: true, returnToMascot: true, immediate: true);
            }

            if (_isAnnotationModeActive)
            {
                ExitAnnotationToolbarMode(returnToQuickActions: false, immediate: true);
            }

            if (_isFileDockOpen)
            {
                _isFileDockOpen = false;
                _fileDockService.CurrentMode = FileDockMode.Closed;
                FileDockPanel.Visibility = Visibility.Collapsed;
                FileDockPanel.Opacity = 0.0;
                FileDockPanel.IsHitTestVisible = false;
                FileDockPanel.SetDragPreviewActive(false);
                HighlightFileDockButton(false);
            }

            _isQuickActionsOpen = false;
            QuickActionsBar.Visibility = Visibility.Collapsed;
            QuickActionsBar.Opacity = 0.0;
            QuickActionsBar.IsHitTestVisible = false;
            QuickActionsBar.Width = QuickActionsWidth;
            QuickActionsBar.Height = QuickActionsHeight;

            // Reset geometry to collapsed notch
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            Width = CollapsedWidth;
            Height = CollapsedHeight;
            PositionAtTopCenter(CollapsedWidth);
            UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

            // Clear all animation locks on MascotContainerGrid & restore eyes completely
            MascotContainerGrid.BeginAnimation(OpacityProperty, null);
            MascotContainerGrid.Visibility = Visibility.Visible;
            MascotContainerGrid.Opacity = 1.0;
            MascotContainerGrid.IsHitTestVisible = true;

            if (_currentAgentState == Orbit.Models.AgentState.Working)
            {
                PillMascot.SetAiState(Orbit.Models.AgentState.Working, _currentAgentMessage);
            }
            else if (_currentAgentState == Orbit.Models.AgentState.Completed || PillMascot.IsHoldingDoneState)
            {
                PillMascot.SetAiState(Orbit.Models.AgentState.Completed, _currentAgentMessage);
            }
            else if (_currentAgentState == Orbit.Models.AgentState.Attention || _currentAgentState == Orbit.Models.AgentState.Error)
            {
                PillMascot.SetAiState(_currentAgentState, _currentAgentMessage);
            }
            else
            {
                PillMascot.RestoreNormalEyes(TimeSpan.Zero);
            }

            _lifecycleService.Show();
            Show();
            Activate();
            _overlayService.BringToFront(_hwnd);
            _overlayService.ReapplyTopmost(_hwnd);
            return;
        }

        // 3. If the mascot is currently visible on screen (Collapsed or Expanded), hide it (matching the Hide button)
        OrbitLogger.Info(LogCategory, "Mascot is visible on screen. Hiding mascot.");
        CancelHoverTimer();
        CancelCollapseDelay();
        if (_isVoiceModeActive)
        {
            ExitVoiceMode(cancelCapture: true, returnToMascot: true, immediate: true);
        }
        if (_isAnnotationModeActive)
        {
            ExitAnnotationToolbarMode(returnToQuickActions: false, immediate: true);
        }
        _lifecycleService.Hide();
    }

    private void OnStateChanged(CompanionState newState)
    {
        Dispatcher.Invoke(() =>
        {
            switch (newState)
            {
                case CompanionState.Expanding:
                    ExecuteTwoStageExpansion();
                    break;

                case CompanionState.Collapsing:
                    ExecuteTwoStageCollapse();
                    break;

                case CompanionState.Hidden:
                    StopProximityTracking();
                    CancelHoverTimer();
                    CancelCollapseDelay();

                    if (_isVoiceModeActive)
                    {
                        ExitVoiceMode(cancelCapture: true, returnToMascot: true, immediate: true);
                    }

                    if (_isAnnotationModeActive)
                    {
                        ExitAnnotationToolbarMode(returnToQuickActions: false, immediate: true);
                    }

                    if (_isFileDockOpen)
                    {
                        _isFileDockOpen = false;
                        _fileDockService.CurrentMode = FileDockMode.Closed;
                        FileDockPanel.Visibility = Visibility.Collapsed;
                        FileDockPanel.Opacity = 0.0;
                        FileDockPanel.IsHitTestVisible = false;
                        FileDockPanel.SetDragPreviewActive(false);
                        HighlightFileDockButton(false);
                    }

                    if (_isQuickActionsOpen)
                    {
                        _isQuickActionsOpen = false;
                        QuickActionsBar.Visibility = Visibility.Collapsed;
                        QuickActionsBar.Opacity = 0.0;
                        QuickActionsBar.IsHitTestVisible = false;
                    }

                    // Reset window geometry so next Show() restores directly as the top-centre pill
                    BeginAnimation(WidthProperty, null);
                    BeginAnimation(HeightProperty, null);
                    BeginAnimation(LeftProperty, null);
                    Width = CollapsedWidth;
                    Height = CollapsedHeight;
                    PositionAtTopCenter(CollapsedWidth);
                    UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

                    // Clear any animation locks on MascotContainerGrid & restore eyes
                    MascotContainerGrid.BeginAnimation(OpacityProperty, null);
                    MascotContainerGrid.Visibility = Visibility.Visible;
                    MascotContainerGrid.Opacity = 1.0;
                    MascotContainerGrid.IsHitTestVisible = true;
                    PillMascot.RestoreNormalEyes(TimeSpan.Zero);

                    Hide();
                    IslandPanel.ResetToHomeView(notifyModeChange: false);
                    CollapsedView.Visibility = Visibility.Visible;
                    ExpandedView.Visibility = Visibility.Collapsed;
                    break;

                case CompanionState.Collapsed:
                    CancelHoverTimer();
                    CancelCollapseDelay();
                    _isQuickActionsOpen = false;
                    _isHoverExpanding = false;
                    _isHoverCollapsing = false;
                    _isTransitioningToFullExpand = false;

                    if (_isVoiceModeActive)
                    {
                        ExitVoiceMode(cancelCapture: true, returnToMascot: true, immediate: true);
                    }

                    if (_isAnnotationModeActive)
                    {
                        ExitAnnotationToolbarMode(returnToQuickActions: false, immediate: true);
                    }

                    if (_isFileDockOpen)
                    {
                        _isFileDockOpen = false;
                        _fileDockService.CurrentMode = FileDockMode.Closed;
                        FileDockPanel.Visibility = Visibility.Collapsed;
                        FileDockPanel.Opacity = 0.0;
                        FileDockPanel.IsHitTestVisible = false;
                        FileDockPanel.SetDragPreviewActive(false);
                        HighlightFileDockButton(false);
                    }

                    QuickActionsBar.Visibility = Visibility.Collapsed;
                    QuickActionsBar.Opacity = 0.0;
                    QuickActionsBar.IsHitTestVisible = false;

                    // Reset window geometry so it is strictly the top-centre pill
                    BeginAnimation(WidthProperty, null);
                    BeginAnimation(HeightProperty, null);
                    BeginAnimation(LeftProperty, null);
                    Width = CollapsedWidth;
                    Height = CollapsedHeight;
                    PositionAtTopCenter(CollapsedWidth);
                    UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

                    // Clear any animation locks on MascotContainerGrid & restore eyes
                    MascotContainerGrid.BeginAnimation(OpacityProperty, null);
                    MascotContainerGrid.Visibility = Visibility.Visible;
                    MascotContainerGrid.Opacity = 1.0;
                    MascotContainerGrid.IsHitTestVisible = true;

                    Show();
                    PillMascot.IsExpanded = false;
                    PillMascot.IsEmbeddedInNotch = true;

                    if (_currentAgentState == Orbit.Models.AgentState.Working)
                    {
                        PillMascot.SetAiState(Orbit.Models.AgentState.Working, _currentAgentMessage);
                    }
                    else if (_currentAgentState == Orbit.Models.AgentState.Completed || PillMascot.IsHoldingDoneState)
                    {
                        PillMascot.SetAiState(Orbit.Models.AgentState.Completed, _currentAgentMessage);
                    }
                    else if (_currentAgentState == Orbit.Models.AgentState.Attention || _currentAgentState == Orbit.Models.AgentState.Error)
                    {
                        PillMascot.SetAiState(_currentAgentState, _currentAgentMessage);
                    }
                    else
                    {
                        PillMascot.RestoreNormalEyes(TimeSpan.Zero);
                    }

                    UpdateCompactNotchGlow(_currentAgentState);
                    IslandPanel.ResetToHomeView(notifyModeChange: false);
                    if (_isQwenTaskRunning)
                    {
                        ShowQwenTaskIndicatorWorking();
                    }
                    _overlayService.BringToFront(_hwnd);
                    break;
            }
        });
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateUnifiedIslandGeometry(sizeInfo.NewSize.Width, sizeInfo.NewSize.Height);
    }

    #region Mouse Tracking and Click Handling

    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (_isAiResponseBubbleOpen)
        {
            PauseAiDismissTimer();
        }

        if (_isFileDockOpen || _isQuickActionsOpen)
        {
            CancelCollapseDelay();
        }
        else
        {
            var pos = e.GetPosition(PillMascot);
            PillMascot.TrackCursor(pos);
        }
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isCursorInProximityHalo)
        {
            PillMascot.OnWindowMouseLeave();
        }

        if (_isAiResponseBubbleOpen)
        {
            ResumeAiDismissTimerIfCursorOutside();
        }

        if (_isHovering && !_isQuickActionsOpen && !_isFileDockOpen)
        {
            CancelHoverTimer();
        }

        if (_isFileDockOpen)
        {
            if (FileDockPanel != null && FileDockPanel.IsDraggingOut)
            {
                return; // Don't collapse during active drag-out
            }

            // Keep File Dock open when files are present!
            if (_fileDockService.Items.Count > 0)
            {
                return;
            }

            // If zero files present and cursor leaves, collapse File Dock back to idle
            if (!IsMouseOver && FileDockPanel?.IsMouseOver != true && QuickActionsBar?.IsMouseOver != true)
            {
                CloseFileDock(toQuickActions: false);
            }
            return;
        }

        // CRITICAL: While Voice Mode is actively listening, do NOT collapse on window mouse leave!
        if (_isVoiceModeActive)
        {
            return;
        }

        // Collapse on mouse-leave removed: toolbar collapses only when focus moves away from Orbit
    }

    private void OnPillMascotLeftEyeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        // Always mark handled so clicking the left eye never bubbles into general mascot expansion
        e.Handled = true;

        if (_isAiResponseBubbleOpen)
        {
            if (_isAiGenerating)
            {
                _aiAssistantService?.CancelActiveGeneration();
            }
            DismissAiResponseBubble();
            return;
        }

        // Tray activation only permitted in idle collapsed mascot form
        if (_lifecycleService.CurrentState != CompanionState.Collapsed)
        {
            return;
        }

        if (_currentAgentState != Orbit.Models.AgentState.Idle || PillMascot.IsHoldingDoneState)
        {
            return;
        }

        if (_isQuickActionsOpen || _isHoverExpanding || _isHoverCollapsing || _isTransitioningToFullExpand || _isVoiceModeActive || _isAnnotationModeActive || _isFileDockOpen || _isAiGenerating || _isAiResponseBubbleOpen)
        {
            return;
        }

        OrbitLogger.Info(LogCategory, "Left eye clicked in collapsed idle state. Expanding Quick Actions tray.");
        ExecuteHoverExpansion();
    }

    private void OnMascotClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            // If response bubble is open, clicking the mascot always collapses it immediately
            if (_isAiResponseBubbleOpen)
            {
                if (_isAiGenerating)
                {
                    _aiAssistantService?.CancelActiveGeneration();
                }
                DismissAiResponseBubble();
                return;
            }

            // Lock mascot interactions during active AI generation when bubble is not open
            if (_isAiGenerating)
            {
                OrbitLogger.Debug(LogCategory, "Mascot click locked during AI generation.");
                return;
            }

            if (_isFileDockOpen)
            {
                OrbitLogger.Info(LogCategory, "Mascot clicked while File Dock open. Closing dock and returning to normal ORBIT.");
                CloseFileDock(toQuickActions: false);
                return;
            }

            // If stuck in a transient transition or hover state with blank contents, recover immediately
            if (_isTransitioningToFullExpand || _isHoverCollapsing || (_lifecycleService.CurrentState == CompanionState.Collapsed && (ExpandedView.Visibility == Visibility.Visible || Width > 165.0)))
            {
                OrbitLogger.Warn(LogCategory, "Mascot clicked while in stuck transient state. Forcing collapse to collapsed mascot.");
                ForceCollapseToCollapsedMascot();
                return;
            }

            if (_lifecycleService.CurrentState == CompanionState.Collapsed)
            {
                CancelHoverTimer();
                OrbitLogger.Info(LogCategory, "Collapsed pill clicked. Initiating expansion.");
                _lifecycleService.RequestExpand();
            }
            else if (_lifecycleService.CurrentState == CompanionState.Expanded)
            {
                OrbitLogger.Info(LogCategory, "Expanded mascot clicked. Initiating collapse.");
                _lifecycleService.RequestCollapse();
            }
        }
    }

    private void OnIslandCollapseRequested()
    {
        OrbitLogger.Info(LogCategory, "Expanded island collapse requested. Initiating collapse.");
        _lifecycleService.RequestCollapse();
    }

    #endregion

    #region Hover Recognition and Quick Actions

    private void StartHoverTimer()
    {
        // Suppress hover actions during AI generation or when AI Response Bubble is displayed
        if (_isAiGenerating || _isAiResponseBubbleOpen) return;

        // Allow hover quick actions ONLY in Idle state (ignore working, done, error, attention, etc.)
        if (_currentAgentState != Orbit.Models.AgentState.Idle || PillMascot.IsHoldingDoneState)
        {
            return;
        }

        if (_lifecycleService.CurrentState != CompanionState.Collapsed) return;
        if (_isQuickActionsOpen || _isHoverExpanding || _isHoverCollapsing || _isTransitioningToFullExpand || _isHovering) return;

        _isHovering = true;
        _hoverTimer.Stop();
        _hoverTimer.Interval = TimeSpan.FromSeconds(HoverActivationSeconds);
        _hoverTimer.Start();
        OrbitLogger.Info(LogCategory, $"Mascot hover recognized. Started {HoverActivationSeconds}-second delay timer.");
    }

    private void OnMascotMouseEnter(object sender, MouseEventArgs e)
    {
        if (_isAiResponseBubbleOpen)
        {
            PauseAiDismissTimer();
        }

        if (_batteryMonitorService != null)
        {
            var state = _batteryMonitorService.CurrentState;
            if (state.HasBattery && state.IsCharging && IsChargingVisualEligible())
            {
                _isChargingHoverActive = true;
                AnimateChargingProgress(state.BatteryPercent, immediate: !_isChargingBorderVisible);
                SyncChargingVisualState();
            }
        }
        // Hover-based activation removed; Quick Actions tray expansion is now triggered specifically by clicking the left eye.
    }

    private void OnMascotMouseLeave(object sender, MouseEventArgs e)
    {
        if (_isAiResponseBubbleOpen)
        {
            ResumeAiDismissTimerIfCursorOutside();
        }

        if (_isChargingHoverActive &&
            MascotContainerGrid?.IsMouseOver != true &&
            CollapsedNotchBg?.IsMouseOver != true)
        {
            _isChargingHoverActive = false;
            SyncChargingVisualState();
        }

        if (_isHovering && !_isQuickActionsOpen && !_isHoverExpanding)
        {
            var pos = e.GetPosition(this);
            if (pos.X < 0 || pos.X > ActualWidth || pos.Y < 0 || pos.Y > ActualHeight)
            {
                CancelHoverTimer();
            }
        }
    }

    private void OnHoverTimerTick(object? sender, EventArgs e)
    {
        _hoverTimer.Stop();
        _isHovering = false;

        OrbitLogger.Info(LogCategory, $"Hover timer expired! State={_lifecycleService.CurrentState}, AgentState={_currentAgentState}, QuickActionsOpen={_isQuickActionsOpen}");

        // Strictly allow hover expansion only in Idle state
        if (_currentAgentState != Orbit.Models.AgentState.Idle || PillMascot.IsHoldingDoneState) return;
        if (_lifecycleService.CurrentState != CompanionState.Collapsed) return;
        if (_isQuickActionsOpen || _isHoverExpanding || _isTransitioningToFullExpand) return;

        ExecuteHoverExpansion();
    }

    private void CancelHoverTimer()
    {
        if (_hoverTimer.IsEnabled)
        {
            _hoverTimer.Stop();
            OrbitLogger.Info(LogCategory, $"Mascot hover timer canceled (cursor left mascot before {HoverActivationSeconds} seconds).");
        }
        _isHovering = false;
        if (!_isQuickActionsOpen && !_isHoverExpanding && _currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
        {
            PillMascot.RestoreNormalEyes(TimeSpan.FromMilliseconds(150));
        }
    }

    private void ExecuteHoverExpansion()
    {
        // Cancel any pending collapse animation safely
        if (_isHoverCollapsing)
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            _isHoverCollapsing = false;
        }

        _isHoverExpanding = true;
        _isQuickActionsOpen = true;
        OrbitLogger.Info(LogCategory, "Expanding Quick Actions tray horizontally.");

        // Guard: ensure StandardQuickActionsPanel is visible and VoiceModePanel is collapsed
        VoiceModePanel.BeginAnimation(OpacityProperty, null);
        VoiceModePanel.Visibility = Visibility.Collapsed;
        VoiceModePanel.Opacity = 0.0;
        VoiceModePanel.IsHitTestVisible = false;

        QuickActionsBar.Width = QuickActionsWidth;
        QuickActionsBar.Height = QuickActionsHeight;

        StandardQuickActionsPanel.BeginAnimation(OpacityProperty, null);
        StandardQuickActionsPanel.Visibility = Visibility.Visible;
        StandardQuickActionsPanel.Opacity = 1.0;
        StandardQuickActionsPanel.IsHitTestVisible = true;

        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, QuickActionsWidth, TopMargin);

        // 1. Gracefully close eyes during expansion
        PillMascot.GracefullyCloseEyes(TimeSpan.FromMilliseconds(220));

        if (CollapsedNotchOutline != null)
        {
            CollapsedNotchOutline.Stroke = BrushToolbarOutline;
        }
        if (CollapsedNotchGlow != null)
        {
            CollapsedNotchGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#7C72A8");
            CollapsedNotchGlow.BlurRadius = 8.0;
            CollapsedNotchGlow.Opacity = 0.14;
        }

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = CollapsedWidth;
        if (double.IsNaN(Height)) Height = CollapsedHeight;

        ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);

        var duration = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Fallback watchdog to guarantee expansion completes even if interrupted
        var hoverExpandWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        hoverExpandWatchdog.Tick += (sw, ew) =>
        {
            hoverExpandWatchdog.Stop();
            if (_isHoverExpanding)
            {
                _isHoverExpanding = false;
                _isQuickActionsOpen = true;
                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);
                Width = QuickActionsWidth;
                Height = QuickActionsHeight;
                Left = targetLeft;
                QuickActionsBar.Width = QuickActionsWidth;
                QuickActionsBar.Height = QuickActionsHeight;
                ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);
                UpdateUnifiedIslandGeometry(QuickActionsWidth, QuickActionsHeight);
                MascotContainerGrid.Visibility = Visibility.Collapsed;
                MascotContainerGrid.IsHitTestVisible = false;
                QuickActionsBar.IsHitTestVisible = true;
                QuickActionsBar.Opacity = 1.0;
                _overlayService.ReapplyTopmost(_hwnd);
            }
        };
        hoverExpandWatchdog.Start();

        // 2. Smoothly animate width expansion (160 -> 260), height (38 -> 134), and left position
        var widthAnim = new DoubleAnimation(QuickActionsWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(QuickActionsHeight, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

        // 3. Fade out mascot eyes completely once expansion finishes
        var mascotFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160))
        {
            BeginTime = TimeSpan.FromMilliseconds(100),
            EasingFunction = ease
        };

        // 4. Reveal QuickActionsBar
        QuickActionsBar.Visibility = Visibility.Visible;
        QuickActionsBar.Opacity = 0.0;
        QuickActionsBar.IsHitTestVisible = false;

        var actionsFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
        {
            BeginTime = TimeSpan.FromMilliseconds(120),
            EasingFunction = ease
        };

        widthAnim.Completed += (s, e) =>
        {
            hoverExpandWatchdog.Stop();
            if (!_isHoverExpanding) return;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);

            Width = QuickActionsWidth;
            Height = QuickActionsHeight;
            Left = targetLeft;

            QuickActionsBar.Width = QuickActionsWidth;
            QuickActionsBar.Height = QuickActionsHeight;

            _isQuickActionsOpen = true;
            _isHoverExpanding = false;

            ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);
            UpdateUnifiedIslandGeometry(QuickActionsWidth, QuickActionsHeight);

            MascotContainerGrid.Visibility = Visibility.Collapsed;
            MascotContainerGrid.IsHitTestVisible = false;

            QuickActionsBar.IsHitTestVisible = true;
            QuickActionsBar.Opacity = 1.0;

            _overlayService.ReapplyTopmost(_hwnd);
            Activate();
            OrbitLogger.Info(LogCategory, "Quick Actions semicircular expansion completed.");
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
        BeginAnimation(LeftProperty, leftAnim);
        MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeOut);
        QuickActionsBar.BeginAnimation(OpacityProperty, actionsFadeIn);
    }

    private void OnQuickActionsMouseEnter(object sender, MouseEventArgs e)
    {
        CancelCollapseDelay();
    }

    private void OnQuickActionsMouseLeave(object sender, MouseEventArgs e)
    {
        // Collapse on mouse-leave removed: toolbar collapses only when focus moves away from Orbit
    }

    private void OnQuickCloseClicked(object sender, RoutedEventArgs e)
    {
        OrbitLogger.Info(LogCategory, "Close FAB clicked in semicircular toolbar. Collapsing to idle mascot.");
        ExecuteHoverCollapse();
    }

    private void ArrangeSemicircularToolbar(double width, double height)
    {
        if (QuickActionsCanvas == null) return;
        double cx = width / 2.0;

        // 1. Position Coral Close FAB at top center (replaces mascot eyes)
        if (BtnQuickClose != null)
        {
            double closeW = BtnQuickClose.Width > 0 ? BtnQuickClose.Width : 30.0;
            double closeH = BtnQuickClose.Height > 0 ? BtnQuickClose.Height : 30.0;
            System.Windows.Controls.Canvas.SetLeft(BtnQuickClose, cx - closeW / 2.0);
            System.Windows.Controls.Canvas.SetTop(BtnQuickClose, 3.0);
        }

        // 2. Position 4 Action FABs radially along the semicircular lower arc
        double originX = cx;
        double originY = 18.0;
        double radius = 54.0;

        var buttons = new[] { BtnQuickFileDock, BtnQuickVoiceAssistant, BtnQuickAnnotation, BtnQuickFullExpand };
        double[] anglesDeg = { 150.0, 110.0, 70.0, 30.0 };

        for (int i = 0; i < buttons.Length; i++)
        {
            var btn = buttons[i];
            if (btn == null) continue;
            double rad = anglesDeg[i] * Math.PI / 180.0;
            double bx = originX + radius * Math.Cos(rad);
            double by = originY + radius * Math.Sin(rad);

            double btnW = btn.Width > 0 ? btn.Width : 30.0;
            double btnH = btn.Height > 0 ? btn.Height : 30.0;

            System.Windows.Controls.Canvas.SetLeft(btn, bx - btnW / 2.0);
            System.Windows.Controls.Canvas.SetTop(btn, by - btnH / 2.0);
        }
    }

    private void ScheduleHoverCollapse()
    {
        if (_isAiGenerating || _isAiResponseBubbleOpen) return;
        if (!_isQuickActionsOpen || _isTransitioningToFullExpand || _isHoverCollapsing) return;

        _collapseDelayTimer.Stop();
        _collapseDelayTimer.Interval = TimeSpan.FromMilliseconds(CollapseDelayMilliseconds);
        _collapseDelayTimer.Start();
        OrbitLogger.Debug(LogCategory, $"Cursor left quick actions island. Scheduled graceful collapse in {CollapseDelayMilliseconds}ms.");
    }

    private void CancelCollapseDelay()
    {
        if (_collapseDelayTimer.IsEnabled)
        {
            _collapseDelayTimer.Stop();
            OrbitLogger.Debug(LogCategory, "Cursor returned to quick actions island. Canceled scheduled collapse.");
        }
    }

    private void OnCollapseDelayTimerTick(object? sender, EventArgs e)
    {
        _collapseDelayTimer.Stop();

        // Double check mouse is not currently over window, quick actions bar, or file dock
        if (IsMouseOver || QuickActionsBar.IsMouseOver || (FileDockPanel != null && FileDockPanel.IsMouseOver))
        {
            return;
        }

        if (FileDockPanel != null && FileDockPanel.IsDraggingOut)
        {
            return;
        }

        if (_isFileDockOpen)
        {
            // If 0 files or temporary, collapse to idle!
            if (_fileDockService.Items.Count == 0 || _fileDockService.CurrentMode == FileDockMode.Temporary)
            {
                CloseFileDock(toQuickActions: false);
                return;
            }

            if (_fileDockService.CurrentMode == FileDockMode.Pinned)
            {
                return;
            }
        }

        if (_isQuickActionsOpen && !_isTransitioningToFullExpand && !_isHoverCollapsing)
        {
            ExecuteHoverCollapse();
        }
    }

    private void ExecuteHoverCollapse()
    {
        CancelCollapseDelay();
        if (_isAiGenerating || _isAiResponseBubbleOpen) return;
        if (_isTransitioningToFullExpand || _isHoverCollapsing || (!_isQuickActionsOpen && !_isHoverExpanding)) return;

        // Cancel any in-flight hover expansion immediately
        if (_isHoverExpanding)
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            _isHoverExpanding = false;
        }

        // CRITICAL: While Voice Mode or Annotation Mode is active, do not collapse
        if (_isVoiceModeActive || _isAnnotationModeActive) return;

        if (_isFileDockOpen)
        {
            if (FileDockPanel != null && FileDockPanel.IsDraggingOut) return;

            // If items exist and pinned, keep open
            if (_fileDockService.CurrentMode == FileDockMode.Pinned && _fileDockService.Items.Count > 0)
            {
                return;
            }

            CloseFileDock(toQuickActions: false);
            return;
        }

        _isHoverCollapsing = true;
        _isQuickActionsOpen = false;
        OrbitLogger.Info(LogCategory, "Mouse left quick actions island. Collapsing to idle.");

        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = QuickActionsWidth;
        if (double.IsNaN(Height)) Height = QuickActionsHeight;

        // Hide quick actions
        QuickActionsBar.IsHitTestVisible = false;
        var actionsFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
        QuickActionsBar.BeginAnimation(OpacityProperty, actionsFadeOut);

        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        var widthAnim = new DoubleAnimation(CollapsedWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(CollapsedHeight, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

        // Fallback watchdog to guarantee collapse completes even if animation is preempted or window deactivates
        var collapseWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        collapseWatchdog.Tick += (sWatch, eWatch) =>
        {
            collapseWatchdog.Stop();
            if (_isHoverCollapsing)
            {
                OrbitLogger.Warn(LogCategory, "Hover collapse watchdog triggered. Forcing collapse completion.");
                _isHoverCollapsing = false;
                _isHovering = false;
                _isQuickActionsOpen = false;

                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);
                Width = CollapsedWidth;
                Height = CollapsedHeight;
                Left = targetLeft;

                UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);
                UpdateCompactNotchGlow(_currentAgentState);

                QuickActionsBar.Visibility = Visibility.Collapsed;
                QuickActionsBar.Opacity = 0.0;
                QuickActionsBar.IsHitTestVisible = false;

                MascotContainerGrid.Visibility = Visibility.Visible;
                MascotContainerGrid.IsHitTestVisible = true;
                MascotContainerGrid.Opacity = 1.0;

                if (_pendingPostFeedMascotReaction)
                {
                    _pendingPostFeedMascotReaction = false;
                    PillMascot?.HandleDrop(isSupported: true);
                }

                _overlayService.ReapplyTopmost(_hwnd);
            }
        };
        collapseWatchdog.Start();

        // Restore mascot eyes & smile
        MascotContainerGrid.Visibility = Visibility.Visible;
        if (_currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
        {
            PillMascot.RestoreNormalEyes(TimeSpan.FromMilliseconds(180));
        }
        var mascotFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
        {
            BeginTime = TimeSpan.FromMilliseconds(60),
            EasingFunction = ease
        };
        MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeIn);

        widthAnim.Completed += (s, e) =>
        {
            collapseWatchdog.Stop();
            if (!_isHoverCollapsing) return;
            _isHoverCollapsing = false;
            _isHovering = false;
            _isQuickActionsOpen = false;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            Width = CollapsedWidth;
            Height = CollapsedHeight;
            Left = targetLeft;

            UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);
            UpdateCompactNotchGlow(_currentAgentState);

            QuickActionsBar.Visibility = Visibility.Collapsed;
            QuickActionsBar.Opacity = 0.0;
            QuickActionsBar.IsHitTestVisible = false;
            QuickActionsBar.Width = QuickActionsWidth;
            QuickActionsBar.Height = QuickActionsHeight;

            MascotContainerGrid.Visibility = Visibility.Visible;
            MascotContainerGrid.IsHitTestVisible = true;
            MascotContainerGrid.Opacity = 1.0;

            _overlayService.ReapplyTopmost(_hwnd);
            OrbitLogger.Info(LogCategory, "Quick Actions collapsed back to idle.");
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
        BeginAnimation(LeftProperty, leftAnim);
    }

    #region File Dock Operations & Drag-and-Drop

    public void OpenFileDock(FileDockMode mode)
    {
        if (_isFileDockTransitioning) return;
        _isFileDockTransitioning = true;
        _isClosingToFileDockCollapsed = false;
        _isFileDockOpen = true;
        _fileDockService.CurrentMode = mode;

        CancelHoverTimer();
        CancelCollapseDelay();
        CancelFileDockAutoCollapse();
        OrbitLogger.Info(LogCategory, $"Opening File Dock in {mode} mode.");

        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, FileDockWidth, TopMargin);

        var duration = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Hide QuickActionsBar so the entire semicircular dome belongs to the File Dock
        QuickActionsBar.Visibility = Visibility.Collapsed;
        QuickActionsBar.IsHitTestVisible = false;
        QuickActionsBar.Opacity = 0.0;

        FileDockPanel.Visibility = Visibility.Visible;
        FileDockPanel.IsHitTestVisible = true;
        FileDockPanel.Opacity = 0.0;

        HighlightFileDockButton(true);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = CollapsedWidth;
        if (double.IsNaN(Height)) Height = CollapsedHeight;

        // 2. Animate dimensions
        var widthAnim = new DoubleAnimation(FileDockWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(FileDockHeight, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
        var dockFadeIn = new DoubleAnimation(1.0, duration) { EasingFunction = ease };

        MascotContainerGrid.IsHitTestVisible = false;
        if (MascotContainerGrid.Visibility == Visibility.Visible && MascotContainerGrid.Opacity > 0.0)
        {
            PillMascot.GracefullyCloseEyes(TimeSpan.FromMilliseconds(180));
            var mascotFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
            MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeOut);
        }

        heightAnim.Completed += (s, e) =>
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);

            Width = FileDockWidth;
            Height = FileDockHeight;
            Left = targetLeft;

            UpdateUnifiedIslandGeometry(FileDockWidth, FileDockHeight);

            MascotContainerGrid.Visibility = Visibility.Collapsed;
            MascotContainerGrid.IsHitTestVisible = false;

            FileDockPanel.Opacity = 1.0;
            _isFileDockOpen = true;
            _isQuickActionsOpen = false;
            _isFileDockTransitioning = false;

            _overlayService.ReapplyTopmost(_hwnd);
            OrbitLogger.Info(LogCategory, $"File Dock opened successfully in {mode} mode.");
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
        BeginAnimation(LeftProperty, leftAnim);
        FileDockPanel.BeginAnimation(OpacityProperty, dockFadeIn);
    }

    public void CloseFileDock(bool toQuickActions)
    {
        if (_isFileDockTransitioning) return;
        CancelFileDockAutoCollapse();
        _isFileDockTransitioning = true;
        _fileDockService.CurrentMode = FileDockMode.Closed;

        HighlightFileDockButton(false);
        OrbitLogger.Info(LogCategory, $"Closing File Dock (toQuickActions: {toQuickActions}).");

        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        FileDockPanel.IsHitTestVisible = false;
        var dockFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(130));
        FileDockPanel.BeginAnimation(OpacityProperty, dockFadeOut);

        if (toQuickActions)
        {
            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, QuickActionsWidth, TopMargin);

            var widthAnim = new DoubleAnimation(QuickActionsWidth, duration) { EasingFunction = ease };
            var heightAnim = new DoubleAnimation(QuickActionsHeight, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

            heightAnim.Completed += (s, e) =>
            {
                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);

                Width = QuickActionsWidth;
                Height = QuickActionsHeight;
                Left = targetLeft;

                UpdateUnifiedIslandGeometry(QuickActionsWidth, QuickActionsHeight);

                FileDockPanel.Visibility = Visibility.Collapsed;
                QuickActionsBar.Visibility = Visibility.Visible;
                QuickActionsBar.Opacity = 1.0;
                QuickActionsBar.IsHitTestVisible = true;
                QuickActionsBar.Width = QuickActionsWidth;
                QuickActionsBar.Height = QuickActionsHeight;
                ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);

                _isFileDockOpen = false;
                _isQuickActionsOpen = true;
                _isFileDockTransitioning = false;
                _overlayService.ReapplyTopmost(_hwnd);
                OrbitLogger.Info(LogCategory, "File Dock closed back to Quick Actions bar.");
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(HeightProperty, heightAnim);
            BeginAnimation(LeftProperty, leftAnim);
        }
        else
        {
            _isClosingToFileDockCollapsed = true;
            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);

            if (double.IsNaN(Left)) Left = targetLeft;
            if (double.IsNaN(Width)) Width = CollapsedWidth;
            if (double.IsNaN(Height)) Height = CollapsedHeight;

            QuickActionsBar.IsHitTestVisible = false;
            var actionsFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
            QuickActionsBar.BeginAnimation(OpacityProperty, actionsFadeOut);

            var widthAnim = new DoubleAnimation(CollapsedWidth, duration) { EasingFunction = ease };
            var heightAnim = new DoubleAnimation(CollapsedHeight, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

            MascotContainerGrid.Visibility = Visibility.Visible;
            if (_currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
            {
                PillMascot.RestoreNormalEyes(TimeSpan.FromMilliseconds(180));
            }
            var mascotFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                BeginTime = TimeSpan.FromMilliseconds(60),
                EasingFunction = ease
            };
            MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeIn);

            widthAnim.Completed += (s, e) =>
            {
                Width = CollapsedWidth;
                Height = CollapsedHeight;
                Left = targetLeft;
                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);

                _isFileDockOpen = false;
                _isQuickActionsOpen = false;
                _isHovering = false;
                _isFileDockTransitioning = false;
                _isClosingToFileDockCollapsed = false;

                UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

                FileDockPanel.Visibility = Visibility.Collapsed;
                QuickActionsBar.Visibility = Visibility.Collapsed;
                MascotContainerGrid.IsHitTestVisible = true;
                MascotContainerGrid.Opacity = 1.0;

                if (_pendingPostFeedMascotReaction)
                {
                    _pendingPostFeedMascotReaction = false;
                    PillMascot?.HandleDrop(isSupported: true);
                }

                _overlayService.ReapplyTopmost(_hwnd);
                OrbitLogger.Info(LogCategory, "File Dock closed completely to idle.");
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(HeightProperty, heightAnim);
            BeginAnimation(LeftProperty, leftAnim);
        }
    }

    private void HighlightFileDockButton(bool active)
    {
        if (BtnQuickFileDock?.Template?.FindName("Bg", BtnQuickFileDock) is Border border)
        {
            border.Background = active
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xD4, 0xFF))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xBC, 0xFF));
        }
    }

    private void OnFileDockButtonClicked(object sender, RoutedEventArgs e)
    {
        if (_isFileDockTransitioning) return;

        if (_isFileDockOpen && _fileDockService.CurrentMode == FileDockMode.Pinned)
        {
            CloseFileDock(toQuickActions: true);
        }
        else
        {
            OpenFileDock(FileDockMode.Pinned);
        }
    }

    private void OnFileDockPinToggleRequested()
    {
        if (_isFileDockTransitioning) return;

        if (_isFileDockOpen && _fileDockService.CurrentMode == FileDockMode.Pinned)
        {
            CloseFileDock(toQuickActions: true);
        }
        else
        {
            OpenFileDock(FileDockMode.Pinned);
        }
    }

    private void OnFileDockCloseRequested()
    {
        if (_isFileDockTransitioning) return;
        if (FileDockPanel != null && FileDockPanel.IsDraggingOut) return;
        OrbitLogger.Info(LogCategory, "Close FAB clicked in File Dock. Collapsing to idle mascot.");
        CloseFileDock(toQuickActions: false);
    }

    private void OnWindowPreviewDragEnter(object sender, DragEventArgs e)
    {
        if (FileDockPanel != null && FileDockPanel.IsDraggingOut)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        var dragKind = ClipboardMetadataDetector.DetectDragContentKind(e.Data);
        PillMascot?.HandleDragEnter(dragKind);

        if (dragKind == Orbit.UI.Mascot.DragContentKind.File)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;

            if (!_isFileDockOpen)
            {
                OpenFileDock(FileDockMode.Temporary);
            }
            FileDockPanel?.SetDragPreviewActive(true);
        }
        else if (dragKind != Orbit.UI.Mascot.DragContentKind.Unsupported)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (FileDockPanel != null && FileDockPanel.IsDraggingOut)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        var dragKind = ClipboardMetadataDetector.DetectDragContentKind(e.Data);
        bool isSupported = dragKind != Orbit.UI.Mascot.DragContentKind.Unsupported;
        if (PillMascot != null)
        {
            var mascotPos = e.GetPosition(PillMascot);
            PillMascot.HandleDragOver(mascotPos, isSupported);
        }

        if (dragKind == Orbit.UI.Mascot.DragContentKind.File)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            FileDockPanel?.SetDragPreviewActive(true);
        }
        else if (isSupported)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnWindowPreviewDragLeave(object sender, DragEventArgs e)
    {
        if (FileDockPanel != null && FileDockPanel.IsDraggingOut)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (pos.X < 0 || pos.Y < 0 || pos.X > ActualWidth || pos.Y > ActualHeight)
        {
            PillMascot?.HandleDragLeaveOrCancel();
            FileDockPanel?.SetDragPreviewActive(false);

            if (_fileDockService.CurrentMode == FileDockMode.Temporary && FileDockPanel?.IsDraggingOut != true)
            {
                CloseFileDock(toQuickActions: false);
            }
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (FileDockPanel != null && FileDockPanel.IsDraggingOut)
        {
            return;
        }

        FileDockPanel?.SetDragPreviewActive(false);

        var dragKind = ClipboardMetadataDetector.DetectDragContentKind(e.Data);
        bool isSupported = dragKind != Orbit.UI.Mascot.DragContentKind.Unsupported;

        if (dragKind == Orbit.UI.Mascot.DragContentKind.File)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                _fileDockService.AddFiles(files);
                e.Handled = true;
                OrbitLogger.Info(LogCategory, $"Staged {files.Length} file(s) into File Dock from window drop.");
                HandleFileDockFed();
            }
        }
        else if (isSupported)
        {
            PillMascot?.HandleDrop(true);
            e.Handled = true;
        }
        else
        {
            PillMascot?.HandleDrop(false);
        }
    }

    private void OnFileDockPanelFilesDropped(string[] files)
    {
        HandleFileDockFed();
    }

    private void HandleFileDockFed()
    {
        if (_isFileDockOpen)
        {
            _pendingPostFeedMascotReaction = true;
            if (_fileDockService.CurrentMode == FileDockMode.Temporary)
            {
                StartFileDockAutoCollapseTimer();
            }
        }
        else
        {
            PillMascot?.HandleDrop(isSupported: true);
        }
    }

    private void StartFileDockAutoCollapseTimer()
    {
        CancelFileDockAutoCollapse();
        _fileDockAutoCollapseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(FileDockPostFeedCollapseDelaySeconds)
        };
        _fileDockAutoCollapseTimer.Tick += (s, e) =>
        {
            CancelFileDockAutoCollapse();
            if (_isFileDockOpen &&
                _fileDockService.CurrentMode == FileDockMode.Temporary &&
                FileDockPanel?.IsDraggingOut != true &&
                !_isFileDockTransitioning)
            {
                OrbitLogger.Info(LogCategory, "Auto-collapsing Temporary File Dock 3s after feed.");
                CloseFileDock(toQuickActions: false);
            }
        };
        _fileDockAutoCollapseTimer.Start();
    }

    private void CancelFileDockAutoCollapse()
    {
        if (_fileDockAutoCollapseTimer != null)
        {
            _fileDockAutoCollapseTimer.Stop();
            _fileDockAutoCollapseTimer = null;
        }
    }

    #endregion

    private void OnFullExpandClicked(object sender, RoutedEventArgs e)
    {
        if (_isTransitioningToFullExpand) return;
        _isTransitioningToFullExpand = true;

        CancelHoverTimer();
        CancelCollapseDelay();
        OrbitLogger.Info(LogCategory, "Full Expand clicked from Quick Actions.");

        if (_isFileDockOpen)
        {
            FileDockPanel.Visibility = Visibility.Collapsed;
            FileDockPanel.Opacity = 0.0;
            _isFileDockOpen = false;
            _fileDockService.CurrentMode = FileDockMode.Closed;
        }

        // 1. Immediately hide quick actions bar
        QuickActionsBar.IsHitTestVisible = false;
        QuickActionsBar.BeginAnimation(OpacityProperty, null);
        QuickActionsBar.Opacity = 0.0;
        QuickActionsBar.Visibility = Visibility.Collapsed;

        // 2. Restore mascot eyes and show mascot container
        MascotContainerGrid.Visibility = Visibility.Visible;
        MascotContainerGrid.IsHitTestVisible = true;
        MascotContainerGrid.BeginAnimation(OpacityProperty, null);
        MascotContainerGrid.Opacity = 1.0;
        if (_currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
        {
            PillMascot.RestoreNormalEyes(TimeSpan.FromMilliseconds(150));
        }
        PillMascot.IsExpanded = true;

        _isQuickActionsOpen = false;

        // 3. Smooth continuous transition into existing full ORBIT interface:
        var primary = _monitorService.GetPrimaryMonitor();
        double targetExpandedWidth = GetActiveExpandedWidth();
        var (expandedLeft, topY) = _monitorService.GetTopCenterPosition(primary, targetExpandedWidth, TopMargin);

        // Prep ExpandedView
        ExpandedView.Visibility = Visibility.Visible;
        ExpandedView.Opacity = 0.0;
        IslandPanel.SetBodyOpacity(0.0);

        if (_currentAgentState == Orbit.Models.AgentState.Working)
        {
            StartBinaryStreamAnimation();
            PillMascot.SetAiState(Orbit.Models.AgentState.Working, _currentAgentMessage);
        }

        var stage1Duration = TimeSpan.FromMilliseconds(180);
        var stage2Duration = TimeSpan.FromMilliseconds(240);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Fallback watchdog to guarantee expansion completes even under high load or dropped animations
        var fullExpandWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        fullExpandWatchdog.Tick += (sWatch, eWatch) =>
        {
            fullExpandWatchdog.Stop();
            if (_isTransitioningToFullExpand)
            {
                OrbitLogger.Warn(LogCategory, "Full expand transition watchdog triggered. Finalizing expansion.");
                double targetH = GetActiveExpandedHeight();
                FinalizeExpansion(targetExpandedWidth, targetH > 50 ? targetH : 420.0, expandedLeft, topY);
                _isTransitioningToFullExpand = false;
            }
        };
        fullExpandWatchdog.Start();

        // STAGE 1: Width expands to targetExpandedWidth
        var widthAnim = new DoubleAnimation(targetExpandedWidth, stage1Duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(expandedLeft, stage1Duration) { EasingFunction = ease };

        widthAnim.Completed += (s1, e1) =>
        {
            double targetExpandedHeight = GetActiveExpandedHeight();
            if (targetExpandedHeight < 50) targetExpandedHeight = 420.0;

            // STAGE 2: Height expands 38 -> targetExpandedHeight downwards
            var heightAnim = new DoubleAnimation(targetExpandedHeight, stage2Duration) { EasingFunction = ease };

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            ExpandedView.BeginAnimation(OpacityProperty, fadeIn);
            IslandPanel.AnimateBodyOpacity(1.0, TimeSpan.FromMilliseconds(200));

            heightAnim.Completed += (s2, e2) =>
            {
                fullExpandWatchdog.Stop();
                FinalizeExpansion(targetExpandedWidth, targetExpandedHeight, expandedLeft, topY);
                _isTransitioningToFullExpand = false;
                OrbitLogger.Info(LogCategory, "Transition from Quick Actions to full ORBIT panel completed.");
            };

            BeginAnimation(HeightProperty, heightAnim);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
    }

    #endregion

    #region Voice Mode Operations & Waveform Integration

    private DateTime _lastVoiceButtonClickTime = DateTime.MinValue;

    private void OnVoiceAssistantButtonPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        HandleVoiceAssistantToggle();
    }

    private void OnVoiceAssistantButtonClicked(object sender, RoutedEventArgs e)
    {
        HandleVoiceAssistantToggle();
    }

    private void OnVoiceMicIconClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HandleVoiceAssistantToggle();
    }

    private void OnVoiceMicIconPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        HandleVoiceAssistantToggle();
    }

    private void HandleVoiceAssistantToggle()
    {
        if ((DateTime.UtcNow - _lastVoiceButtonClickTime).TotalMilliseconds < 250) return;
        _lastVoiceButtonClickTime = DateTime.UtcNow;

        if (_isVoiceModeActive)
        {
            OrbitLogger.Info(LogCategory, "Voice Assistant button clicked while voice mode active. Exiting voice mode.");
            ExitVoiceMode(cancelCapture: true, returnToMascot: true);
            return;
        }

        OrbitLogger.Info(LogCategory, "Voice Assistant button clicked. Activating Voice Mode.");
        EnterVoiceMode();
    }

    /// <summary>
    /// Enters In-Place Voice Mode inside the existing 310 DIP QuickActionsBar notch.
    /// Fades out the other quick actions and displays the glowing mic + real-time reactive waveform.
    /// </summary>
    public void EnterVoiceMode()
    {
        if (IslandPanel != null && IslandPanel.IsInAiMonitorView) return;
        if (_isVoiceModeActive || _isTransitioningToFullExpand) return;

        StopDialogTimeoutTimer();

        // Cancel any pending collapse delay or in-flight hover collapse immediately
        CancelHoverTimer();
        CancelCollapseDelay();
        _isHoverCollapsing = false;
        _isQuickActionsOpen = true;

        // If File Dock is open, close it cleanly first
        if (_isFileDockOpen)
        {
            CloseFileDock(toQuickActions: true);
        }

        // If AI Response Bubble is open, dismiss it visually while keeping conversation context intact
        if (_isAiResponseBubbleOpen)
        {
            _aiDismissTimer?.Stop();
            _isAiResponseBubbleOpen = false;
            _isAiGenerating = false;
            _isAwaitingVoiceReply = false;
            _typewriterTimer.Stop();
            _typewriterQueue.Clear();
            AiResponseBubble.BeginAnimation(OpacityProperty, null);
            AiResponseBubble.Visibility = Visibility.Collapsed;
            AiResponseBubble.Opacity = 0.0;
            if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;
        }

        _isVoiceModeActive = true;

        // Transition window dimensions and island contour directly to compact semicircular Voice Mode (200 x 72 DIP)
        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, VoiceModeWidth, TopMargin);

        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var widthAnim = new DoubleAnimation(VoiceModeWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(VoiceModeHeight, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = CollapsedWidth;
        if (double.IsNaN(Height)) Height = CollapsedHeight;

        // Cancel any active Done / Completed green state hold from previous AI generation
        PillMascot.ResetToIdle(immediate: true);
        _currentAgentState = Orbit.Models.AgentState.Idle;
        _currentAgentMessage = string.Empty;
        StopBinaryStreamAnimation();
        SetBinaryStreamAiColor(false);

        // Immediately reset notch outline, shelf, and glow from Green back to Voice Mode Purple
        if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushPurpleNotchOutline;
        if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushPurpleNotchShelf;
        UpdateCompactNotchGlow(Orbit.Models.AgentState.Idle);

        // Hide mascot eyes completely during Voice Mode (prevent overlapping with waveform)
        MascotContainerGrid.BeginAnimation(OpacityProperty, null);
        MascotContainerGrid.Visibility = Visibility.Collapsed;
        MascotContainerGrid.Opacity = 0.0;
        MascotContainerGrid.IsHitTestVisible = false;

        // 1. Immediately start audio capture session (0ms hardware lag!)
        bool started = _voiceSessionManager.StartSession();
        if (!started)
        {
            OrbitLogger.Warn(LogCategory, "Could not start voice session (hardware unavailable or access denied).");
        }

        // Ensure QuickActionsBar host is visible for VoiceModePanel while keeping standard action buttons collapsed
        QuickActionsBar.Visibility = Visibility.Visible;
        QuickActionsBar.Opacity = 1.0;
        QuickActionsBar.IsHitTestVisible = true;
        QuickActionsBar.Width = VoiceModeWidth;
        QuickActionsBar.Height = VoiceModeHeight;

        StandardQuickActionsPanel.Visibility = Visibility.Collapsed;
        StandardQuickActionsPanel.Opacity = 0.0;
        StandardQuickActionsPanel.IsHitTestVisible = false;

        // 2. Reveal VoiceModePanel with animated waveform immediately
        VoiceModePanel.Visibility = Visibility.Visible;
        VoiceModePanel.Opacity = 1.0;
        VoiceModePanel.IsHitTestVisible = true;
        _voiceResultTimer?.Stop();
        StopProcessingAnimation();

        if (VoiceProcessingPanel != null)
        {
            VoiceProcessingPanel.Visibility = Visibility.Collapsed;
            VoiceProcessingPanel.Opacity = 0.0;
        }
        if (VoiceResultText != null)
        {
            VoiceResultText.BeginAnimation(OpacityProperty, null);
            VoiceResultText.Visibility = Visibility.Collapsed;
            VoiceResultText.Opacity = 0.0;
            VoiceResultText.Text = string.Empty;
        }

        VoiceWaveform.Visibility = Visibility.Visible;
        VoiceWaveform.Opacity = 1.0;
        VoiceWaveform.StartRendering();

        heightAnim.Completed += (s, e) =>
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            Width = VoiceModeWidth;
            Height = VoiceModeHeight;
            Left = targetLeft;
            Top = topY;
            QuickActionsBar.Width = VoiceModeWidth;
            QuickActionsBar.Height = VoiceModeHeight;
            UpdateUnifiedIslandGeometry(VoiceModeWidth, VoiceModeHeight);
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
        BeginAnimation(LeftProperty, leftAnim);
    }

    /// <summary>
    /// Exits Voice Mode and either restores the normal collapsed mascot (default when speech ends/times out)
    /// or transitions back to the standard hover toolbar (if explicitly requested).
    /// If immediate is true, resets all UI properties synchronously without starting animations (e.g. during Hide/Unhide).
    /// </summary>
    public void ExitVoiceMode(bool cancelCapture = false, bool returnToMascot = true, bool immediate = false)
    {
        if (!_isVoiceModeActive) return;
        _isVoiceModeActive = false;

        OrbitLogger.Info(LogCategory, $"Exiting Voice Mode (cancelCapture={cancelCapture}, returnToMascot={returnToMascot}, immediate={immediate}).");

        // 1. Stop or cancel audio capture
        if (cancelCapture)
        {
            _voiceSessionManager.CancelSession();
        }
        else
        {
            _voiceSessionManager.StopSession();
        }

        _voiceResultTimer?.Stop();
        StopProcessingAnimation();

        VoiceWaveform.StopRendering();
        VoiceWaveform.Visibility = Visibility.Collapsed;

        if (VoiceProcessingPanel != null)
        {
            VoiceProcessingPanel.Visibility = Visibility.Collapsed;
            VoiceProcessingPanel.Opacity = 0.0;
        }

        if (VoiceResultText != null)
        {
            VoiceResultText.BeginAnimation(OpacityProperty, null);
            VoiceResultText.Visibility = Visibility.Collapsed;
            VoiceResultText.Opacity = 0.0;
            VoiceResultText.Text = string.Empty;
        }

        // Clean up VoiceModePanel immediately
        VoiceModePanel.BeginAnimation(OpacityProperty, null);
        VoiceModePanel.Visibility = Visibility.Collapsed;
        VoiceModePanel.Opacity = 0.0;
        VoiceModePanel.IsHitTestVisible = false;

        if (immediate)
        {
            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);

            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            Width = CollapsedWidth;
            Height = CollapsedHeight;
            Left = targetLeft;
            Top = topY;
            UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

            QuickActionsBar.BeginAnimation(OpacityProperty, null);
            QuickActionsBar.Visibility = Visibility.Collapsed;
            QuickActionsBar.Opacity = 0.0;
            QuickActionsBar.IsHitTestVisible = false;
            QuickActionsBar.Width = QuickActionsWidth;
            QuickActionsBar.Height = QuickActionsHeight;

            StandardQuickActionsPanel.BeginAnimation(OpacityProperty, null);
            StandardQuickActionsPanel.Visibility = Visibility.Visible;
            StandardQuickActionsPanel.Opacity = 1.0;
            StandardQuickActionsPanel.IsHitTestVisible = true;
            ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);

            _isHoverCollapsing = false;
            _isHovering = false;
            _isQuickActionsOpen = false;

            MascotContainerGrid.BeginAnimation(OpacityProperty, null);
            MascotContainerGrid.Visibility = Visibility.Visible;
            MascotContainerGrid.Opacity = 1.0;
            MascotContainerGrid.IsHitTestVisible = true;
            if (_currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
            {
                PillMascot.RestoreNormalEyes(TimeSpan.Zero);
            }
            return;
        }

        if (returnToMascot)
        {
            // Transition directly from Voice Mode to the normal collapsed mascot pill
            _isHoverCollapsing = true;
            _isQuickActionsOpen = false;

            // Keep StandardQuickActionsPanel collapsed while collapsing to mascot
            StandardQuickActionsPanel.BeginAnimation(OpacityProperty, null);
            StandardQuickActionsPanel.Visibility = Visibility.Collapsed;
            StandardQuickActionsPanel.Opacity = 0.0;
            StandardQuickActionsPanel.IsHitTestVisible = false;

            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);

            if (double.IsNaN(Left)) Left = targetLeft;
            if (double.IsNaN(Width)) Width = CollapsedWidth;
            if (double.IsNaN(Height)) Height = CollapsedHeight;

            // Hide quick actions & voice panel together
            QuickActionsBar.IsHitTestVisible = false;

            var actionsFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
            QuickActionsBar.BeginAnimation(OpacityProperty, actionsFadeOut);

            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            var widthAnim = new DoubleAnimation(CollapsedWidth, duration) { EasingFunction = ease };
            var heightAnim = new DoubleAnimation(CollapsedHeight, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

            // Restore mascot eyes & smile
            MascotContainerGrid.Visibility = Visibility.Visible;
            if (_currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
            {
                PillMascot.RestoreNormalEyes(TimeSpan.FromMilliseconds(180));
            }
            var mascotFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                BeginTime = TimeSpan.FromMilliseconds(60),
                EasingFunction = ease
            };
            MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeIn);

            widthAnim.Completed += (s, e) =>
            {
                Width = CollapsedWidth;
                Height = CollapsedHeight;
                Left = targetLeft;
                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);

                UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

                QuickActionsBar.Visibility = Visibility.Collapsed;
                QuickActionsBar.Opacity = 0.0;
                QuickActionsBar.IsHitTestVisible = false;
                QuickActionsBar.Width = QuickActionsWidth;
                QuickActionsBar.Height = QuickActionsHeight;

                VoiceModePanel.Visibility = Visibility.Collapsed;
                VoiceModePanel.Opacity = 0.0;

                StandardQuickActionsPanel.Visibility = Visibility.Visible;
                StandardQuickActionsPanel.Opacity = 1.0;
                StandardQuickActionsPanel.IsHitTestVisible = true;
                ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);

                MascotContainerGrid.IsHitTestVisible = true;
                MascotContainerGrid.Opacity = 1.0;

                _isHoverCollapsing = false;
                _isHovering = false;

                _overlayService.ReapplyTopmost(_hwnd);
                OrbitLogger.Info(LogCategory, "Voice Mode cleanly collapsed back to normal mascot.");
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(HeightProperty, heightAnim);
            BeginAnimation(LeftProperty, leftAnim);
        }
        else
        {
            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, QuickActionsWidth, TopMargin);
            var duration = TimeSpan.FromMilliseconds(200);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            QuickActionsBar.Width = QuickActionsWidth;
            QuickActionsBar.Height = QuickActionsHeight;
            ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);

            var heightAnim = new DoubleAnimation(QuickActionsHeight, duration) { EasingFunction = ease };
            heightAnim.Completed += (s, e) =>
            {
                Height = QuickActionsHeight;
                QuickActionsBar.Height = QuickActionsHeight;
                UpdateUnifiedIslandGeometry(QuickActionsWidth, QuickActionsHeight);
            };
            BeginAnimation(HeightProperty, heightAnim);

            // 2. Cross-fade from VoiceModePanel back to StandardQuickActionsPanel
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120));
            fadeOut.Completed += (s, e) =>
            {
                VoiceModePanel.Visibility = Visibility.Collapsed;
                VoiceModePanel.IsHitTestVisible = false;

                StandardQuickActionsPanel.Visibility = Visibility.Visible;
                StandardQuickActionsPanel.IsHitTestVisible = true;

                var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140));
                StandardQuickActionsPanel.BeginAnimation(OpacityProperty, fadeIn);
            };

            VoiceModePanel.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private DispatcherTimer? _voiceResultTimer;

    private void StartProcessingAnimation()
    {
        if (VoiceProcessingPanel == null) return;

        VoiceWaveform.StopRendering();
        VoiceWaveform.Visibility = Visibility.Collapsed;

        if (VoiceResultText != null)
        {
            VoiceResultText.BeginAnimation(OpacityProperty, null);
            VoiceResultText.Visibility = Visibility.Collapsed;
            VoiceResultText.Opacity = 0.0;
            VoiceResultText.Text = string.Empty;
        }

        VoiceProcessingPanel.Visibility = Visibility.Visible;
        VoiceProcessingPanel.Opacity = 1.0;

        var anim1 = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(450))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        var anim2 = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(450))
        {
            BeginTime = TimeSpan.FromMilliseconds(150),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        var anim3 = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(450))
        {
            BeginTime = TimeSpan.FromMilliseconds(300),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };

        ProcessingDot1?.BeginAnimation(OpacityProperty, anim1);
        ProcessingDot2?.BeginAnimation(OpacityProperty, anim2);
        ProcessingDot3?.BeginAnimation(OpacityProperty, anim3);
    }

    private void StopProcessingAnimation()
    {
        if (VoiceProcessingPanel == null) return;

        ProcessingDot1?.BeginAnimation(OpacityProperty, null);
        ProcessingDot2?.BeginAnimation(OpacityProperty, null);
        ProcessingDot3?.BeginAnimation(OpacityProperty, null);

        VoiceProcessingPanel.Visibility = Visibility.Collapsed;
        VoiceProcessingPanel.Opacity = 0.0;
    }

    private void OnVoiceAudioLevelUpdated(object? sender, float intensity)
    {
        // Dispatch to UI thread to update waveform
        Dispatcher.BeginInvoke(() =>
        {
            if (_isVoiceModeActive)
            {
                VoiceWaveform.SetAudioIntensity(intensity);
            }
        }, DispatcherPriority.Render);
    }

    private void OnVoiceSessionStateChanged(object? sender, VoiceSessionState state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            OrbitLogger.Info(LogCategory, $"MainWindow received VoiceSessionState: {state}");
            if (state == VoiceSessionState.Processing)
            {
                if (_isVoiceModeActive)
                {
                    StartProcessingAnimation();
                }
            }
            else if (state == VoiceSessionState.Cancelled || state == VoiceSessionState.Error)
            {
                if (_isVoiceModeActive)
                {
                    ExitVoiceMode(cancelCapture: false, returnToMascot: true);
                }
            }
        });
    }

    private void OnVoiceUtteranceCompleted(object? sender, byte[] pcmData)
    {
        Dispatcher.BeginInvoke(() =>
        {
            OrbitLogger.Info(LogCategory, $"Voice utterance completed: {pcmData.Length} bytes captured in RAM for Whisper.");
        });
    }

    private void OnVoiceTranscriptionReceived(object? sender, string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IslandPanel != null && IslandPanel.IsInAiMonitorView) return;
            if (!_isVoiceModeActive) return;

            StopProcessingAnimation();

            // When AI assistant is enabled, never display raw Whisper text in the UI
            if (_aiAssistantService != null)
            {
                ExitVoiceMode(cancelCapture: false, returnToMascot: true, immediate: true);

                if (string.IsNullOrWhiteSpace(text))
                {
                    OrbitLogger.Info(LogCategory, "Voice transcription was empty or silent.");
                    PillMascot.SetAiState(Orbit.Models.AgentState.Idle);
                    return;
                }

                // Check pending clarification voice response (for non-codegen flows)
                if (_aiAssistantService.PendingClarification != null && _aiAssistantService.PendingClarification.Type != CommandType.GenerateCode)
                {
                    string cleanSpoken = text.Trim().ToLowerInvariant();
                    // 1. Clear affirmative
                    if (cleanSpoken == "yes" || cleanSpoken == "yeah" || cleanSpoken == "yep" || cleanSpoken == "correct" || cleanSpoken == "sure")
                    {
                        OrbitLogger.Info(LogCategory, $"User confirmed clarification via voice: '{text}'");
                        _isClarificationActive = false;
                        ClarificationActionPanel.Visibility = Visibility.Collapsed;
                        _ = Task.Run(async () =>
                        {
                            var result = await _aiAssistantService.ConfirmClarificationAsync().ConfigureAwait(false);
                            if (result != null)
                            {
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    AiResponseText.Text = result.Message;
                                    StartAiDismissTimer(3500);
                                });
                            }
                        });
                        return;
                    }

                    // 2. Clear negative with correction (e.g. "no, open chrome instead", "actually open visual studio code")
                    var matchCorrection = System.Text.RegularExpressions.Regex.Match(text, @"^(?:no[, ]*|nope[, ]*|nah[, ]*|actually[, ]*)(?:i\s+meant\s+)?(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (matchCorrection.Success && !string.IsNullOrWhiteSpace(matchCorrection.Groups[1].Value) &&
                        !cleanSpoken.Equals("no", StringComparison.OrdinalIgnoreCase) &&
                        !cleanSpoken.Equals("nope", StringComparison.OrdinalIgnoreCase))
                    {
                        string corrected = matchCorrection.Groups[1].Value.Trim();
                        OrbitLogger.Info(LogCategory, $"User corrected clarification via voice: '{text}' -> '{corrected}'");
                        _isClarificationActive = false;
                        ClarificationActionPanel.Visibility = Visibility.Collapsed;
                        _aiAssistantService.RejectClarification();

                        _ = Task.Run(async () =>
                        {
                            await _aiAssistantService.ProcessVoiceTranscriptionAsync(corrected).ConfigureAwait(false);
                        });
                        return;
                    }

                    // 3. Pure negative (e.g. "no", "nope", "cancel")
                    if (cleanSpoken == "no" || cleanSpoken == "nope" || cleanSpoken == "cancel")
                    {
                        OrbitLogger.Info(LogCategory, $"User rejected clarification via voice: '{text}'. Re-activating listening.");
                        _isClarificationActive = false;
                        ClarificationActionPanel.Visibility = Visibility.Collapsed;
                        _aiAssistantService.RejectClarification();
                        DismissAiResponseBubble();
                        EnterVoiceMode();
                        return;
                    }
                }

                OrbitLogger.Info(LogCategory, $"Routing voice transcription internally to AI engine (length={text.Length}).");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _aiAssistantService.ProcessVoiceTranscriptionAsync(text).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        OrbitLogger.Error(LogCategory, $"Failed processing voice transcription via AI: {ex.Message}", ex);
                    }
                });
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                OrbitLogger.Info(LogCategory, "Voice transcription was empty. Displaying 'Didn't catch that' feedback.");
                VoiceResultText.Text = "Didn't catch that";
                VoiceResultText.FontStyle = FontStyles.Italic;
                VoiceResultText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x84, 0xFC));
                VoiceResultText.Visibility = Visibility.Visible;

                var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150));
                VoiceResultText.BeginAnimation(OpacityProperty, fadeIn);

                // Display gentle feedback for 2.5 seconds before smoothly returning to mascot
                _voiceResultTimer?.Stop();
                _voiceResultTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(2500)
                };
                _voiceResultTimer.Tick += (s, e) =>
                {
                    _voiceResultTimer.Stop();
                    if (_isVoiceModeActive)
                    {
                        ExitVoiceMode(cancelCapture: false, returnToMascot: true);
                    }
                };
                _voiceResultTimer.Start();
                return;
            }

            OrbitLogger.Info(LogCategory, $"Displaying recognized speech text in voice panel: '{text}'");
            VoiceResultText.Text = "\"" + text + "\"";
            VoiceResultText.FontStyle = FontStyles.Normal;
            VoiceResultText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF3, 0xE8, 0xFF));
            VoiceResultText.Visibility = Visibility.Visible;

            var textFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150));
            VoiceResultText.BeginAnimation(OpacityProperty, textFadeIn);

            // Execute offline command if parser and executor are available
            if (_commandParser != null && _commandExecutor != null)
            {
                var intent = _commandParser.Parse(text);
                if (intent.Type != CommandType.Unknown && intent.Confidence >= 0.60f)
                {
                    _voiceResultTimer?.Stop();
                    _ = Task.Run(async () =>
                    {
                        var result = await _commandExecutor.ExecuteAsync(intent);
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!_isVoiceModeActive) return;

                            OrbitLogger.Info(LogCategory, $"Command executed: success={result.Success}, message='{result.Message}'");
                            VoiceResultText.Text = result.Message;
                            VoiceResultText.Foreground = result.Success
                                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80))
                                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF8, 0x71, 0x71));

                            // Display execution feedback comfortably for 3.5 seconds
                            _voiceResultTimer?.Stop();
                            _voiceResultTimer = new DispatcherTimer
                            {
                                Interval = TimeSpan.FromMilliseconds(3500)
                            };
                            _voiceResultTimer.Tick += (s, e) =>
                            {
                                _voiceResultTimer.Stop();
                                if (_isVoiceModeActive)
                                {
                                    ExitVoiceMode(cancelCapture: false, returnToMascot: true);
                                }
                            };
                            _voiceResultTimer.Start();
                        });
                    });
                    return;
                }
            }

            // Display recognized text comfortably for 3.5 seconds before smoothly returning to mascot
            _voiceResultTimer?.Stop();
            _voiceResultTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(3500)
            };
            _voiceResultTimer.Tick += (s, e) =>
            {
                _voiceResultTimer.Stop();
                if (_isVoiceModeActive)
                {
                    ExitVoiceMode(cancelCapture: false, returnToMascot: true);
                }
            };
            _voiceResultTimer.Start();
        });
    }

    #endregion

    #region AI Assistant & Response Bubble Management

    private bool _isChatGenerationActive = false;

    private void OnAiGenerationStarted()
    {
        // When AI Chat mode is active, do NOT trigger voice assistant / response bubble features
        if (IslandPanel != null && IslandPanel.IsInAiMonitorView)
        {
            _isChatGenerationActive = true;
            return;
        }

        if (_isChatGenerationActive)
        {
            return;
        }

        _isAiGenerating = true;
        _isAiResponseBubbleOpen = false;
        _typewriterCompleted = false;
        _typewriterTimer.Stop();
        _typewriterQueue.Clear();

        // Lock window dimensions strictly to the compact 160x38 pill while Qwen is thinking
        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);
        Width = CollapsedWidth;
        Height = CollapsedHeight;
        Left = targetLeft;
        Top = topY;
        UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

        // Recolor mascot and binary stream to green (#10B981)
        PillMascot.SetAiGenerating(true);
        SetBinaryStreamAiColor(true);
        StartBinaryStreamAnimation();

        // Update notch outline & shelf to green
        if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushGreenNotchOutline;
        if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushGreenNotchShelf;

        // Reset bubble text without opening dialog yet
        AiResponseText.Text = string.Empty;
        _isAwaitingVoiceReply = false;
        if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;
        AiResponseBubble.Visibility = Visibility.Collapsed;
        AiResponseBubble.Opacity = 0.0;
        AiResponseBubble.IsHitTestVisible = false;
        if (AiScrollIndicatorTrack != null) AiScrollIndicatorTrack.Visibility = Visibility.Collapsed;
    }

    private DispatcherTimer? _mascotErrorToastTimer;
    private DateTime _mascotErrorToastStickyUntilUtc = DateTime.MinValue;

    private void ShowMascotOneLineError(string? rawReason)
    {
        if (MascotErrorToastPopup == null || MascotErrorToastText == null) return;

        string cleaned = (rawReason ?? "Something went wrong")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "Something went wrong";
        if (cleaned.Length > 85) cleaned = cleaned[..82].TrimEnd() + "...";

        StopBinaryStreamAnimation();
        SetBinaryStreamAiColor(false);
        PillMascot.SetAiGenerating(false);
        PillMascot.SetAiState(Orbit.Models.AgentState.Error, cleaned);
        UpdateCompactNotchGlow(Orbit.Models.AgentState.Attention);

        if (MascotErrorToastBorder != null)
        {
            MascotErrorToastBorder.Background = new SolidColorBrush(MediaColor.FromArgb(0xEE, 0x13, 0x09, 0x18));
            MascotErrorToastBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(0xBB, 0xEF, 0x44, 0x44));
        }
        MascotErrorToastText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0xFC, 0xA5, 0xA5));
        MascotErrorToastText.Text = cleaned;
        MascotErrorToastPopup.IsOpen = true;
        _mascotErrorToastStickyUntilUtc = DateTime.UtcNow.AddSeconds(5.0);

        RestartMascotToastTimer(5.0);
    }

    private void ShowMascotAnswerToast(string answer)
    {
        if (MascotErrorToastPopup == null || MascotErrorToastText == null) return;

        string cleaned = answer.Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) return;

        bool isYes = System.Text.RegularExpressions.Regex.IsMatch(cleaned, @"^yes\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        bool isNo = System.Text.RegularExpressions.Regex.IsMatch(cleaned, @"^no\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (MascotErrorToastBorder != null)
        {
            if (isYes)
            {
                MascotErrorToastBorder.Background = new SolidColorBrush(MediaColor.FromArgb(0xEE, 0x09, 0x18, 0x12));
                MascotErrorToastBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(0xCC, 0x10, 0xB9, 0x81));
                MascotErrorToastText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x6E, 0xE7, 0xB7));
            }
            else if (isNo)
            {
                MascotErrorToastBorder.Background = new SolidColorBrush(MediaColor.FromArgb(0xEE, 0x1A, 0x11, 0x08));
                MascotErrorToastBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(0xCC, 0xF5, 0x9E, 0x0B));
                MascotErrorToastText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0xFD, 0xE6, 0x8A));
            }
            else
            {
                MascotErrorToastBorder.Background = new SolidColorBrush(MediaColor.FromArgb(0xEE, 0x13, 0x0D, 0x1E));
                MascotErrorToastBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(0xCC, 0xA8, 0x55, 0xF7));
                MascotErrorToastText.Foreground = new SolidColorBrush(MediaColor.FromRgb(0xE9, 0xD5, 0xFF));
            }
        }

        MascotErrorToastText.Text = cleaned;
        MascotErrorToastPopup.IsOpen = true;
        _mascotErrorToastStickyUntilUtc = DateTime.UtcNow.AddSeconds(5.5);

        RestartMascotToastTimer(5.5);
    }

    private void RestartMascotToastTimer(double seconds)
    {
        if (_mascotErrorToastTimer == null)
        {
            _mascotErrorToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            _mascotErrorToastTimer.Tick += (_, _) =>
            {
                _mascotErrorToastTimer.Stop();
                HideMascotOneLineError();
            };
        }
        _mascotErrorToastTimer.Stop();
        _mascotErrorToastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _mascotErrorToastTimer.Start();
    }

    internal static string FormatVoiceReplyForMascotToast(string? rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse)) return string.Empty;

        string cleaned = rawResponse
            .Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) return string.Empty;

        // For Yes/No answers (or short answers), show the first sentence cleanly right below the mascot.
        bool isYesNo = System.Text.RegularExpressions.Regex.IsMatch(cleaned, @"^(?:yes|no)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (isYesNo || cleaned.Length > 110)
        {
            int sentenceEnd = cleaned.IndexOfAny(['.', '!', '?']);
            if (sentenceEnd > 0 && sentenceEnd < 120)
            {
                cleaned = cleaned[..(sentenceEnd + 1)].Trim();
            }
        }

        if (cleaned.Length > 120)
        {
            cleaned = cleaned[..117].TrimEnd() + "...";
        }
        return cleaned;
    }

    private void HideMascotOneLineError()
    {
        _mascotErrorToastTimer?.Stop();
        if (MascotErrorToastPopup != null)
        {
            MascotErrorToastPopup.IsOpen = false;
        }
    }

    private void OnGlobalEscapeKeyPressed()
    {
        if (_desktopVisualOverlay == null || !_desktopVisualOverlay.HasVisibleOverlay) return;
        if (_desktopActionExecutor != null &&
            _desktopActionExecutor.CurrentStatus == Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Executing)
        {
            return;
        }
        if (_isAiGenerating || _aiAssistantService?.IsGenerating == true) return;

        _desktopVisualOverlay.Clear();
    }

    private bool IsVoiceConversationVisualActive =>
        _voiceConversationCoordinator != null &&
        (_voiceConversationCoordinator.IsMicActive || _voiceConversationCoordinator.IsBusy);

    private static bool IsDesktopExecutorWorkingStatus(Orbit.Services.DesktopInteraction.DesktopExecutionStatus status) =>
        status is Orbit.Services.DesktopInteraction.DesktopExecutionStatus.WaitingForApproval or
                  Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Approved or
                  Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Executing or
                  Orbit.Services.DesktopInteraction.DesktopExecutionStatus.Verifying;

    private void SyncAiCursorWorkingState()
    {
        if (_aiCursorOverlay == null) return;

        bool aiServiceWorking = _isQwenTaskRunning || _isAiGenerating || (_aiAssistantService?.IsGenerating == true);
        bool voiceBusy = _voiceConversationCoordinator?.IsBusy == true;
        bool desktopExecuting = _desktopActionExecutor != null &&
                                IsDesktopExecutorWorkingStatus(_desktopActionExecutor.CurrentStatus);

        if (!aiServiceWorking && !voiceBusy && !desktopExecuting)
        {
            _aiCursorHaltedByUserOrStop = false;
        }

        bool shouldHighlight = (aiServiceWorking || voiceBusy || desktopExecuting) && !_aiCursorHaltedByUserOrStop;
        _aiCursorOverlay.SetWorkingHighlight(shouldHighlight);
    }

    private void SyncVoiceConversationVisuals()
    {
        if (_voiceConversationCoordinator == null) return;

        bool micActive = _voiceConversationCoordinator.IsMicActive;
        bool busy = _voiceConversationCoordinator.IsBusy || _isAiGenerating;
        bool isError = _voiceConversationCoordinator.CurrentState == VoiceConversationState.Error;
        bool showGreenWorking = (micActive || busy) && !isError;

        SyncAiCursorWorkingState();
        PillMascot.SetMicMode(micActive);

        if (showGreenWorking)
        {
            if (DateTime.UtcNow >= _mascotErrorToastStickyUntilUtc)
            {
                HideMascotOneLineError();
            }
            SetBinaryStreamAiColor(true);
            StartBinaryStreamAnimation();
            if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushGreenNotchOutline;
            if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushGreenNotchShelf;
        }
        else
        {
            StopBinaryStreamAnimation();
            SetBinaryStreamAiColor(false);
            PillMascot.SetAiGenerating(false);
            var visualState = isError
                ? Orbit.Models.AgentState.Attention
                : Orbit.Models.AgentState.Idle;
            PillMascot.SetAiState(visualState);
            UpdateCompactNotchGlow(visualState);
        }
    }

    private void EnsureAiResponseBubbleOpen()
    {
        if (IsVoiceConversationVisualActive) return;
        if (_isChatGenerationActive || (IslandPanel != null && IslandPanel.IsInAiMonitorView)) return;
        if (_isAiResponseBubbleOpen) return;

        _isAiResponseBubbleOpen = true;
        AiResponseBubble.Visibility = Visibility.Visible;
        AiResponseBubble.Opacity = 0.0;
        AiResponseBubble.IsHitTestVisible = true;

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160));
        AiResponseBubble.BeginAnimation(OpacityProperty, fadeIn);

        AnimateAiWindowDimensions(targetWidth: 400.0, targetHeight: 140.0);
    }

    private void OnAiTokenReceived(string chunk)
    {
        if (IsVoiceConversationVisualActive) return;
        if (_isChatGenerationActive || (IslandPanel != null && IslandPanel.IsInAiMonitorView)) return;
        if (!_isAiGenerating) return;

        EnsureAiResponseBubbleOpen();

        foreach (char c in chunk)
        {
            _typewriterQueue.Enqueue(c);
        }

        if (!_typewriterTimer.IsEnabled)
        {
            _typewriterTimer.Start();
        }
    }

    private void OnTypewriterTick(object? sender, EventArgs e)
    {
        if (_typewriterQueue.Count > 0)
        {
            // Adaptive typewriter cadence: 1 to 4 chars per 16ms tick
            int charsToDrain = _typewriterQueue.Count > 60 ? 4 : (_typewriterQueue.Count > 20 ? 2 : 1);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < charsToDrain && _typewriterQueue.Count > 0; i++)
            {
                sb.Append(_typewriterQueue.Dequeue());
            }

            AiResponseText.Text += sb.ToString();
            AiResponseScrollViewer.ScrollToEnd();

            // Dynamically adjust window height smoothly (elevated minHeight when awaiting user voice input)
            AiResponseBubble.UpdateLayout();
            double minH = _isAwaitingVoiceReply ? 175.0 : 140.0;
            double desiredHeight = Math.Min(260.0, Math.Max(minH, AiResponseBubble.ActualHeight + 52.0));
            if (desiredHeight > Height + 6.0)
            {
                Height = desiredHeight;
                UpdateUnifiedIslandGeometry(Width, Height);
            }
        }
        else if (_typewriterCompleted)
        {
            _typewriterTimer.Stop();
            if (_isAwaitingVoiceReply)
            {
                if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Visible;
                AiResponseBubble.UpdateLayout();
                double desiredHeight = Math.Min(260.0, Math.Max(175.0, AiResponseBubble.ActualHeight + 52.0));
                Height = desiredHeight;
                UpdateUnifiedIslandGeometry(Width, Height);
                StartAiDismissTimer(AiAutoCollapseDelayMs);
            }
            else
            {
                if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;
                StartAiDismissTimer(AiAutoCollapseDelayMs);
            }
        }
    }

    private void FlushTypewriterQueue()
    {
        if (_typewriterQueue.Count > 0)
        {
            var sb = new System.Text.StringBuilder();
            while (_typewriterQueue.Count > 0)
            {
                sb.Append(_typewriterQueue.Dequeue());
            }
            AiResponseText.Text += sb.ToString();
            AiResponseScrollViewer.ScrollToEnd();
        }
        _typewriterTimer.Stop();

        if (_typewriterCompleted && _isAwaitingVoiceReply)
        {
            if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Visible;
            if (ClarificationActionPanel != null) ClarificationActionPanel.Visibility = Visibility.Collapsed;
            AiResponseBubble.UpdateLayout();
            double desiredHeight = Math.Min(260.0, Math.Max(175.0, AiResponseBubble.ActualHeight + 52.0));
            Height = desiredHeight;
            UpdateUnifiedIslandGeometry(Width, Height);
            StartAiDismissTimer(AiAutoCollapseDelayMs);
        }
    }

    private void OnAiResponseScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (AiResponseScrollViewer == null || AiScrollIndicatorTrack == null || AiScrollIndicatorThumb == null) return;

        double extent = AiResponseScrollViewer.ExtentHeight;
        double viewport = AiResponseScrollViewer.ViewportHeight;
        double offset = AiResponseScrollViewer.VerticalOffset;

        if (extent > viewport && viewport > 0)
        {
            AiScrollIndicatorTrack.Visibility = Visibility.Visible;
            double trackHeight = Math.Max(20.0, AiResponseScrollViewer.ActualHeight - 6.0);
            double thumbHeight = Math.Max(18.0, Math.Min(trackHeight, (viewport / extent) * trackHeight));
            AiScrollIndicatorThumb.Height = thumbHeight;

            double scrollable = extent - viewport;
            double thumbTravel = trackHeight - thumbHeight;
            double top = scrollable > 0 ? (offset / scrollable) * thumbTravel : 0;
            System.Windows.Controls.Canvas.SetTop(AiScrollIndicatorThumb, top);
        }
        else
        {
            AiScrollIndicatorTrack.Visibility = Visibility.Collapsed;
        }
    }

    private void OnAiGenerationCompleted(string fullResponse)
    {
        if (_isChatGenerationActive)
        {
            _isChatGenerationActive = false;
            return;
        }

        if (IslandPanel != null && IslandPanel.IsInAiMonitorView)
        {
            return;
        }

        _isAiGenerating = false;

        if (IsVoiceConversationVisualActive)
        {
            SyncVoiceConversationVisuals();
            return;
        }

        StopBinaryStreamAnimation();
        SetBinaryStreamAiColor(false);

        // Ensure bubble is open
        EnsureAiResponseBubbleOpen();

        // Prevent duplicating text if already written (e.g. from clarification prompt or prior stream)
        if (!string.IsNullOrWhiteSpace(AiResponseText.Text) &&
            (AiResponseText.Text.Trim().Equals(fullResponse?.Trim(), StringComparison.OrdinalIgnoreCase) ||
             AiResponseText.Text.Trim().EndsWith(fullResponse?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase)))
        {
            _typewriterQueue.Clear();
            _typewriterCompleted = true;
        }
        // If no tokens were streamed before completion, enqueue full response to type out
        else if (string.IsNullOrWhiteSpace(AiResponseText.Text) && _typewriterQueue.Count == 0 && !string.IsNullOrWhiteSpace(fullResponse))
        {
            foreach (char c in fullResponse)
            {
                _typewriterQueue.Enqueue(c);
            }
            if (!_typewriterTimer.IsEnabled)
            {
                _typewriterTimer.Start();
            }
        }

        _typewriterCompleted = true;

        // Transition mascot to Completed state (emerald green #10B981, smiling eye arches ◠ ◠)
        PillMascot.SetAiGenerating(false);
        PillMascot.SetAiState(Orbit.Models.AgentState.Completed, "Complete");

        bool awaiting = IsAwaitingUserInput(fullResponse);
        _isAwaitingVoiceReply = awaiting;

        AiResponseScrollViewer.ScrollToEnd();
        AiResponseBubble.UpdateLayout();
        double completionMinH = awaiting ? 175.0 : 140.0;
        double desiredHeight = Math.Min(260.0, Math.Max(completionMinH, AiResponseBubble.ActualHeight + 52.0));
        Height = desiredHeight;
        UpdateUnifiedIslandGeometry(Width, Height);

        if (_typewriterQueue.Count == 0)
        {
            if (awaiting)
            {
                if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Visible;
                if (ClarificationActionPanel != null) ClarificationActionPanel.Visibility = Visibility.Collapsed;
                _aiDismissTimer?.Stop(); // Auto-dismiss timer paused while awaiting user input!
                StartDialogTimeoutTimer();
                AiResponseBubble.UpdateLayout();
                desiredHeight = Math.Min(260.0, Math.Max(175.0, AiResponseBubble.ActualHeight + 52.0));
                Height = desiredHeight;
                UpdateUnifiedIslandGeometry(Width, Height);
            }
            else
            {
                StopDialogTimeoutTimer();
                if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;
                if (ClarificationActionPanel != null) ClarificationActionPanel.Visibility = Visibility.Collapsed;
                StartAiDismissTimer();
            }
        }
    }

    private void OnAiGenerationFailed(string error)
    {
        if (_isChatGenerationActive)
        {
            _isChatGenerationActive = false;
            return;
        }

        if (IslandPanel != null && IslandPanel.IsInAiMonitorView)
        {
            return;
        }

        _isAiGenerating = false;
        _typewriterCompleted = true;
        _typewriterTimer.Stop();
        _typewriterQueue.Clear();

        if (IsVoiceConversationVisualActive)
        {
            ShowMascotOneLineError(error);
            return;
        }

        StopBinaryStreamAnimation();
        SetBinaryStreamAiColor(false);

        PillMascot.SetAiGenerating(false);
        ShowMascotOneLineError(error);

        // Open bubble to show error message
        EnsureAiResponseBubbleOpen();

        AiResponseText.Text = string.IsNullOrWhiteSpace(error)
            ? "Local AI engine is unavailable. Ensure Ollama is running."
            : error;

        AiResponseBubble.UpdateLayout();
        double desiredHeight = Math.Min(260.0, Math.Max(140.0, AiResponseBubble.ActualHeight + 52.0));
        Height = desiredHeight;
        UpdateUnifiedIslandGeometry(Width, Height);

        StartAiDismissTimer();
    }

    private void OnAiClarificationRequested(CommandIntent intent)
    {
        if (_isChatGenerationActive || (IslandPanel != null && IslandPanel.IsInAiMonitorView)) return;

        _isClarificationActive = true;
        _aiDismissTimer?.Stop();

        EnsureAiResponseBubbleOpen();
        _typewriterTimer.Stop();
        _typewriterQueue.Clear();
        _typewriterCompleted = true;

        string promptText = intent.ClarificationPrompt ?? $"Did you mean {intent.Target}?";
        AiResponseText.Text = promptText;

        // Show voice reply, hide buttons (never show both)
        ClarificationActionPanel.Visibility = Visibility.Collapsed;
        if (AiVoiceReplyPanel != null)
        {
            AiVoiceReplyPanel.Visibility = Visibility.Visible;
        }

        StartDialogTimeoutTimer();

        PillMascot.SetAiGenerating(false);
        PillMascot.SetAiState(Orbit.Models.AgentState.Attention, "Clarifying");

        AiResponseBubble.UpdateLayout();
        double desiredHeight = Math.Min(260.0, Math.Max(175.0, AiResponseBubble.ActualHeight + 52.0));
        Height = desiredHeight;
        UpdateUnifiedIslandGeometry(Width, Height);

        AnimateAiWindowDimensions(targetWidth: 400.0, targetHeight: 175.0);
    }

    private void OnAiClarificationDismissed()
    {
        if (_isChatGenerationActive || (IslandPanel != null && IslandPanel.IsInAiMonitorView)) return;

        _isClarificationActive = false;
        StopDialogTimeoutTimer();
        if (ClarificationActionPanel != null) ClarificationActionPanel.Visibility = Visibility.Collapsed;
        if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;
    }

    private async void OnClarificationYesClicked(object sender, RoutedEventArgs e)
    {
        if (_aiAssistantService == null) return;
        _isClarificationActive = false;
        ClarificationActionPanel.Visibility = Visibility.Collapsed;

        var result = await _aiAssistantService.ConfirmClarificationAsync();
        if (result != null)
        {
            AiResponseText.Text = result.Message;
            StartAiDismissTimer(3500);
        }
        else
        {
            DismissAiResponseBubble();
        }
    }

    private void OnClarificationNoClicked(object sender, RoutedEventArgs e)
    {
        if (_aiAssistantService == null) return;
        _isClarificationActive = false;
        ClarificationActionPanel.Visibility = Visibility.Collapsed;
        _aiAssistantService.RejectClarification();

        // Immediately reactivate microphone / listening mode for clean correction
        DismissAiResponseBubble();
        EnterVoiceMode();
    }

    private bool IsCursorInOrbitArea()
    {
        return IsMouseOver ||
               (AiResponseBubble != null && AiResponseBubble.IsMouseOver) ||
               (MascotContainerGrid != null && MascotContainerGrid.IsMouseOver) ||
               (CollapsedNotchBg != null && CollapsedNotchBg.IsMouseOver);
    }

    private void PauseAiDismissTimer()
    {
        if (_aiDismissTimer != null && _aiDismissTimer.IsEnabled)
        {
            _aiDismissTimer.Stop();
        }
        _aiDismissRemainingMs = AiAutoCollapseDelayMs;
    }

    private void ResumeAiDismissTimerIfCursorOutside()
    {
        if (!_isAiGenerating && _isAiResponseBubbleOpen && !IsCursorInOrbitArea())
        {
            StartAiDismissTimer(AiAutoCollapseDelayMs);
        }
    }

    private void StartAiDismissTimer(int durationMs = AiAutoCollapseDelayMs)
    {
        _dialogTimeoutTimer?.Stop();
        _aiDismissTimer?.Stop();
        _aiDismissRemainingMs = durationMs;

        if (IsCursorInOrbitArea())
        {
            return;
        }

        _aiDismissTargetUtc = DateTime.UtcNow.AddMilliseconds(durationMs);

        _aiDismissTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(durationMs)
        };
        _aiDismissTimer.Tick += (s, e) =>
        {
            _aiDismissTimer.Stop();
            DismissAiResponseBubble();
        };
        _aiDismissTimer.Start();
    }

    private void StartDialogTimeoutTimer(int timeoutSeconds = 5)
    {
        StartAiDismissTimer(timeoutSeconds * 1000);
    }

    private void StopDialogTimeoutTimer()
    {
        _dialogTimeoutTimer?.Stop();
    }

    private void OnAiResponseBubbleMouseEnter(object sender, MouseEventArgs e)
    {
        FlushTypewriterQueue();
        PauseAiDismissTimer();
    }

    private void OnAiResponseBubbleMouseLeave(object sender, MouseEventArgs e)
    {
        ResumeAiDismissTimerIfCursorOutside();
    }

    public void DismissAiResponseBubble()
    {
        _aiDismissTimer?.Stop();
        StopDialogTimeoutTimer();
        _isClarificationActive = false;
        _isAwaitingVoiceReply = false;
        if (ClarificationActionPanel != null) ClarificationActionPanel.Visibility = Visibility.Collapsed;
        if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;
        _aiAssistantService?.RejectClarification();
        _aiAssistantService?.ResetConversation();

        _isAiResponseBubbleOpen = false;
        _isAiGenerating = false;
        _typewriterTimer.Stop();
        _typewriterQueue.Clear();

        // 1. Fade out the AI bubble immediately
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120));
        fadeOut.Completed += (s, e) =>
        {
            AiResponseBubble.Visibility = Visibility.Collapsed;
        };
        AiResponseBubble.BeginAnimation(OpacityProperty, fadeOut);

        // 2. Animate the main island dimensions smoothly back down to collapsed notch size
        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);

        // If window is already at collapsed dimensions or not initialized, just reset idle state immediately
        if (double.IsNaN(Left) || double.IsNaN(Width) || double.IsNaN(Height) ||
            (Math.Abs(Width - CollapsedWidth) < 1.0 && Math.Abs(Height - CollapsedHeight) < 1.0))
        {
            Width = CollapsedWidth;
            Height = CollapsedHeight;
            if (!double.IsNaN(targetLeft)) Left = targetLeft;
            PillMascot.ResetToIdle();
            UpdateCompactNotchGlow(Orbit.Models.AgentState.Idle);
            if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushPurpleNotchOutline;
            if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushPurpleNotchShelf;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var animW = new DoubleAnimation(CollapsedWidth, duration) { EasingFunction = ease };
        var animH = new DoubleAnimation(CollapsedHeight, duration) { EasingFunction = ease };
        var animL = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

        animH.CurrentTimeInvalidated += (s, e) =>
        {
            UpdateUnifiedIslandGeometry(Width, Height);
        };

        animH.Completed += (s, e) =>
        {
            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);

            Width = CollapsedWidth;
            Height = CollapsedHeight;
            Left = targetLeft;

            UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

            PillMascot.ResetToIdle();
            UpdateCompactNotchGlow(Orbit.Models.AgentState.Idle);
            if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushPurpleNotchOutline;
            if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushPurpleNotchShelf;
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, animW);
        BeginAnimation(HeightProperty, animH);
        BeginAnimation(LeftProperty, animL);
    }

    private void OnAiVoiceReplyPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        TriggerVoiceReply();
    }

    private void OnAiVoiceReplyButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        TriggerVoiceReply();
    }

    private void TriggerVoiceReply()
    {
        if (_isVoiceModeActive) return;

        OrbitLogger.Info(LogCategory, "Voice reply button clicked in AI response bubble. Activating voice listening without opening QuickActions.");

        // Stop auto-dismiss timer and hide the reply button while recording
        _aiDismissTimer?.Stop();
        StopDialogTimeoutTimer();
        _isAwaitingVoiceReply = false;
        if (AiVoiceReplyPanel != null) AiVoiceReplyPanel.Visibility = Visibility.Collapsed;

        // Activate existing voice-listening flow directly
        EnterVoiceMode();
    }

    private static bool IsAwaitingUserInput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();

        // Direct question mark at the end or inside trailing quotes/parentheses
        if (trimmed.EndsWith('?') || trimmed.EndsWith("?\"") || trimmed.EndsWith("?')") || trimmed.EndsWith("?`"))
        {
            return true;
        }

        // Check if the last sentence or line ends with a question mark
        var lines = trimmed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > 0 && lines[^1].Trim().EndsWith('?'))
        {
            return true;
        }

        var sentences = trimmed.Split(new[] { '.', '!', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (sentences.Length > 0 && sentences[^1].Trim().EndsWith('?'))
        {
            return true;
        }

        return false;
    }

    private void AnimateAiWindowDimensions(double targetWidth, double targetHeight)
    {
        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, targetWidth, TopMargin);

        var duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = targetWidth;
        if (double.IsNaN(Height)) Height = targetHeight;

        var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

        heightAnim.Completed += (s, e) =>
        {
            Width = targetWidth;
            Height = targetHeight;
            Left = targetLeft;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);

            UpdateUnifiedIslandGeometry(targetWidth, targetHeight);
            _overlayService.ReapplyTopmost(_hwnd);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
        BeginAnimation(LeftProperty, leftAnim);
    }

    private void SetBinaryStreamAiColor(bool isAiGreen)
    {
        if (BinaryStreamGlow != null)
        {
            BinaryStreamGlow.Color = isAiGreen
                ? System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81)
                : System.Windows.Media.Color.FromRgb(0xA8, 0x55, 0xF7);
        }

        if (BinaryStreamOverlay == null) return;

        var greenBrushes = new[]
        {
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x05, 0x96, 0x69)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x34, 0xD3, 0x99)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6E, 0xE7, 0xB7)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA7, 0xF3, 0xD0))
        };
        var purpleBrushes = new[]
        {
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7C, 0x3A, 0xED)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA8, 0x55, 0xF7)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0xD5, 0xFF)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6B, 0x46, 0xC1)),
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x84, 0xFC))
        };

        var palette = isAiGreen ? greenBrushes : purpleBrushes;
        int idx = 0;
        foreach (var child in BinaryStreamOverlay.Children)
        {
            if (child is System.Windows.Controls.TextBlock tb)
            {
                foreach (var inline in tb.Inlines)
                {
                    if (inline is System.Windows.Documents.Run run)
                    {
                        run.Foreground = palette[idx % palette.Length];
                        idx++;
                    }
                }
            }
        }
    }

    #endregion

    #region Desktop Annotation Toolbar Mode

    private void OnQuickAnnotationClicked(object sender, RoutedEventArgs e)
    {
        if (_isAnnotationModeActive || _isVoiceModeActive || _isFileDockTransitioning || _isHoverCollapsing || _isTransitioningToFullExpand)
        {
            return;
        }

        OrbitLogger.Info(LogCategory, "Quick Actions annotation button clicked. Activating Annotation Toolbar mode.");
        EnterAnnotationToolbarMode();
    }

    /// <summary>
    /// Enters In-Place Desktop Annotation Toolbar Mode inside the horizontally expanded dynamic island.
    /// Fades out standard quick actions and expands width to 385 DIP while keeping height at 44 DIP.
    /// </summary>
    public void EnterAnnotationToolbarMode()
    {
        if (_isAnnotationModeActive || _isHoverCollapsing || _isTransitioningToFullExpand) return;

        // If File Dock is open, close it cleanly first
        if (_isFileDockOpen)
        {
            CloseFileDock(toQuickActions: true);
        }

        _isAnnotationModeActive = true;
        _isAnnotationToolbarTucked = false;
        if (BtnTuckedAnnotationRestore != null)
        {
            BtnTuckedAnnotationRestore.Visibility = Visibility.Collapsed;
            BtnTuckedAnnotationRestore.Opacity = 0.0;
            BtnTuckedAnnotationRestore.IsHitTestVisible = false;
        }
        InstallAnnotationKeyboardHook();
        CancelCollapseDelay();
        CancelHoverTimer();

        // 1. Reset tool selection to Cursor by default
        SelectAnnotationTool(AnnotationToolMode.Cursor);

        // 1b. Launch fullscreen desktop annotation overlay window
        try
        {
            if (_annotationOverlayWindow == null)
            {
                _annotationOverlayWindow = new Orbit.UI.DesktopAnnotationOverlayWindow(_hwnd);
                _annotationOverlayWindow.IsOverToolbarOrPaletteFunc = IsPointOverOrbitUI;
                _annotationOverlayWindow.DismissPopupsAction = DismissAnnotationPopups;
                _annotationOverlayWindow.RequestCursorModeAction = () =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (_isAnnotationModeActive && _currentAnnotationTool != AnnotationToolMode.Cursor)
                        {
                            OrbitLogger.Info(LogCategory, "Right-click auto-switching to Cursor mode.");
                            SelectAnnotationTool(AnnotationToolMode.Cursor);
                        }
                    });
                };
                _annotationOverlayWindow.Show();
                _annotationOverlayWindow.SetTool(_currentAnnotationTool);
                _annotationOverlayWindow.SetPenColor(_currentAnnotationColor);
                _annotationOverlayWindow.SetStrokeWidth(_currentStrokeWidth);

                EnsureOverlayZOrder();
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to launch DesktopAnnotationOverlayWindow: {ex.Message}");
        }

        // 2. Hide mascot eyes
        PillMascot.GracefullyCloseEyes(TimeSpan.FromMilliseconds(180));
        if (MascotContainerGrid.Visibility == Visibility.Visible)
        {
            var mascotFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140));
            MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeOut);
        }

        // 3. Smoothly fade out standard quick action buttons
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
        fadeOut.Completed += (s, e) =>
        {
            StandardQuickActionsPanel.Visibility = Visibility.Collapsed;
            StandardQuickActionsPanel.IsHitTestVisible = false;

            // Reveal AnnotationToolbarPanel
            AnnotationToolbarPanel.Visibility = Visibility.Visible;
            AnnotationToolbarPanel.IsHitTestVisible = true;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140));
            AnnotationToolbarPanel.BeginAnimation(OpacityProperty, fadeIn);
        };
        StandardQuickActionsPanel.BeginAnimation(OpacityProperty, fadeOut);

        // 4. Smoothly animate window dimensions horizontally to AnnotationToolbarWidth (385 DIP)
        var primary = _monitorService.GetPrimaryMonitor();
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, AnnotationToolbarWidth, TopMargin);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = CollapsedWidth;
        if (double.IsNaN(Height)) Height = CollapsedHeight;

        var duration = TimeSpan.FromMilliseconds(240);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var widthAnim = new DoubleAnimation(AnnotationToolbarWidth, duration) { EasingFunction = ease };
        var heightAnim = new DoubleAnimation(AnnotationToolbarHeight, duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
        var barWidthAnim = new DoubleAnimation(AnnotationToolbarWidth, duration) { EasingFunction = ease };
        var barHeightAnim = new DoubleAnimation(AnnotationToolbarHeight, duration) { EasingFunction = ease };

        widthAnim.Completed += (s, e) =>
        {
            Width = AnnotationToolbarWidth;
            Height = AnnotationToolbarHeight;
            Left = targetLeft;
            QuickActionsBar.Width = AnnotationToolbarWidth;
            QuickActionsBar.Height = AnnotationToolbarHeight;

            BeginAnimation(WidthProperty, null);
            BeginAnimation(HeightProperty, null);
            BeginAnimation(LeftProperty, null);
            QuickActionsBar.BeginAnimation(WidthProperty, null);
            QuickActionsBar.BeginAnimation(HeightProperty, null);

            UpdateUnifiedIslandGeometry(AnnotationToolbarWidth, AnnotationToolbarHeight);
            EnsureOverlayZOrder();
            OrbitLogger.Info(LogCategory, "Annotation toolbar horizontally expanded successfully.");
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(HeightProperty, heightAnim);
        BeginAnimation(LeftProperty, leftAnim);
        QuickActionsBar.BeginAnimation(WidthProperty, barWidthAnim);
        QuickActionsBar.BeginAnimation(HeightProperty, barHeightAnim);
    }

    /// <summary>
    /// Exits Annotation Toolbar Mode and either restores the standard Quick Actions tray
    /// or transitions directly back to the collapsed mascot pill.
    /// </summary>
    public void ExitAnnotationToolbarMode(bool returnToQuickActions = true, bool immediate = false)
    {
        if (!_isAnnotationModeActive) return;
        _isAnnotationModeActive = false;
        _isAnnotationToolbarTucked = false;

        UninstallAnnotationKeyboardHook();

        if (BtnTuckedAnnotationRestore != null)
        {
            BtnTuckedAnnotationRestore.Visibility = Visibility.Collapsed;
            BtnTuckedAnnotationRestore.Opacity = 0.0;
            BtnTuckedAnnotationRestore.IsHitTestVisible = false;
        }

        if (AnnotationToastBorder != null)
        {
            AnnotationToastBorder.Visibility = Visibility.Collapsed;
            AnnotationToastBorder.Opacity = 0.0;
        }

        if (AnnotationColorPalettePopup != null)
        {
            AnnotationColorPalettePopup.IsOpen = false;
        }

        if (AnnotationStrokeWidthPopup != null)
        {
            AnnotationStrokeWidthPopup.IsOpen = false;
        }

        if (_annotationOverlayWindow != null)
        {
            try
            {
                _annotationOverlayWindow.ClearAllStrokes();
                _annotationOverlayWindow.Close();
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to close annotation overlay: {ex.Message}");
            }
            _annotationOverlayWindow = null;
            EnsureOverlayZOrder();
        }

        OrbitLogger.Info(LogCategory, $"Exiting annotation toolbar mode (returnToQuickActions={returnToQuickActions}, immediate={immediate}).");

        if (immediate)
        {
            AnnotationToolbarPanel.BeginAnimation(OpacityProperty, null);
            AnnotationToolbarPanel.Visibility = Visibility.Collapsed;
            AnnotationToolbarPanel.Opacity = 0.0;
            AnnotationToolbarPanel.IsHitTestVisible = false;

            if (returnToQuickActions)
            {
                StandardQuickActionsPanel.BeginAnimation(OpacityProperty, null);
                StandardQuickActionsPanel.Visibility = Visibility.Visible;
                StandardQuickActionsPanel.Opacity = 1.0;
                StandardQuickActionsPanel.IsHitTestVisible = true;

                Width = QuickActionsWidth;
                Height = QuickActionsHeight;
                QuickActionsBar.Width = QuickActionsWidth;
                QuickActionsBar.Height = QuickActionsHeight;
                var primary = _monitorService.GetPrimaryMonitor();
                var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, QuickActionsWidth, TopMargin);
                Left = targetLeft;
                UpdateUnifiedIslandGeometry(QuickActionsWidth, QuickActionsHeight);
            }
            else
            {
                Width = CollapsedWidth;
                Height = CollapsedHeight;
                QuickActionsBar.Width = QuickActionsWidth;
                QuickActionsBar.Height = QuickActionsHeight;
                QuickActionsBar.Visibility = Visibility.Collapsed;
                QuickActionsBar.Opacity = 0.0;
                QuickActionsBar.IsHitTestVisible = false;

                PositionAtTopCenter(CollapsedWidth);
                UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

                MascotContainerGrid.BeginAnimation(OpacityProperty, null);
                MascotContainerGrid.Visibility = Visibility.Visible;
                MascotContainerGrid.Opacity = 1.0;
                MascotContainerGrid.IsHitTestVisible = true;
                PillMascot.RestoreNormalEyes(TimeSpan.Zero);
            }
            return;
        }

        if (returnToQuickActions)
        {
            // Cross-fade back to StandardQuickActionsPanel
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
            fadeOut.Completed += (s, e) =>
            {
                AnnotationToolbarPanel.Visibility = Visibility.Collapsed;
                AnnotationToolbarPanel.IsHitTestVisible = false;

                StandardQuickActionsPanel.Visibility = Visibility.Visible;
                StandardQuickActionsPanel.IsHitTestVisible = true;

                var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140));
                StandardQuickActionsPanel.BeginAnimation(OpacityProperty, fadeIn);
            };
            AnnotationToolbarPanel.BeginAnimation(OpacityProperty, fadeOut);

            // Animate width to QuickActionsWidth (200) and height to QuickActionsHeight (96)
            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, QuickActionsWidth, TopMargin);

            if (double.IsNaN(Left)) Left = targetLeft;
            if (double.IsNaN(Width)) Width = AnnotationToolbarWidth;
            if (double.IsNaN(Height)) Height = AnnotationToolbarHeight;

            ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);

            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            var widthAnim = new DoubleAnimation(QuickActionsWidth, duration) { EasingFunction = ease };
            var heightAnim = new DoubleAnimation(QuickActionsHeight, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
            var barWidthAnim = new DoubleAnimation(QuickActionsWidth, duration) { EasingFunction = ease };
            var barHeightAnim = new DoubleAnimation(QuickActionsHeight, duration) { EasingFunction = ease };

            widthAnim.Completed += (s, e) =>
            {
                Width = QuickActionsWidth;
                Height = QuickActionsHeight;
                Left = targetLeft;
                QuickActionsBar.Width = QuickActionsWidth;
                QuickActionsBar.Height = QuickActionsHeight;

                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);
                QuickActionsBar.BeginAnimation(WidthProperty, null);
                QuickActionsBar.BeginAnimation(HeightProperty, null);

                ArrangeSemicircularToolbar(QuickActionsWidth, QuickActionsHeight);
                UpdateUnifiedIslandGeometry(QuickActionsWidth, QuickActionsHeight);
                EnsureOverlayZOrder();
                OrbitLogger.Info(LogCategory, "Restored Standard Quick Actions bar from Annotation mode.");
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(HeightProperty, heightAnim);
            BeginAnimation(LeftProperty, leftAnim);
            QuickActionsBar.BeginAnimation(WidthProperty, barWidthAnim);
            QuickActionsBar.BeginAnimation(HeightProperty, barHeightAnim);
        }
        else
        {
            // Transition directly back to compact mascot
            _isHoverCollapsing = true;
            _isQuickActionsOpen = false;

            QuickActionsBar.IsHitTestVisible = false;
            var actionsFadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(100));
            QuickActionsBar.BeginAnimation(OpacityProperty, actionsFadeOut);

            var primary = _monitorService.GetPrimaryMonitor();
            var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);

            if (double.IsNaN(Left)) Left = targetLeft;
            if (double.IsNaN(Width)) Width = CollapsedWidth;
            if (double.IsNaN(Height)) Height = CollapsedHeight;

            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            var widthAnim = new DoubleAnimation(CollapsedWidth, duration) { EasingFunction = ease };
            var heightAnim = new DoubleAnimation(CollapsedHeight, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };

            MascotContainerGrid.Visibility = Visibility.Visible;
            if (_currentAgentState == Orbit.Models.AgentState.Idle && !PillMascot.IsHoldingDoneState)
            {
                PillMascot.RestoreNormalEyes(TimeSpan.FromMilliseconds(180));
            }
            var mascotFadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                BeginTime = TimeSpan.FromMilliseconds(60),
                EasingFunction = ease
            };
            MascotContainerGrid.BeginAnimation(OpacityProperty, mascotFadeIn);

            widthAnim.Completed += (s, e) =>
            {
                Width = CollapsedWidth;
                Height = CollapsedHeight;
                Left = targetLeft;
                QuickActionsBar.Width = QuickActionsWidth;

                BeginAnimation(WidthProperty, null);
                BeginAnimation(HeightProperty, null);
                BeginAnimation(LeftProperty, null);

                UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

                QuickActionsBar.Visibility = Visibility.Collapsed;
                QuickActionsBar.Opacity = 0.0;
                AnnotationToolbarPanel.Visibility = Visibility.Collapsed;
                StandardQuickActionsPanel.Visibility = Visibility.Visible;
                StandardQuickActionsPanel.Opacity = 1.0;

                MascotContainerGrid.IsHitTestVisible = true;
                MascotContainerGrid.Opacity = 1.0;

                _isHoverCollapsing = false;
                _isHovering = false;

                EnsureOverlayZOrder();
                OrbitLogger.Info(LogCategory, "Annotation mode cleanly collapsed back to normal mascot.");
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(HeightProperty, heightAnim);
            BeginAnimation(LeftProperty, leftAnim);
        }
    }

    private void OnAnnotateBackClicked(object sender, RoutedEventArgs e)
    {
        DismissAnnotationPopups();
        ExitAnnotationToolbarMode(returnToQuickActions: true);
    }

    private void OnAnnotateCursorClicked(object sender, RoutedEventArgs e)
    {
        DismissAnnotationPopups();
        SelectAnnotationTool(AnnotationToolMode.Cursor);
    }

    private void OnAnnotatePenClicked(object sender, RoutedEventArgs e)
    {
        DismissAnnotationPopups();
        SelectAnnotationTool(AnnotationToolMode.Pen);
    }

    private void OnAnnotateEraserClicked(object sender, RoutedEventArgs e)
    {
        DismissAnnotationPopups();
        SelectAnnotationTool(AnnotationToolMode.Eraser);
    }

    private void OnAnnotateClearClicked(object sender, RoutedEventArgs e)
    {
        DismissAnnotationPopups();
        _annotationOverlayWindow?.ClearAllStrokes();
        OrbitLogger.Info(LogCategory, "Annotation Clear All clicked.");
    }

    private async void OnAnnotateSaveClicked(object sender, RoutedEventArgs e)
    {
        DismissAnnotationPopups();
        await CaptureAnnotationScreenshotAsync();
    }

    private void OnAnnotateTuckClicked(object sender, RoutedEventArgs e)
    {
        TuckAnnotationToolbar(true);
    }

    private void OnTuckedAnnotationRestoreClicked(object sender, RoutedEventArgs e)
    {
        TuckAnnotationToolbar(false);
    }

    private void OnTuckedAnnotationRestoreMouseEnter(object sender, MouseEventArgs e)
    {
        TuckAnnotationToolbar(false);
    }

    public void TuckAnnotationToolbar(bool tuck)
    {
        if (!_isAnnotationModeActive || _isAnnotationToolbarTucked == tuck) return;
        _isAnnotationToolbarTucked = tuck;

        if (AnnotationColorPalettePopup != null)
        {
            AnnotationColorPalettePopup.IsOpen = false;
        }

        if (AnnotationStrokeWidthPopup != null)
        {
            AnnotationStrokeWidthPopup.IsOpen = false;
        }

        var primary = _monitorService.GetPrimaryMonitor();
        double targetWidth = tuck ? TuckedToolbarWidth : AnnotationToolbarWidth;
        var (targetLeft, topY) = _monitorService.GetTopCenterPosition(primary, targetWidth, TopMargin);

        if (double.IsNaN(Left)) Left = targetLeft;
        if (double.IsNaN(Width)) Width = targetWidth;

        var duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        if (tuck)
        {
            // Fade out full toolbar panel
            AnnotationToolbarPanel.BeginAnimation(OpacityProperty, null);
            AnnotationToolbarPanel.Visibility = Visibility.Collapsed;
            AnnotationToolbarPanel.Opacity = 0.0;
            AnnotationToolbarPanel.IsHitTestVisible = false;

            // Animate width to tucked width
            if (double.IsNaN(Left)) Left = targetLeft;
            if (double.IsNaN(Width)) Width = targetWidth;
            if (double.IsNaN(Height)) Height = AnnotationToolbarHeight;

            var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
            var barWidthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };

            widthAnim.Completed += (s, e) =>
            {
                Width = targetWidth;
                Height = AnnotationToolbarHeight;
                Left = targetLeft;
                QuickActionsBar.Width = targetWidth;
                QuickActionsBar.Height = AnnotationToolbarHeight;
                BeginAnimation(WidthProperty, null);
                BeginAnimation(LeftProperty, null);
                QuickActionsBar.BeginAnimation(WidthProperty, null);

                UpdateUnifiedIslandGeometry(targetWidth, AnnotationToolbarHeight);
                EnsureOverlayZOrder();

                // Reveal tucked restore button
                if (BtnTuckedAnnotationRestore != null)
                {
                    BtnTuckedAnnotationRestore.Visibility = Visibility.Visible;
                    BtnTuckedAnnotationRestore.Opacity = 1.0;
                    BtnTuckedAnnotationRestore.IsHitTestVisible = true;
                }
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(LeftProperty, leftAnim);
            QuickActionsBar.BeginAnimation(WidthProperty, barWidthAnim);
            OrbitLogger.Info(LogCategory, "Annotation toolbar tucked away.");
        }
        else
        {
            // Hide tucked restore button
            if (BtnTuckedAnnotationRestore != null)
            {
                BtnTuckedAnnotationRestore.Visibility = Visibility.Collapsed;
                BtnTuckedAnnotationRestore.Opacity = 0.0;
                BtnTuckedAnnotationRestore.IsHitTestVisible = false;
            }

            // Animate width back to full toolbar width
            if (double.IsNaN(Left)) Left = targetLeft;
            if (double.IsNaN(Width)) Width = targetWidth;
            if (double.IsNaN(Height)) Height = AnnotationToolbarHeight;

            var widthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(targetLeft, duration) { EasingFunction = ease };
            var barWidthAnim = new DoubleAnimation(targetWidth, duration) { EasingFunction = ease };

            widthAnim.Completed += (s, e) =>
            {
                Width = targetWidth;
                Height = AnnotationToolbarHeight;
                Left = targetLeft;
                QuickActionsBar.Width = targetWidth;
                QuickActionsBar.Height = AnnotationToolbarHeight;
                BeginAnimation(WidthProperty, null);
                BeginAnimation(LeftProperty, null);
                QuickActionsBar.BeginAnimation(WidthProperty, null);

                UpdateUnifiedIslandGeometry(targetWidth, AnnotationToolbarHeight);
                EnsureOverlayZOrder();

                // Reveal full toolbar panel
                AnnotationToolbarPanel.Visibility = Visibility.Visible;
                AnnotationToolbarPanel.Opacity = 1.0;
                AnnotationToolbarPanel.IsHitTestVisible = true;
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(LeftProperty, leftAnim);
            QuickActionsBar.BeginAnimation(WidthProperty, barWidthAnim);
            OrbitLogger.Info(LogCategory, "Annotation toolbar restored from tucked state.");
        }
    }

    /// <summary>
    /// Captures the full screen combining underlying windows and annotation ink strokes,
    /// excluding the ORBIT dynamic island toolbar. Saves to Pictures\ORBIT Screenshots and copies to Clipboard.
    /// </summary>
    public async Task<string?> CaptureAnnotationScreenshotAsync()
    {
        try
        {
            OrbitLogger.Info(LogCategory, "Starting annotation screenshot capture.");

            // 1. Temporarily hide MainWindow and Palette popup
            bool paletteWasOpen = AnnotationColorPalettePopup != null && AnnotationColorPalettePopup.IsOpen;
            if (paletteWasOpen)
            {
                AnnotationColorPalettePopup.IsOpen = false;
            }

            double previousOpacity = Opacity;
            Opacity = 0.0;

            // Wait a brief frame so DWM composites the desktop without MainWindow
            await Task.Delay(50);

            // Determine virtual screen bounds (spans all connected monitors)
            int left = (int)SystemParameters.VirtualScreenLeft;
            int top = (int)SystemParameters.VirtualScreenTop;
            int width = Math.Max(1, (int)SystemParameters.VirtualScreenWidth);
            int height = Math.Max(1, (int)SystemParameters.VirtualScreenHeight);

            using var bitmap = new System.Drawing.Bitmap(width, height);
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                try
                {
                    g.CopyFromScreen(left, top, 0, 0, new System.Drawing.Size(width, height), System.Drawing.CopyPixelOperation.SourceCopy);
                }
                catch (Exception screenEx)
                {
                    OrbitLogger.Warn(LogCategory, $"CopyFromScreen headless fallback: {screenEx.Message}");
                    g.Clear(System.Drawing.Color.FromArgb(20, 20, 30));
                }
            }

            void RunOnUi(Action act)
            {
                if (Dispatcher.CheckAccess()) act();
                else Dispatcher.Invoke(act);
            }

            // Restore MainWindow visibility on UI thread
            RunOnUi(() =>
            {
                Opacity = previousOpacity;
                if (paletteWasOpen && AnnotationColorPalettePopup != null)
                {
                    AnnotationColorPalettePopup.IsOpen = true;
                }
                _annotationOverlayWindow?.TriggerShutterFlash();
            });

            // 2. Determine target save file path
            string picturesDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            string screenshotsDir = Path.Combine(picturesDir, "ORBIT Screenshots");
            Directory.CreateDirectory(screenshotsDir);

            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string fileName = $"ORBIT_Annotation_{timestamp}.png";
            string filePath = Path.Combine(screenshotsDir, fileName);

            int suffix = 1;
            while (File.Exists(filePath))
            {
                filePath = Path.Combine(screenshotsDir, $"ORBIT_Annotation_{timestamp}_{suffix++}.png");
            }

            // 3. Save composited bitmap as PNG
            bitmap.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
            OrbitLogger.Info(LogCategory, $"Annotation screenshot saved to: {filePath}");

            // 4. Copy actual image data to Windows Clipboard on UI/STA thread
            try
            {
                using var ms = new MemoryStream();
                bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;

                RunOnUi(() =>
                {
                    var bitmapImage = new System.Windows.Media.Imaging.BitmapImage();
                    bitmapImage.BeginInit();
                    bitmapImage.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bitmapImage.StreamSource = ms;
                    bitmapImage.EndInit();
                    bitmapImage.Freeze();

                    System.Windows.Clipboard.SetImage(bitmapImage);
                    OrbitLogger.Info(LogCategory, "Annotation screenshot copied to Windows clipboard.");
                });
            }
            catch (Exception clipEx)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to copy screenshot to clipboard: {clipEx.Message}");
            }

            // 5. Show toast notification on the dynamic island
            RunOnUi(() => ShowAnnotationToast("Screenshot saved & copied!"));

            return filePath;
        }
        catch (Exception ex)
        {
            void RunOnUi(Action act)
            {
                if (Dispatcher.CheckAccess()) act();
                else Dispatcher.Invoke(act);
            }

            RunOnUi(() =>
            {
                Opacity = 1.0;
                ShowAnnotationToast("Failed to save screenshot", isError: true);
            });
            OrbitLogger.Error(LogCategory, $"Failed to capture annotation screenshot: {ex.Message}");
            return null;
        }
    }

    private CancellationTokenSource? _annotationToastCts;

    public void ShowAnnotationToast(string message, bool isError = false)
    {
        if (AnnotationToastBorder == null || TxtAnnotationToast == null) return;

        _annotationToastCts?.Cancel();
        _annotationToastCts = new CancellationTokenSource();
        var ct = _annotationToastCts.Token;

        TxtAnnotationToast.Text = message;
        if (isError)
        {
            AnnotationToastBorder.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0xF4, 0x3F, 0x5E));
            TxtAnnotationToast.Foreground = new SolidColorBrush(MediaColor.FromRgb(0xFB, 0x71, 0x85));
        }
        else
        {
            AnnotationToastBorder.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(0x4A, 0xDE, 0x80));
            TxtAnnotationToast.Foreground = new SolidColorBrush(MediaColor.FromRgb(0x4A, 0xDE, 0x80));
        }

        AnnotationToastBorder.Visibility = Visibility.Visible;
        AnnotationToastBorder.Opacity = 1.0;

        Task.Delay(2400, ct).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Dispatcher.InvokeAsync(() =>
            {
                var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200));
                fadeOut.Completed += (s, e) =>
                {
                    AnnotationToastBorder.Visibility = Visibility.Collapsed;
                };
                AnnotationToastBorder.BeginAnimation(OpacityProperty, fadeOut);
            });
        }, TaskScheduler.Default);
    }

    private void ShowAnnotationHideConfirmation()
    {
        _isConfirmHideDialogOpen = true;
        try
        {
            OrbitLogger.Info(LogCategory, "Showing annotation hide confirmation dialog.");
            var dialog = new Orbit.UI.AnnotationConfirmHideDialog();
            dialog.Owner = this;
            bool? result = dialog.ShowDialog();

            if (result == true)
            {
                OrbitLogger.Info(LogCategory, "User confirmed clearing annotations and hiding ORBIT.");
                ExitAnnotationToolbarMode(returnToQuickActions: false, immediate: true);
                _lifecycleService.Hide();
            }
            else
            {
                OrbitLogger.Info(LogCategory, "User cancelled hide request. Continuing annotation session.");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to show hide confirmation dialog: {ex.Message}");
        }
        finally
        {
            _isConfirmHideDialogOpen = false;
        }
    }

    private IntPtr _keyboardHook = IntPtr.Zero;
    private NativeMethods.LowLevelKeyboardProc? _keyboardProc;

    private void InstallAnnotationKeyboardHook()
    {
        if (_keyboardHook != IntPtr.Zero) return;

        try
        {
            _keyboardProc = LowLevelKeyboardCallback;
            using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
            using var currentModule = currentProcess.MainModule;
            var moduleHandle = NativeMethods.GetModuleHandle(currentModule?.ModuleName);

            _keyboardHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_KEYBOARD_LL,
                _keyboardProc,
                moduleHandle,
                0);

            OrbitLogger.Info(LogCategory, $"Scoped annotation keyboard hook installed (Hook=0x{_keyboardHook.ToInt64():X}).");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to install annotation keyboard hook: {ex.Message}");
        }
    }

    private void UninstallAnnotationKeyboardHook()
    {
        if (_keyboardHook == IntPtr.Zero) return;

        try
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            OrbitLogger.Info(LogCategory, "Scoped annotation keyboard hook uninstalled.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to uninstall annotation keyboard hook: {ex.Message}");
        }
        finally
        {
            _keyboardHook = IntPtr.Zero;
            _keyboardProc = null;
        }
    }

    private IntPtr LowLevelKeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)NativeMethods.WM_KEYDOWN || wParam == (IntPtr)NativeMethods.WM_SYSKEYDOWN))
        {
            int vkCode = Marshal.ReadInt32(lParam);
            if (vkCode == NativeMethods.VK_ESCAPE && _isAnnotationModeActive)
            {
                OrbitLogger.Info(LogCategory, "Global Escape key pressed during annotation mode.");
                Dispatcher.InvokeAsync(() =>
                {
                    if (AnnotationStrokeWidthPopup != null && AnnotationStrokeWidthPopup.IsOpen)
                    {
                        AnnotationStrokeWidthPopup.IsOpen = false;
                        return;
                    }
                    if (AnnotationColorPalettePopup != null && AnnotationColorPalettePopup.IsOpen)
                    {
                        AnnotationColorPalettePopup.IsOpen = false;
                        return;
                    }
                    if (_isAnnotationModeActive)
                    {
                        ExitAnnotationToolbarMode(returnToQuickActions: false, immediate: false);
                    }
                });
                return (IntPtr)1; // Consume Escape key
            }
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void SelectAnnotationTool(AnnotationToolMode mode)
    {
        _currentAnnotationTool = mode;
        UpdateAnnotationToolVisuals();

        // Subtle animation when switching tools
        if (mode == AnnotationToolMode.Cursor)
            AnimateToolButtonSelection(BorderAnnotateCursorBg);
        else if (mode == AnnotationToolMode.Pen)
            AnimateToolButtonSelection(BorderAnnotatePenBg);
        else if (mode == AnnotationToolMode.Eraser)
            AnimateToolButtonSelection(BorderAnnotateEraserBg);

        _annotationOverlayWindow?.SetTool(mode);

        OrbitLogger.Info(LogCategory, $"Annotation tool selected: {mode}");
    }

    private void AnimateToolButtonSelection(Border? border)
    {
        if (border == null) return;
        if (border.RenderTransform is not ScaleTransform)
        {
            border.RenderTransformOrigin = new Point(0.5, 0.5);
            border.RenderTransform = new ScaleTransform(1.0, 1.0);
        }
        var scaleAnim = new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        border.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        border.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void UpdateAnnotationToolVisuals()
    {
        // 1. Cursor / Select Tool
        // Unselected: neutral circular tonal container (#2B2930), light icon.
        // Selected: tonal container highlight (#4A4458) with lavender accent.
        bool isCursor = _currentAnnotationTool == AnnotationToolMode.Cursor;
        if (BorderAnnotateCursorBg != null)
        {
            BorderAnnotateCursorBg.Background = isCursor
                ? new SolidColorBrush(MediaColor.FromRgb(0x4A, 0x44, 0x58))
                : new SolidColorBrush(MediaColor.FromRgb(0x2B, 0x29, 0x30));
            BorderAnnotateCursorBg.BorderBrush = Brushes.Transparent;
            BorderAnnotateCursorBg.BorderThickness = new Thickness(0);
            BorderAnnotateCursorBg.Effect = null;
        }
        if (IconAnnotateCursor != null)
        {
            IconAnnotateCursor.Fill = isCursor
                ? new SolidColorBrush(MediaColor.FromRgb(0x38, 0xBD, 0xF8))
                : Brushes.Transparent;
            IconAnnotateCursor.Stroke = isCursor
                ? new SolidColorBrush(MediaColor.FromRgb(0x38, 0xBD, 0xF8))
                : Brushes.White;
            IconAnnotateCursor.Effect = isCursor
                ? new System.Windows.Media.Effects.DropShadowEffect { Color = MediaColor.FromRgb(0x38, 0xBD, 0xF8), BlurRadius = 4, ShadowDepth = 0, Opacity = 0.5 }
                : null;
        }

        // 2. Pen Tool
        // Unselected: neutral circular container (#2B2930) with light outline icon.
        // Selected: filled Material 3 lavender container (#D0BCFF) with dark charcoal icon (#1D1B20).
        bool isPen = _currentAnnotationTool == AnnotationToolMode.Pen;
        if (BorderAnnotatePenBg != null)
        {
            BorderAnnotatePenBg.Background = isPen
                ? new SolidColorBrush(MediaColor.FromRgb(0xD0, 0xBC, 0xFF))
                : new SolidColorBrush(MediaColor.FromRgb(0x2B, 0x29, 0x30));
            BorderAnnotatePenBg.BorderBrush = Brushes.Transparent;
            BorderAnnotatePenBg.BorderThickness = new Thickness(0);
            BorderAnnotatePenBg.Effect = null;
        }
        if (IconAnnotatePen != null)
        {
            IconAnnotatePen.Stroke = Brushes.White;
            IconAnnotatePen.Fill = isPen
                ? new SolidColorBrush(_currentAnnotationColor)
                : Brushes.Transparent;
            IconAnnotatePen.Effect = isPen
                ? new System.Windows.Media.Effects.DropShadowEffect { Color = _currentAnnotationColor, BlurRadius = 4, ShadowDepth = 0, Opacity = 0.5 }
                : null;
        }

        // 3. Eraser Tool
        // Unselected: neutral circular container (#2B2930) with light outline icon.
        // Selected: filled tonal container (#4A4458) with white icon.
        bool isEraser = _currentAnnotationTool == AnnotationToolMode.Eraser;
        if (BorderAnnotateEraserBg != null)
        {
            BorderAnnotateEraserBg.Background = isEraser
                ? new SolidColorBrush(MediaColor.FromRgb(0x4A, 0x44, 0x58))
                : new SolidColorBrush(MediaColor.FromRgb(0x2B, 0x29, 0x30));
            BorderAnnotateEraserBg.BorderBrush = Brushes.Transparent;
            BorderAnnotateEraserBg.BorderThickness = new Thickness(0);
            BorderAnnotateEraserBg.Effect = null;
        }
        if (IconAnnotateEraser != null)
        {
            IconAnnotateEraser.Fill = isEraser ? Brushes.White : Brushes.Transparent;
            IconAnnotateEraser.Stroke = isEraser
                ? new SolidColorBrush(MediaColor.FromRgb(0xD0, 0xBC, 0xFF))
                : Brushes.White;
            IconAnnotateEraser.Effect = isEraser
                ? new System.Windows.Media.Effects.DropShadowEffect { Color = MediaColor.FromRgb(0xFF, 0xFF, 0xFF), BlurRadius = 4, ShadowDepth = 0, Opacity = 0.5 }
                : null;
        }

        // 4. Stroke Width Selector Visuals
        UpdateStrokeWidthVisuals();

        // 5. Update Current Color Swatch in compatibility container
        if (BorderCurrentColorSwatch != null)
        {
            BorderCurrentColorSwatch.Background = new SolidColorBrush(_currentAnnotationColor);
        }
        if (GlowCurrentColorSwatch != null)
        {
            GlowCurrentColorSwatch.Color = _currentAnnotationColor;
        }
    }

    private void OnAnnotateToolButtonMouseEnter(object sender, MouseEventArgs e)
    {
        var hoverBrush = new SolidColorBrush(MediaColor.FromArgb(0x25, 0xFF, 0xFF, 0xFF));
        if (ReferenceEquals(sender, BtnAnnotateCursor) && _currentAnnotationTool != AnnotationToolMode.Cursor && BorderAnnotateCursorBg != null)
            BorderAnnotateCursorBg.Background = hoverBrush;
        else if (ReferenceEquals(sender, BtnAnnotatePen) && _currentAnnotationTool != AnnotationToolMode.Pen && BorderAnnotatePenBg != null)
            BorderAnnotatePenBg.Background = hoverBrush;
        else if (ReferenceEquals(sender, BtnAnnotateEraser) && _currentAnnotationTool != AnnotationToolMode.Eraser && BorderAnnotateEraserBg != null)
            BorderAnnotateEraserBg.Background = hoverBrush;
        else if (ReferenceEquals(sender, BtnAnnotateStrokeWidth) && BorderAnnotateStrokeWidthBg != null)
            BorderAnnotateStrokeWidthBg.Background = hoverBrush;
    }

    private void OnAnnotateToolButtonMouseLeave(object sender, MouseEventArgs e)
    {
        UpdateAnnotationToolVisuals();
        if (BorderAnnotateStrokeWidthBg != null)
            BorderAnnotateStrokeWidthBg.Background = new SolidColorBrush(MediaColor.FromRgb(0x2B, 0x29, 0x30));
    }

    private void OnAnnotateStrokeWidthPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (AnnotationStrokeWidthPopup == null) return;
        if (AnnotationColorPalettePopup != null) AnnotationColorPalettePopup.IsOpen = false;
        AnnotationStrokeWidthPopup.PlacementTarget = BtnAnnotateStrokeWidth;
        AnnotationStrokeWidthPopup.IsOpen = !AnnotationStrokeWidthPopup.IsOpen;
        e.Handled = true;
    }

    private void OnAnnotateStrokeWidthClicked(object sender, RoutedEventArgs e)
    {
        if (AnnotationStrokeWidthPopup == null) return;
        if (AnnotationColorPalettePopup != null) AnnotationColorPalettePopup.IsOpen = false;
        AnnotationStrokeWidthPopup.PlacementTarget = BtnAnnotateStrokeWidth;
        AnnotationStrokeWidthPopup.IsOpen = !AnnotationStrokeWidthPopup.IsOpen;
    }

    private void OnStrokeWidthPresetPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.Tag is string tagStr &&
            double.TryParse(tagStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double width))
        {
            SelectStrokeWidth(width);
            if (AnnotationStrokeWidthPopup != null)
            {
                AnnotationStrokeWidthPopup.IsOpen = false;
            }
            e.Handled = true;
        }
    }

    private void OnStrokeWidthPresetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr && double.TryParse(tagStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double width))
        {
            SelectStrokeWidth(width);
            if (AnnotationStrokeWidthPopup != null)
            {
                AnnotationStrokeWidthPopup.IsOpen = false;
            }
        }
    }

    public void SelectStrokeWidth(double width)
    {
        _currentStrokeWidth = Math.Max(1.0, width);
        UpdateStrokeWidthVisuals();
        _annotationOverlayWindow?.SetStrokeWidth(_currentStrokeWidth);
        if (_currentAnnotationTool != AnnotationToolMode.Pen)
        {
            SelectAnnotationTool(AnnotationToolMode.Pen);
        }
        OrbitLogger.Info(LogCategory, $"Annotation stroke width selected: {_currentStrokeWidth}");
    }

    private void UpdateStrokeWidthVisuals()
    {
        var activeBg = new SolidColorBrush(MediaColor.FromRgb(0xD0, 0xBC, 0xFF));
        var inactiveBg = new SolidColorBrush(MediaColor.FromRgb(0x2B, 0x29, 0x30));
        var activeDot = new SolidColorBrush(MediaColor.FromRgb(0x1D, 0x1B, 0x20));
        var inactiveDot = new SolidColorBrush(MediaColor.FromRgb(0xE6, 0xE0, 0xE9));

        if (BorderStrokeWidth_1 != null && DotStrokeWidth_1 != null)
        {
            bool sel = Math.Abs(_currentStrokeWidth - 2.0) < 0.2;
            BorderStrokeWidth_1.Background = sel ? activeBg : inactiveBg;
            DotStrokeWidth_1.Fill = sel ? activeDot : inactiveDot;
        }
        if (BorderStrokeWidth_2 != null && DotStrokeWidth_2 != null)
        {
            bool sel = Math.Abs(_currentStrokeWidth - 3.5) < 0.2;
            BorderStrokeWidth_2.Background = sel ? activeBg : inactiveBg;
            DotStrokeWidth_2.Fill = sel ? activeDot : inactiveDot;
        }
        if (BorderStrokeWidth_3 != null && DotStrokeWidth_3 != null)
        {
            bool sel = Math.Abs(_currentStrokeWidth - 6.0) < 0.2;
            BorderStrokeWidth_3.Background = sel ? activeBg : inactiveBg;
            DotStrokeWidth_3.Fill = sel ? activeDot : inactiveDot;
        }
        if (BorderStrokeWidth_4 != null && DotStrokeWidth_4 != null)
        {
            bool sel = Math.Abs(_currentStrokeWidth - 10.0) < 0.2;
            BorderStrokeWidth_4.Background = sel ? activeBg : inactiveBg;
            DotStrokeWidth_4.Fill = sel ? activeDot : inactiveDot;
        }
    }

    private static bool IsDescendantOf(DependencyObject? root, DependencyObject? node)
    {
        if (root == null || node == null) return false;
        while (node != null)
        {
            if (ReferenceEquals(node, root)) return true;
            DependencyObject? parent = null;
            if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
            {
                parent = VisualTreeHelper.GetParent(node);
            }
            if (parent == null)
            {
                parent = LogicalTreeHelper.GetParent(node);
            }
            node = parent;
        }
        return false;
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);

        if (_isAnnotationModeActive)
        {
            bool strokePopupOpen = AnnotationStrokeWidthPopup != null && AnnotationStrokeWidthPopup.IsOpen;
            bool colorPopupOpen = AnnotationColorPalettePopup != null && AnnotationColorPalettePopup.IsOpen;

            if (strokePopupOpen || colorPopupOpen)
            {
                var dep = e.OriginalSource as DependencyObject;
                if (dep != null)
                {
                    // 1. If click is on the trigger buttons, let their Click handlers handle toggling
                    if (BtnAnnotateStrokeWidth != null && IsDescendantOf(BtnAnnotateStrokeWidth, dep))
                        return;
                    if (BtnAnnotateColorPicker != null && IsDescendantOf(BtnAnnotateColorPicker, dep))
                        return;

                    // 2. If click is inside the popups themselves, DO NOT DISMISS! Let the option button select
                    if (AnnotationStrokeWidthPopup != null && AnnotationStrokeWidthPopup.Child != null &&
                        IsDescendantOf(AnnotationStrokeWidthPopup.Child, dep))
                        return;
                    if (AnnotationColorPalettePopup != null && AnnotationColorPalettePopup.Child != null &&
                        IsDescendantOf(AnnotationColorPalettePopup.Child, dep))
                        return;
                }

                // 3. Click is outside popups and outside trigger buttons -> dismiss open dialogs
                DismissAnnotationPopups();
            }
        }
    }

    public void DismissAnnotationPopups()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (AnnotationStrokeWidthPopup != null && AnnotationStrokeWidthPopup.IsOpen)
            {
                AnnotationStrokeWidthPopup.IsOpen = false;
            }
            if (AnnotationColorPalettePopup != null && AnnotationColorPalettePopup.IsOpen)
            {
                AnnotationColorPalettePopup.IsOpen = false;
            }
        });
    }

    private void OnAnnotateColorPickerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (AnnotationColorPalettePopup == null) return;
        if (AnnotationStrokeWidthPopup != null) AnnotationStrokeWidthPopup.IsOpen = false;
        AnnotationColorPalettePopup.PlacementTarget = BtnAnnotateColorPicker;
        AnnotationColorPalettePopup.IsOpen = !AnnotationColorPalettePopup.IsOpen;
        e.Handled = true;
    }

    private void OnAnnotateColorPickerClicked(object sender, RoutedEventArgs e)
    {
        if (AnnotationColorPalettePopup == null) return;
        if (AnnotationStrokeWidthPopup != null) AnnotationStrokeWidthPopup.IsOpen = false;
        AnnotationColorPalettePopup.PlacementTarget = BtnAnnotateColorPicker;
        AnnotationColorPalettePopup.IsOpen = !AnnotationColorPalettePopup.IsOpen;
    }

    private void OnAnnotateColorPickerMouseEnter(object sender, MouseEventArgs e)
    {
        if (BorderColorPickerContainer != null)
            BorderColorPickerContainer.Background = new SolidColorBrush(MediaColor.FromRgb(0x38, 0x35, 0x40));
    }

    private void OnAnnotateColorPickerMouseLeave(object sender, MouseEventArgs e)
    {
        if (BorderColorPickerContainer != null)
            BorderColorPickerContainer.Background = new SolidColorBrush(MediaColor.FromRgb(0x2B, 0x29, 0x30));
    }

    private void OnPaletteColorPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.Tag is string hex)
        {
            OrbitLogger.Info(LogCategory, $"Color swatch selected via PreviewMouseDown: {hex}");
            SelectAnnotationColor(hex);
            if (AnnotationColorPalettePopup != null)
            {
                AnnotationColorPalettePopup.IsOpen = false;
            }
            e.Handled = true;
        }
    }

    private void OnPaletteColorClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string hex)
        {
            OrbitLogger.Info(LogCategory, $"Color swatch clicked: {hex}");
            SelectAnnotationColor(hex);
            if (AnnotationColorPalettePopup != null)
            {
                AnnotationColorPalettePopup.IsOpen = false;
            }
        }
    }

    /// <summary>
    /// Checks whether a given physical screen point is over ORBIT's dynamic island or the color palette popup.
    /// Used by DesktopAnnotationOverlayWindow to return HTTRANSPARENT so ORBIT UI is always clickable.
    /// </summary>
    public bool IsPointOverOrbitUI(NativeMethods.POINT pt)
    {
        // 1. Check MainWindow screen bounds
        if (_hwnd != IntPtr.Zero && NativeMethods.IsWindow(_hwnd))
        {
            if (NativeMethods.GetWindowRect(_hwnd, out var mainRect))
            {
                if (pt.X >= mainRect.Left && pt.X < mainRect.Right &&
                    pt.Y >= mainRect.Top && pt.Y < mainRect.Bottom)
                {
                    return true;
                }
            }
        }

        // 2. Check AnnotationColorPalettePopup if open
        if (AnnotationColorPalettePopup != null && AnnotationColorPalettePopup.IsOpen)
        {
            if (AnnotationColorPalettePopup.Child is UIElement child && child.IsVisible)
            {
                try
                {
                    if (PresentationSource.FromVisual(child) is HwndSource source &&
                        source.Handle != IntPtr.Zero && NativeMethods.IsWindow(source.Handle))
                    {
                        if (NativeMethods.GetWindowRect(source.Handle, out var popupRect))
                        {
                            if (pt.X >= popupRect.Left - 6 && pt.X <= popupRect.Right + 6 &&
                                pt.Y >= popupRect.Top - 6 && pt.Y <= popupRect.Bottom + 6)
                            {
                                return true;
                            }
                        }
                    }

                    var topLeft = child.PointToScreen(new Point(0, 0));
                    var bottomRight = child.PointToScreen(new Point(child.RenderSize.Width, child.RenderSize.Height));
                    if (pt.X >= topLeft.X - 6 && pt.X <= bottomRight.X + 6 &&
                        pt.Y >= topLeft.Y - 6 && pt.Y <= bottomRight.Y + 6)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Visual tree might be detaching during close
                }
            }
        }

        // 3. Check AnnotationStrokeWidthPopup if open
        if (AnnotationStrokeWidthPopup != null && AnnotationStrokeWidthPopup.IsOpen)
        {
            if (AnnotationStrokeWidthPopup.Child is UIElement child && child.IsVisible)
            {
                try
                {
                    if (PresentationSource.FromVisual(child) is HwndSource source &&
                        source.Handle != IntPtr.Zero && NativeMethods.IsWindow(source.Handle))
                    {
                        if (NativeMethods.GetWindowRect(source.Handle, out var popupRect))
                        {
                            if (pt.X >= popupRect.Left - 6 && pt.X <= popupRect.Right + 6 &&
                                pt.Y >= popupRect.Top - 6 && pt.Y <= popupRect.Bottom + 6)
                            {
                                return true;
                            }
                        }
                    }

                    var topLeft = child.PointToScreen(new Point(0, 0));
                    var bottomRight = child.PointToScreen(new Point(child.RenderSize.Width, child.RenderSize.Height));
                    if (pt.X >= topLeft.X - 6 && pt.X <= bottomRight.X + 6 &&
                        pt.Y >= topLeft.Y - 6 && pt.Y <= bottomRight.Y + 6)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Visual tree might be detaching during close
                }
            }
        }

        return false;
    }

    public void SelectAnnotationColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;

        try
        {
            var color = (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            _currentAnnotationColorHex = hex;
            _currentAnnotationColor = color;

            if (BorderCurrentColorSwatch != null)
            {
                BorderCurrentColorSwatch.Background = new SolidColorBrush(_currentAnnotationColor);
            }
            if (GlowCurrentColorSwatch != null)
            {
                GlowCurrentColorSwatch.Color = _currentAnnotationColor;
            }

            UpdatePaletteCheckmarks(hex);
            UpdateAnnotationToolVisuals();

            _annotationOverlayWindow?.SetPenColor(_currentAnnotationColor);

            if (_currentAnnotationTool != AnnotationToolMode.Pen)
            {
                SelectAnnotationTool(AnnotationToolMode.Pen);
            }

            OrbitLogger.Info(LogCategory, $"Annotation color selected: {hex}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to set annotation color {hex}: {ex.Message}");
        }
    }

    private void UpdatePaletteCheckmarks(string selectedHex)
    {
        if (Check_Red != null) Check_Red.Visibility = string.Equals(selectedHex, "#EF4444", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Orange != null) Check_Orange.Visibility = string.Equals(selectedHex, "#F97316", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Yellow != null) Check_Yellow.Visibility = string.Equals(selectedHex, "#EAB308", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Green != null) Check_Green.Visibility = string.Equals(selectedHex, "#22C55E", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Cyan != null) Check_Cyan.Visibility = string.Equals(selectedHex, "#06B6D4", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Blue != null) Check_Blue.Visibility = string.Equals(selectedHex, "#3B82F6", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Purple != null) Check_Purple.Visibility = string.Equals(selectedHex, "#A855F7", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Pink != null) Check_Pink.Visibility = string.Equals(selectedHex, "#EC4899", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_White != null) Check_White.Visibility = string.Equals(selectedHex, "#FFFFFF", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        if (Check_Black != null) Check_Black.Visibility = string.Equals(selectedHex, "#0F172A", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
    }

    #endregion

    #region Two-Stage Expansion and Collapse

    private void FinalizeExpansion(double expandedWidth, double targetExpandedHeight, double expandedLeft, double topY)
    {
        Width = expandedWidth;
        Height = targetExpandedHeight;
        Left = expandedLeft;
        Top = topY;

        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);

        ExpandedView.Opacity = 1.0;
        IslandPanel.SetBodyOpacity(1.0);
        UpdateUnifiedIslandGeometry(expandedWidth, targetExpandedHeight);

        _isTransitioningToFullExpand = false;
        _isHoverExpanding = false;
        _isHoverCollapsing = false;
        _isQuickActionsOpen = false;

        _lifecycleService.SetState(CompanionState.Expanded);
        IslandPanel.ResumeHomeAnimations();
        Activate();
        _overlayService.ReapplyTopmost(_hwnd);
        OrbitLogger.Info(LogCategory, "Two-stage expansion completed.");
    }

    private void ExecuteTwoStageExpansion()
    {
        OrbitLogger.Info(LogCategory, "Starting continuous two-stage expansion.");

        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);

        var primary = _monitorService.GetPrimaryMonitor();
        double targetExpandedWidth = GetActiveExpandedWidth();
        var (collapsedLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);
        var (expandedLeft, _) = _monitorService.GetTopCenterPosition(primary, targetExpandedWidth, TopMargin);

        // Ensure window starts aligned to top-center
        Left = collapsedLeft;
        Top = topY;
        Width = CollapsedWidth;
        Height = CollapsedHeight;

        // ExpandedView becomes visible with 0 opacity ready for Stage 2
        PillMascot.IsExpanded = true;
        ExpandedView.Visibility = Visibility.Visible;
        ExpandedView.Opacity = 0.0;
        IslandPanel.SetBodyOpacity(0.0);

        if (_currentAgentState == Orbit.Models.AgentState.Working)
        {
            StartBinaryStreamAnimation();
            PillMascot.SetAiState(Orbit.Models.AgentState.Working, _currentAgentMessage);
        }

        var stage1Duration = TimeSpan.FromMilliseconds(220);
        var stage2Duration = TimeSpan.FromMilliseconds(240);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Fallback watchdog to guarantee expansion completes even under high load
        var expandWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        expandWatchdog.Tick += (sWatch, eWatch) =>
        {
            expandWatchdog.Stop();
            if (_lifecycleService.CurrentState == CompanionState.Expanding)
            {
                OrbitLogger.Warn(LogCategory, "Two-stage expansion watchdog triggered. Finalizing expansion.");
                FinalizeExpansion(targetExpandedWidth, GetActiveExpandedHeight(), expandedLeft, topY);
            }
        };
        expandWatchdog.Start();

        // STAGE 1: Horizontal Expansion (Width expands 160 -> targetExpandedWidth, Left shifts to maintain center)
        var widthAnim = new DoubleAnimation(CollapsedWidth, targetExpandedWidth, stage1Duration) { EasingFunction = ease };
        var leftAnim = new DoubleAnimation(collapsedLeft, expandedLeft, stage1Duration) { EasingFunction = ease };

        widthAnim.Completed += (s, e) =>
        {
            double targetExpandedHeight = GetActiveExpandedHeight();

            // STAGE 2: Vertical Expansion (Height expands 38 -> content height downwards)
            var heightAnim = new DoubleAnimation(CollapsedHeight, targetExpandedHeight, stage2Duration) { EasingFunction = ease };

            // Content smoothly fades in during Stage 2
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            ExpandedView.BeginAnimation(OpacityProperty, fadeIn);
            IslandPanel.AnimateBodyOpacity(1.0, TimeSpan.FromMilliseconds(200));

            heightAnim.Completed += (s2, e2) =>
            {
                expandWatchdog.Stop();
                FinalizeExpansion(targetExpandedWidth, targetExpandedHeight, expandedLeft, topY);
            };

            BeginAnimation(HeightProperty, heightAnim);
        };

        BeginAnimation(WidthProperty, widthAnim);
        BeginAnimation(LeftProperty, leftAnim);
    }

    private void FinalizeCollapse(double collapsedLeft, double topY)
    {
        Width = CollapsedWidth;
        Height = CollapsedHeight;
        Left = collapsedLeft;
        Top = topY;

        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);

        IslandPanel.PauseHomeAnimations();
        ExpandedView.Visibility = Visibility.Collapsed;
        UpdateUnifiedIslandGeometry(CollapsedWidth, CollapsedHeight);

        PillMascot.IsEmbeddedInNotch = true;
        UpdateCompactNotchGlow(_currentAgentState);

        _isTransitioningToFullExpand = false;
        _isHoverExpanding = false;
        _isHoverCollapsing = false;
        _isQuickActionsOpen = false;

        _lifecycleService.SetState(CompanionState.Collapsed);
        _overlayService.ReapplyTopmost(_hwnd);
        OrbitLogger.Info(LogCategory, "Two-stage collapse completed.");
    }

    private void ExecuteTwoStageCollapse()
    {
        OrbitLogger.Info(LogCategory, "Starting continuous two-stage collapse.");

        var primary = _monitorService.GetPrimaryMonitor();
        double activeExpandedWidth = GetActiveExpandedWidth();
        var (collapsedLeft, topY) = _monitorService.GetTopCenterPosition(primary, CollapsedWidth, TopMargin);
        var (expandedLeft, _) = _monitorService.GetTopCenterPosition(primary, activeExpandedWidth, TopMargin);

        double startWidth = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? activeExpandedWidth : Width);
        double startHeight = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? GetActiveExpandedHeight() : Height);
        double startLeft = double.IsNaN(Left) ? expandedLeft : Left;

        Width = startWidth;
        Height = startHeight;
        Left = startLeft;

        // Clear any prior animations to avoid race conditions
        BeginAnimation(WidthProperty, null);
        BeginAnimation(HeightProperty, null);
        BeginAnimation(LeftProperty, null);

        StopNotesTranslucencyAndRestore(immediate: true);
        PillMascot.IsExpanded = false;
        IslandPanel.ResetToHomeView(notifyModeChange: false);

        var stage1Duration = TimeSpan.FromMilliseconds(180);
        var stage2Duration = TimeSpan.FromMilliseconds(200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

        // Fallback watchdog to guarantee collapse completes and never freezes the companion
        var collapseWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        collapseWatchdog.Tick += (sWatch, eWatch) =>
        {
            collapseWatchdog.Stop();
            if (_lifecycleService.CurrentState == CompanionState.Collapsing)
            {
                OrbitLogger.Warn(LogCategory, "Two-stage collapse watchdog triggered. Finalizing collapse.");
                FinalizeCollapse(collapsedLeft, topY);
            }
        };
        collapseWatchdog.Start();

        // STAGE 1: Vertical Collapse (Height reduces from current expanded -> 38, cards fade out)
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease };
        ExpandedView.BeginAnimation(OpacityProperty, fadeOut);
        IslandPanel.AnimateBodyOpacity(0.0, TimeSpan.FromMilliseconds(120));

        var heightAnim = new DoubleAnimation(startHeight, CollapsedHeight, stage1Duration) { EasingFunction = ease };

        heightAnim.Completed += (s, e) =>
        {
            ExpandedView.Visibility = Visibility.Collapsed;

            // STAGE 2: Horizontal Collapse (Width reduces from startWidth -> 160, Left shifts back to collapsed center)
            var widthAnim = new DoubleAnimation(startWidth, CollapsedWidth, stage2Duration) { EasingFunction = ease };
            var leftAnim = new DoubleAnimation(startLeft, collapsedLeft, stage2Duration) { EasingFunction = ease };

            widthAnim.Completed += (s2, e2) =>
            {
                collapseWatchdog.Stop();
                FinalizeCollapse(collapsedLeft, topY);
            };

            BeginAnimation(WidthProperty, widthAnim);
            BeginAnimation(LeftProperty, leftAnim);
        };

        BeginAnimation(HeightProperty, heightAnim);
    }

    #endregion

    /// <summary>
    /// Dynamically regenerates StreamGeometry for the continuous morphing island background and perimeter outline.
    /// Handles every stage of animation seamlessly from the compact notch to the expanded dashboard.
    /// </summary>
    private void UpdateUnifiedIslandGeometry(double width, double height)
    {
        if (width < 60 || height < 20) return;

        var (bgGeom, outlineGeom, notchShelfGeom) = BuildContourGeometries(width, height);
        if (MascotNotchPermanentBg != null)
        {
            MascotNotchPermanentBg.Visibility = Visibility.Visible;
            MascotNotchPermanentBg.Data = bgGeom;
        }
        if (CollapsedNotchBg != null)
        {
            CollapsedNotchBg.Data = bgGeom;
        }
        if (ExpandedView != null)
        {
            ExpandedView.Clip = bgGeom;
        }
        if (CollapsedNotchOutline != null)
        {
            CollapsedNotchOutline.Data = outlineGeom;
        }
        if (MascotNotchBoundaryIndicator != null)
        {
            MascotNotchBoundaryIndicator.Data = notchShelfGeom;
        }
        if (LowBatteryOutline != null)
        {
            LowBatteryOutline.Data = notchShelfGeom;
        }
        if (ChargingTrackOutline != null)
        {
            ChargingTrackOutline.Data = notchShelfGeom;
        }
        if (ChargingProgressOutline != null)
        {
            ChargingProgressOutline.Data = notchShelfGeom;
            _chargingNotchPathLength = ComputeGeometryLength(notchShelfGeom);
            ApplyChargingBorderDashArray(ChargingProgress);
        }
        if (ChargingPulseGlowOutline != null)
        {
            ChargingPulseGlowOutline.Data = notchShelfGeom;
        }
        if (ChargingPulseCoreOutline != null)
        {
            ChargingPulseCoreOutline.Data = notchShelfGeom;
        }
        if (SystemFeedbackTrackOutline != null)
        {
            SystemFeedbackTrackOutline.Data = notchShelfGeom;
        }
        if (SystemFeedbackProgressOutline != null)
        {
            SystemFeedbackProgressOutline.Data = notchShelfGeom;
            ApplySystemFeedbackDashArray(SystemFeedbackProgress);
        }
        if (_isChargingPulseRunning)
        {
            ApplyChargingPulse(ChargingPulsePhase);
        }
        if (_chargingAtmosphereController != null)
        {
            bool isExpandedDashboard = (ExpandedView != null && ExpandedView.Visibility == Visibility.Visible) &&
                                       _lifecycleService?.CurrentState != CompanionState.Collapsing &&
                                       _lifecycleService?.CurrentState != CompanionState.Collapsed;
            _chargingAtmosphereController.UpdateBounds(width, height, bgGeom);
            _chargingAtmosphereController.SetExpandedState(isExpandedDashboard);
        }
        if (_isSystemFeedbackBorderVisible && !IsChargingVisualEligible())
        {
            HideSystemFeedbackVisuals(immediate: true);
        }
        SyncProximityTimerState();
        SyncChargingVisualState();
        SyncLowBatteryVisualState();
    }

    private (Geometry bg, Geometry outline, Geometry notchShelf) BuildContourGeometries(double width, double height)
    {
        double cx = width / 2.0;

        bool isExpandedDashboard = _lifecycleService?.CurrentState == CompanionState.Expanded
            || _lifecycleService?.CurrentState == CompanionState.Expanding
            || _lifecycleService?.CurrentState == CompanionState.Collapsing
            || _isTransitioningToFullExpand
            || PillMascot.IsExpanded
            || (ExpandedView != null && ExpandedView.Visibility == Visibility.Visible);

        bool isFileDock = _isFileDockOpen || _isFileDockTransitioning;
        bool isVoiceMode = _isVoiceModeActive;
        bool isQuickActionsOrToolbar = ((width > 165.0 && (_isQuickActionsOpen || _isHoverExpanding || _isHoverCollapsing || isFileDock || isVoiceMode || _isAnnotationModeActive)) || (isFileDock && !_isClosingToFileDockCollapsed) || isVoiceMode)
            && !isExpandedDashboard
            && !_isAiGenerating
            && !_isAiResponseBubbleOpen;

        // Dedicated notch shelf line: faint indication of the mascot notch boundary
        var notchShelf = new StreamGeometry();
        using (var ctx = notchShelf.Open())
        {
            if (isExpandedDashboard)
            {
                double x1 = cx - 62.0;
                double x2 = cx + 62.0;
                ctx.BeginFigure(new Point(x1, 0), isFilled: false, isClosed: false);
                ctx.BezierTo(new Point(cx - 55, 0), new Point(cx - 47, 7), new Point(cx - 44, 14), true, true);
                ctx.BezierTo(new Point(cx - 41, 21), new Point(cx - 34, 30), new Point(cx - 26, 30), true, true);
                ctx.LineTo(new Point(cx + 26, 30), true, true);
                ctx.BezierTo(new Point(cx + 34, 30), new Point(cx + 41, 21), new Point(cx + 44, 14), true, true);
                ctx.BezierTo(new Point(cx + 47, 7), new Point(cx + 55, 0), new Point(x2, 0), true, true);
            }
            else if (_isAiGenerating || _isAiResponseBubbleOpen)
            {
                double startX = cx - 80.0;
                double shelfY = 30.0;
                double y0 = shelfY * (7.0 / 30.0);
                double y1 = shelfY * (14.0 / 30.0);
                double y2 = shelfY * (21.0 / 30.0);

                ctx.BeginFigure(new Point(startX + 18, 0), isFilled: false, isClosed: false);
                ctx.BezierTo(new Point(startX + 25, 0), new Point(startX + 33, y0), new Point(startX + 36, y1), true, true);
                ctx.BezierTo(new Point(startX + 39, y2), new Point(startX + 46, shelfY), new Point(startX + 54, shelfY), true, true);
                ctx.LineTo(new Point(startX + 106, shelfY), true, true);
                ctx.BezierTo(new Point(startX + 114, shelfY), new Point(startX + 121, y2), new Point(startX + 124, y1), true, true);
                ctx.BezierTo(new Point(startX + 127, y0), new Point(startX + 135, 0), new Point(startX + 142, 0), true, true);
            }
            else if (!isQuickActionsOrToolbar && width <= 165.0)
            {
                double shelfY = 30.0;
                double y0 = shelfY * (7.0 / 30.0);
                double y1 = shelfY * (14.0 / 30.0);
                double y2 = shelfY * (21.0 / 30.0);

                ctx.BeginFigure(new Point(18, 0), isFilled: false, isClosed: false);
                ctx.BezierTo(new Point(25, 0), new Point(33, y0), new Point(36, y1), true, true);
                ctx.BezierTo(new Point(39, y2), new Point(46, shelfY), new Point(54, shelfY), true, true);
                ctx.LineTo(new Point(width - 54, shelfY), true, true);
                ctx.BezierTo(new Point(width - 46, shelfY), new Point(width - 39, y2), new Point(width - 36, y1), true, true);
                ctx.BezierTo(new Point(width - 33, y0), new Point(width - 25, 0), new Point(width - 18, 0), true, true);
            }
        }
        notchShelf.Freeze();

        // 1. Morphing / Expanded island card contour (STRICTLY only when fully expanding or expanded!)
        if (isExpandedDashboard)
        {
            double r = Math.Min(22.0, Math.Min(width / 6.0, height / 3.0));

            var bg = new StreamGeometry();
            using (var ctx = bg.Open())
            {
                // Solid unified card background across the entire width and height, retaining signature black
                ctx.BeginFigure(new Point(width - r, 0), isFilled: true, isClosed: true);

                // Right edge to bottom-right corner
                ctx.ArcTo(new Point(width, r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);
                ctx.LineTo(new Point(width, height - r), true, true);
                ctx.ArcTo(new Point(width - r, height), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);

                // Bottom edge to bottom-left corner
                ctx.LineTo(new Point(r, height), true, true);
                ctx.ArcTo(new Point(0, height - r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);

                // Left edge to top-left corner
                ctx.LineTo(new Point(0, r), true, true);
                ctx.ArcTo(new Point(r, 0), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);

                // Top edge back to top-right
                ctx.LineTo(new Point(width - r, 0), true, true);
            }
            bg.Freeze();

            var outline = new StreamGeometry();
            using (var ctx = outline.Open())
            {
                ctx.BeginFigure(new Point(width - r, 0), isFilled: false, isClosed: false);

                ctx.ArcTo(new Point(width, r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);
                ctx.LineTo(new Point(width, height - r), true, true);
                ctx.ArcTo(new Point(width - r, height), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);

                ctx.LineTo(new Point(r, height), true, true);
                ctx.ArcTo(new Point(0, height - r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);

                ctx.LineTo(new Point(0, r), true, true);
                ctx.ArcTo(new Point(r, 0), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, true, true);

                ctx.LineTo(new Point(width - r, 0), true, true);
            }
            outline.Freeze();

            return (bg, outline, notchShelf);
        }

        // 2. AI Response Bubble or Generating: Centered 160 DIP notch cradle at top only (rest of window remains transparent)
        if (_isAiGenerating || _isAiResponseBubbleOpen)
        {
            double startX = cx - 80.0;
            double shelfY = 30.0;
            double y0 = shelfY * (7.0 / 30.0);
            double y1 = shelfY * (14.0 / 30.0);
            double y2 = shelfY * (21.0 / 30.0);

            var bg = new StreamGeometry();
            using (var ctx = bg.Open())
            {
                ctx.BeginFigure(new Point(startX, 0), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(startX + 18, 0), true, true);
                ctx.BezierTo(new Point(startX + 25, 0), new Point(startX + 33, y0), new Point(startX + 36, y1), true, true);
                ctx.BezierTo(new Point(startX + 39, y2), new Point(startX + 46, shelfY), new Point(startX + 54, shelfY), true, true);
                ctx.LineTo(new Point(startX + 106, shelfY), true, true);
                ctx.BezierTo(new Point(startX + 114, shelfY), new Point(startX + 121, y2), new Point(startX + 124, y1), true, true);
                ctx.BezierTo(new Point(startX + 127, y0), new Point(startX + 135, 0), new Point(startX + 142, 0), true, true);
                ctx.LineTo(new Point(startX + 160, 0), true, true);
            }
            bg.Freeze();

            var outline = new StreamGeometry();
            using (var ctx = outline.Open())
            {
                ctx.BeginFigure(new Point(startX, 0), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(startX + 18, 0), true, true);
                ctx.BezierTo(new Point(startX + 25, 0), new Point(startX + 33, y0), new Point(startX + 36, y1), true, true);
                ctx.BezierTo(new Point(startX + 39, y2), new Point(startX + 46, shelfY), new Point(startX + 54, shelfY), true, true);
                ctx.LineTo(new Point(startX + 106, shelfY), true, true);
                ctx.BezierTo(new Point(startX + 114, shelfY), new Point(startX + 121, y2), new Point(startX + 124, y1), true, true);
                ctx.BezierTo(new Point(startX + 127, y0), new Point(startX + 135, 0), new Point(startX + 142, 0), true, true);
                ctx.LineTo(new Point(startX + 160, 0), true, true);
            }
            outline.Freeze();

            return (bg, outline, notchShelf);
        }

        // 3. Quick Actions Toolbar (or Annotation Toolbar)
        if (isQuickActionsOrToolbar)
        {
            if (!_isAnnotationModeActive)
            {
                // Material 3 Expressive Semicircular Dome
                double topShelf = 12.0;
                double rx = Math.Max(30.0, (width - 32.0) / 2.0); // approx 84.0 for width 200
                double ry = Math.Max(15.0, height - 4.0 - topShelf); // approx 80.0 for height 96
                double bottomY = topShelf + ry;
                double kappa = 0.55228475;

                var bg = new StreamGeometry();
                using (var ctx = bg.Open())
                {
                    ctx.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
                    ctx.LineTo(new Point(10, 0), true, true);
                    ctx.BezierTo(new Point(16, 0), new Point(cx - rx - 5, 6), new Point(cx - rx, topShelf), true, true);
                    // Left quadrant sweeping downward to bottom center
                    ctx.BezierTo(new Point(cx - rx, topShelf + ry * kappa), new Point(cx - rx * kappa, bottomY), new Point(cx, bottomY), true, true);
                    // Right quadrant sweeping upward to right shoulder
                    ctx.BezierTo(new Point(cx + rx * kappa, bottomY), new Point(cx + rx, topShelf + ry * kappa), new Point(cx + rx, topShelf), true, true);
                    ctx.BezierTo(new Point(cx + rx + 5, 6), new Point(width - 16, 0), new Point(width - 10, 0), true, true);
                    ctx.LineTo(new Point(width, 0), true, true);
                }
                bg.Freeze();

                var outline = new StreamGeometry();
                using (var ctx = outline.Open())
                {
                    ctx.BeginFigure(new Point(0, 0), isFilled: false, isClosed: false);
                    ctx.LineTo(new Point(10, 0), true, true);
                    ctx.BezierTo(new Point(16, 0), new Point(cx - rx - 5, 6), new Point(cx - rx, topShelf), true, true);
                    // Left quadrant sweeping downward to bottom center
                    ctx.BezierTo(new Point(cx - rx, topShelf + ry * kappa), new Point(cx - rx * kappa, bottomY), new Point(cx, bottomY), true, true);
                    // Right quadrant sweeping upward to right shoulder
                    ctx.BezierTo(new Point(cx + rx * kappa, bottomY), new Point(cx + rx, topShelf + ry * kappa), new Point(cx + rx, topShelf), true, true);
                    ctx.BezierTo(new Point(cx + rx + 5, 6), new Point(width - 16, 0), new Point(width - 10, 0), true, true);
                    ctx.LineTo(new Point(width, 0), true, true);
                }
                outline.Freeze();

                // Inner carved cradle under Close FAB (omitted during Voice Mode for smooth continuous dome)
                var semicircularShelf = new StreamGeometry();
                if (!_isVoiceModeActive)
                {
                    using (var ctx = semicircularShelf.Open())
                    {
                        ctx.BeginFigure(new Point(cx - 36, 0), isFilled: false, isClosed: false);
                        ctx.BezierTo(new Point(cx - 30, 0), new Point(cx - 24, 10), new Point(cx - 20, 20), true, true);
                        ctx.BezierTo(new Point(cx - 15, 33), new Point(cx - 9, 36), new Point(cx, 36), true, true);
                        ctx.BezierTo(new Point(cx + 9, 36), new Point(cx + 15, 33), new Point(cx + 20, 20), true, true);
                        ctx.BezierTo(new Point(cx + 24, 10), new Point(cx + 30, 0), new Point(cx + 36, 0), true, true);
                    }
                }
                semicircularShelf.Freeze();

                return (bg, outline, semicircularShelf);
            }
            else
            {
                // Annotation Toolbar: Clean Material 3 Expressive horizontal shelf contour
                double shelfY = Math.Max(38.0, height - 4.0);
                double curveW = Math.Min(24.0, width / 14.0);

                var bg = new StreamGeometry();
                using (var ctx = bg.Open())
                {
                    ctx.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
                    ctx.LineTo(new Point(10, 0), true, true);
                    ctx.BezierTo(new Point(10 + curveW * 0.45, 0), new Point(10 + curveW * 0.55, shelfY), new Point(10 + curveW, shelfY), true, true);
                    ctx.LineTo(new Point(width - 10 - curveW, shelfY), true, true);
                    ctx.BezierTo(new Point(width - 10 - curveW * 0.55, shelfY), new Point(width - 10 - curveW * 0.45, 0), new Point(width - 10, 0), true, true);
                    ctx.LineTo(new Point(width, 0), true, true);
                }
                bg.Freeze();

                var outline = new StreamGeometry();
                using (var ctx = outline.Open())
                {
                    ctx.BeginFigure(new Point(0, 0), isFilled: false, isClosed: false);
                    ctx.LineTo(new Point(10, 0), true, true);
                    ctx.BezierTo(new Point(10 + curveW * 0.45, 0), new Point(10 + curveW * 0.55, shelfY), new Point(10 + curveW, shelfY), true, true);
                    ctx.LineTo(new Point(width - 10 - curveW, shelfY), true, true);
                    ctx.BezierTo(new Point(width - 10 - curveW * 0.55, shelfY), new Point(width - 10 - curveW * 0.45, 0), new Point(width - 10, 0), true, true);
                    ctx.LineTo(new Point(width, 0), true, true);
                }
                outline.Freeze();

                return (bg, outline, notchShelf);
            }
        }

        // 4. Standard Compact Mascot Notch (Width ~160, Height ~38)
        {
            double shelfY = 30.0;
            double y0 = shelfY * (7.0 / 30.0);
            double y1 = shelfY * (14.0 / 30.0);
            double y2 = shelfY * (21.0 / 30.0);

            var bg = new StreamGeometry();
            using (var ctx = bg.Open())
            {
                ctx.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(18, 0), true, true);
                ctx.BezierTo(new Point(25, 0), new Point(33, y0), new Point(36, y1), true, true);
                ctx.BezierTo(new Point(39, y2), new Point(46, shelfY), new Point(54, shelfY), true, true);
                ctx.LineTo(new Point(width - 54, shelfY), true, true);
                ctx.BezierTo(new Point(width - 46, shelfY), new Point(width - 39, y2), new Point(width - 36, y1), true, true);
                ctx.BezierTo(new Point(width - 33, y0), new Point(width - 25, 0), new Point(width - 18, 0), true, true);
                ctx.LineTo(new Point(width, 0), true, true);
            }
            bg.Freeze();

            var outline = new StreamGeometry();
            using (var ctx = outline.Open())
            {
                ctx.BeginFigure(new Point(0, 0), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(18, 0), true, true);
                ctx.BezierTo(new Point(25, 0), new Point(33, y0), new Point(36, y1), true, true);
                ctx.BezierTo(new Point(39, y2), new Point(46, shelfY), new Point(54, shelfY), true, true);
                ctx.LineTo(new Point(width - 54, shelfY), true, true);
                ctx.BezierTo(new Point(width - 46, shelfY), new Point(width - 39, y2), new Point(width - 36, y1), true, true);
                ctx.BezierTo(new Point(width - 33, y0), new Point(width - 25, 0), new Point(width - 18, 0), true, true);
                ctx.LineTo(new Point(width, 0), true, true);
            }
            outline.Freeze();

            return (bg, outline, notchShelf);
        }
    }

    #region Action Callbacks

    private void OnResetPositionRequested()
    {
        PositionAtTopCenter(Width);
        _overlayService.BringToFront(_hwnd);
    }

    private void OnGlowToggleRequested(bool enabled)
    {
        PillMascot.SetGlowEnabled(enabled);
        _settingsService.UpdateEyeGlow(enabled);
        UpdateCompactNotchGlow(_currentAgentState);
    }

    /// <summary>
    /// Updates the compact screen-top carved notch perimeter glow according to real-time AI status.
    /// Perfectly synchronizes the glowing purple, emerald green, and alert red micro-interactions.
    /// In the Completed (DONE) state, turns the bottom border of the mascot notch green for the duration.
    /// </summary>
    private void UpdateCompactNotchGlow(Orbit.Models.AgentState state)
    {
        if (CollapsedNotchGlow == null) return;
        var colorEase = new SineEase { EasingMode = EasingMode.EaseInOut };
        bool glowEnabled = _settingsService.CurrentSettings.EyeGlowEnabled;

        switch (state)
        {
            case Orbit.Models.AgentState.Working:
                StartBinaryStreamAnimation();
                if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushPurpleNotchOutline;
                if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushPurpleNotchShelf;
                CollapsedNotchGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C084FC");
                CollapsedNotchGlow.BlurRadius = 10.0;
                if (MascotNotchBoundaryGlow != null)
                {
                    MascotNotchBoundaryGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C084FC");
                    MascotNotchBoundaryGlow.BlurRadius = 6.0;
                    MascotNotchBoundaryGlow.Opacity = 0.25;
                }
                if (glowEnabled)
                {
                    var workAnim = new DoubleAnimation(0.20, 0.40, TimeSpan.FromSeconds(1.3))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    CollapsedNotchGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, workAnim);
                }
                break;

            case Orbit.Models.AgentState.Completed:
                StopBinaryStreamAnimation();
                // DONE State: Transition the entire bottom border of the mascot notch to emerald green (#10B981)
                if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushGreenNotchOutline;
                if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushGreenNotchShelf;
                CollapsedNotchGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");
                CollapsedNotchGlow.BlurRadius = 10.0;
                if (MascotNotchBoundaryGlow != null)
                {
                    MascotNotchBoundaryGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");
                    MascotNotchBoundaryGlow.BlurRadius = 8.0;
                    MascotNotchBoundaryGlow.Opacity = 0.35;
                }
                if (glowEnabled)
                {
                    var doneAnim = new DoubleAnimation(0.28, 0.50, TimeSpan.FromSeconds(1.5))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    CollapsedNotchGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, doneAnim);
                }
                else
                {
                    CollapsedNotchGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, null);
                    CollapsedNotchGlow.Opacity = 0.25;
                }
                break;

            case Orbit.Models.AgentState.Attention:
            case Orbit.Models.AgentState.Error:
                StopBinaryStreamAnimation();
                if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushRedNotchOutline;
                if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushRedNotchShelf;
                CollapsedNotchGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444");
                CollapsedNotchGlow.BlurRadius = 10.0;
                if (MascotNotchBoundaryGlow != null)
                {
                    MascotNotchBoundaryGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444");
                    MascotNotchBoundaryGlow.BlurRadius = 6.0;
                    MascotNotchBoundaryGlow.Opacity = 0.30;
                }
                if (glowEnabled)
                {
                    var attnAnim = new DoubleAnimation(0.25, 0.45, TimeSpan.FromSeconds(1.0))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    CollapsedNotchGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, attnAnim);
                }
                break;

            default:
                StopBinaryStreamAnimation();
                if (CollapsedNotchOutline != null) CollapsedNotchOutline.Stroke = BrushPurpleNotchOutline;
                if (MascotNotchBoundaryIndicator != null) MascotNotchBoundaryIndicator.Stroke = BrushPurpleNotchShelf;
                CollapsedNotchGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A855F7");
                CollapsedNotchGlow.BlurRadius = 6.0;
                if (MascotNotchBoundaryGlow != null)
                {
                    MascotNotchBoundaryGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A855F7");
                    MascotNotchBoundaryGlow.BlurRadius = 4.0;
                    MascotNotchBoundaryGlow.Opacity = 0.20;
                }
                if (glowEnabled)
                {
                    var idleAnim = new DoubleAnimation(0.12, 0.22, TimeSpan.FromSeconds(3.0))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    CollapsedNotchGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, idleAnim);
                }
                else
                {
                    CollapsedNotchGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, null);
                    CollapsedNotchGlow.Opacity = 0.0;
                }
                break;
        }
    }

    private bool _isBinaryStreamActive = false;

    /// <summary>
    /// Starts the subtle vertical digital binary stream animation during the mascot's Working state.
    /// Hardware-accelerated and strictly clipped inside the screen-top notch cradle.
    /// </summary>
    private void StartBinaryStreamAnimation()
    {
        if (BinaryStreamOverlay == null) return;
        _isBinaryStreamActive = true;

        BinaryStreamOverlay.Visibility = Visibility.Visible;
        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220));
        BinaryStreamOverlay.BeginAnimation(OpacityProperty, fadeIn);

        // Hardware-accelerated 6-column vertical digital binary stream
        var animL1 = new DoubleAnimation(-54.0, 0.0, TimeSpan.FromSeconds(3.5)) { RepeatBehavior = RepeatBehavior.Forever };
        var animL2 = new DoubleAnimation(-54.0, 0.0, TimeSpan.FromSeconds(2.6)) { RepeatBehavior = RepeatBehavior.Forever };
        var animL3 = new DoubleAnimation(-54.0, 0.0, TimeSpan.FromSeconds(4.0)) { RepeatBehavior = RepeatBehavior.Forever };
        var animR3 = new DoubleAnimation(-54.0, 0.0, TimeSpan.FromSeconds(3.8)) { RepeatBehavior = RepeatBehavior.Forever };
        var animR2 = new DoubleAnimation(-54.0, 0.0, TimeSpan.FromSeconds(2.7)) { RepeatBehavior = RepeatBehavior.Forever };
        var animR1 = new DoubleAnimation(-54.0, 0.0, TimeSpan.FromSeconds(3.4)) { RepeatBehavior = RepeatBehavior.Forever };

        StreamTransformL1?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animL1);
        StreamTransformL2?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animL2);
        StreamTransformL3?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animL3);
        StreamTransformR3?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animR3);
        StreamTransformR2?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animR2);
        StreamTransformR1?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animR1);
    }

    /// <summary>
    /// Immediately halts binary stream animations and hides the overlay when Working state ends.
    /// Ensures zero background timer/rendering overhead while Idle.
    /// </summary>
    private void StopBinaryStreamAnimation()
    {
        if (!_isBinaryStreamActive && (BinaryStreamOverlay == null || BinaryStreamOverlay.Visibility == Visibility.Collapsed)) return;
        _isBinaryStreamActive = false;

        if (BinaryStreamOverlay != null)
        {
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180));
            fadeOut.Completed += (s, e) =>
            {
                if (!_isBinaryStreamActive)
                {
                    BinaryStreamOverlay.Visibility = Visibility.Collapsed;
                    StreamTransformL1?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                    StreamTransformL2?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                    StreamTransformL3?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                    StreamTransformR3?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                    StreamTransformR2?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                    StreamTransformR1?.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
                }
            };
            BinaryStreamOverlay.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    public void OpenOrbitSettings()
    {
        if (_lifecycleService.CurrentState == CompanionState.Hidden)
        {
            _lifecycleService.Show();
        }
        if (_lifecycleService.CurrentState == CompanionState.Collapsed)
        {
            _lifecycleService.RequestExpand();
        }

        Dispatcher.BeginInvoke(() =>
        {
            IslandPanel.NavigateToOrbitSettings();
            Activate();
            _overlayService.ReapplyTopmost(_hwnd);
        }, DispatcherPriority.Loaded);
    }

    private void OnHideRequested()
    {
        StopNotesTranslucencyAndRestore(immediate: true);
        IslandPanel.PauseHomeAnimations();
        _lifecycleService.Hide();
    }

    private void OnExitRequested()
    {
        Close();
        Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        _aiCursorOverlay?.HideImmediate();
        LowBatteryOutline?.BeginAnimation(OpacityProperty, null);
        StopProximityTracking();
        _proximityCursorTimer.Tick -= OnProximityCursorTimerTick;
        _systemFeedbackTimer.Stop();
        _systemFeedbackTimer.Tick -= OnSystemFeedbackTimerTick;
        if (_systemControlsService != null)
        {
            _systemControlsService.SystemVolumeChanged -= OnSystemVolumeChangedForMascot;
            _systemControlsService.BrightnessChanged -= OnSystemBrightnessChangedForMascot;
        }

        _chargingAtmosphereController?.Dispose();
        _chargingAtmosphereController = null;
        StopChargingPulseAnimation();
        _chargingCelebrationTimer.Stop();
        _chargingCelebrationTimer.Tick -= OnChargingCelebrationTimerTick;
        if (_batteryMonitorService != null)
        {
            _batteryMonitorService.ChargingStarted -= OnBatteryChargingStarted;
            _batteryMonitorService.ChargingStopped -= OnBatteryChargingStopped;
            _batteryMonitorService.BatteryPercentageChanged -= OnBatteryPercentageChanged;
            _batteryMonitorService.Stop();
        }

        CancelFileDockAutoCollapse();
        if (FileDockPanel != null)
        {
            FileDockPanel.FilesDropped -= OnFileDockPanelFilesDropped;
        }
        DisableMascotClipboardListener();
        if (_hwnd != IntPtr.Zero)
        {
            HwndSource.FromHwnd(_hwnd)?.RemoveHook(ClipboardWndProc);
        }
        StopNotesTranslucencyAndRestore(immediate: true);

        if (IslandPanel != null)
        {
            IslandPanel.NotesActivityDetected -= OnNotesUserActivityDetected;
            IslandPanel.NotesTranslucencySettingsChanged -= OnNotesTranslucencySettingsChanged;
        }

        MouseEnter -= OnWindowMouseEnterForNotes;
        PreviewMouseMove -= OnWindowPreviewMouseMoveForNotes;
        PreviewMouseDown -= OnWindowPreviewMouseInputForNotes;
        PreviewMouseUp -= OnWindowPreviewMouseInputForNotes;
        PreviewMouseWheel -= OnWindowPreviewMouseInputForNotes;
        PreviewKeyDown -= OnWindowPreviewKeyInputForNotes;
        PreviewKeyUp -= OnWindowPreviewKeyInputForNotes;
        PreviewTextInput -= OnWindowPreviewTextInputForNotes;

        if (_foregroundWinEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundWinEventHook);
            _foregroundWinEventHook = IntPtr.Zero;
        }
        _foregroundWinEventDelegate = null;

        if (_annotationOverlayWindow != null)
        {
            try
            {
                _annotationOverlayWindow.ClearAllStrokes();
                _annotationOverlayWindow.Close();
            }
            catch { }
            _annotationOverlayWindow = null;
        }

        base.OnClosed(e);
    }

    #endregion

    #region Quick Notes Auto-Translucency

    private DispatcherTimer? _notesInactivityTimer;
    private bool _isNotesTranslucent;
    private double _currentNotesTargetOpacity = 1.0;
    private Point _lastNotesMousePosition = new(-9999, -9999);
    private const int NotesFadeToTranslucentMs = 500;
    private const int NotesRestoreOpacityMs = 240;

    private bool IsQuickNotesActiveForTranslucency()
    {
        return IslandPanel != null &&
               IslandPanel.IsNotesModeActive &&
               _lifecycleService != null &&
               _lifecycleService.CurrentState != CompanionState.Collapsed &&
               _lifecycleService.CurrentState != CompanionState.Hidden;
    }

    private void StartNotesTranslucencyMonitoring()
    {
        _lastNotesMousePosition = new Point(-9999, -9999);
        RegisterNotesActivity();
    }

    private void OnWindowMouseEnterForNotes(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!IsQuickNotesActiveForTranslucency()) return;
        _lastNotesMousePosition = e.GetPosition(this);
        RegisterNotesActivity();
    }

    private void OnWindowPreviewMouseMoveForNotes(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!IsQuickNotesActiveForTranslucency()) return;
        var pos = e.GetPosition(this);
        if ((pos - _lastNotesMousePosition).LengthSquared < 1.0)
        {
            return;
        }
        _lastNotesMousePosition = pos;
        RegisterNotesActivity();
    }

    private void OnWindowPreviewMouseInputForNotes(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!IsQuickNotesActiveForTranslucency()) return;
        RegisterNotesActivity();
    }

    private void OnWindowPreviewKeyInputForNotes(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!IsQuickNotesActiveForTranslucency()) return;
        RegisterNotesActivity();
    }

    private void OnWindowPreviewTextInputForNotes(object sender, System.Windows.Input.TextCompositionEventArgs e)
    {
        if (!IsQuickNotesActiveForTranslucency()) return;
        RegisterNotesActivity();
    }

    private void OnNotesUserActivityDetected()
    {
        if (!IsQuickNotesActiveForTranslucency()) return;
        RegisterNotesActivity();
    }

    private void OnNotesTranslucencySettingsChanged()
    {
        if (!IsQuickNotesActiveForTranslucency()) return;

        if (!_settingsService.CurrentSettings.QuickNotesAutoTranslucency)
        {
            StopNotesTranslucencyAndRestore(immediate: false);
            return;
        }

        RegisterNotesActivity();
    }

    private void RegisterNotesActivity()
    {
        if (!IsQuickNotesActiveForTranslucency()) return;

        var settings = _settingsService.CurrentSettings;
        if (!settings.QuickNotesAutoTranslucency)
        {
            StopNotesTranslucencyAndRestore(immediate: false);
            return;
        }

        EnsureNotesInactivityTimer();
        int delaySeconds = Math.Clamp(settings.QuickNotesIdleDelaySeconds, 2, 30);
        _notesInactivityTimer!.Interval = TimeSpan.FromSeconds(delaySeconds);
        _notesInactivityTimer.Stop();
        _notesInactivityTimer.Start();

        if (_isNotesTranslucent || _currentNotesTargetOpacity < 0.999)
        {
            RestoreNotesFullOpacity(immediate: false);
        }
    }

    private void EnsureNotesInactivityTimer()
    {
        if (_notesInactivityTimer != null) return;

        _notesInactivityTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _notesInactivityTimer.Tick += OnNotesInactivityTimerTick;
    }

    private void OnNotesInactivityTimerTick(object? sender, EventArgs e)
    {
        _notesInactivityTimer?.Stop();

        if (!IsQuickNotesActiveForTranslucency()) return;

        var settings = _settingsService.CurrentSettings;
        if (!settings.QuickNotesAutoTranslucency) return;

        // Defer translucency while user is dragging settings sliders or using the Export dialog
        if (IslandPanel.IsNotesInteractionHolding)
        {
            RegisterNotesActivity();
            return;
        }

        double targetOpacity = Math.Clamp(settings.QuickNotesTranslucentOpacityPercent / 100.0, 0.10, 0.80);
        AnimateNotesOpacity(targetOpacity, NotesFadeToTranslucentMs);
    }

    private void StopNotesTranslucencyAndRestore(bool immediate)
    {
        if (_notesInactivityTimer != null)
        {
            _notesInactivityTimer.Stop();
        }

        RestoreNotesFullOpacity(immediate);
    }

    private void RestoreNotesFullOpacity(bool immediate)
    {
        _isNotesTranslucent = false;
        _currentNotesTargetOpacity = 1.0;

        if (immediate)
        {
            if (RootLayout != null)
            {
                RootLayout.BeginAnimation(OpacityProperty, null);
                RootLayout.Opacity = 1.0;
            }
            if (CollapsedNotchOutline != null)
            {
                CollapsedNotchOutline.BeginAnimation(OpacityProperty, null);
                CollapsedNotchOutline.Opacity = 1.0;
            }
            if (MascotNotchBoundaryIndicator != null)
            {
                MascotNotchBoundaryIndicator.BeginAnimation(OpacityProperty, null);
                MascotNotchBoundaryIndicator.Opacity = 1.0;
            }
            return;
        }

        if (RootLayout == null) return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(NotesRestoreOpacityMs);

        var rootAnim = new DoubleAnimation(1.0, duration) { EasingFunction = ease };
        rootAnim.Completed += (s, ev) =>
        {
            if (!_isNotesTranslucent && _currentNotesTargetOpacity >= 0.999)
            {
                RootLayout.BeginAnimation(OpacityProperty, null);
                RootLayout.Opacity = 1.0;
            }
        };
        RootLayout.BeginAnimation(OpacityProperty, rootAnim);

        if (CollapsedNotchOutline != null)
        {
            var outlineAnim = new DoubleAnimation(1.0, duration) { EasingFunction = ease };
            outlineAnim.Completed += (s, ev) =>
            {
                if (!_isNotesTranslucent && _currentNotesTargetOpacity >= 0.999)
                {
                    CollapsedNotchOutline.BeginAnimation(OpacityProperty, null);
                    CollapsedNotchOutline.Opacity = 1.0;
                }
            };
            CollapsedNotchOutline.BeginAnimation(OpacityProperty, outlineAnim);
        }

        if (MascotNotchBoundaryIndicator != null)
        {
            var shelfAnim = new DoubleAnimation(1.0, duration) { EasingFunction = ease };
            shelfAnim.Completed += (s, ev) =>
            {
                if (!_isNotesTranslucent && _currentNotesTargetOpacity >= 0.999)
                {
                    MascotNotchBoundaryIndicator.BeginAnimation(OpacityProperty, null);
                    MascotNotchBoundaryIndicator.Opacity = 1.0;
                }
            };
            MascotNotchBoundaryIndicator.BeginAnimation(OpacityProperty, shelfAnim);
        }
    }

    private void AnimateNotesOpacity(double targetOpacity, int durationMs)
    {
        if (RootLayout == null) return;

        _isNotesTranslucent = true;
        _currentNotesTargetOpacity = targetOpacity;

        double borderOpacity = Math.Max(targetOpacity, 0.75);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var rootAnim = new DoubleAnimation(targetOpacity, duration) { EasingFunction = ease };
        rootAnim.Completed += (s, ev) =>
        {
            if (_isNotesTranslucent && Math.Abs(_currentNotesTargetOpacity - targetOpacity) < 0.001)
            {
                RootLayout.BeginAnimation(OpacityProperty, null);
                RootLayout.Opacity = targetOpacity;
            }
        };
        RootLayout.BeginAnimation(OpacityProperty, rootAnim);

        if (CollapsedNotchOutline != null)
        {
            var outlineAnim = new DoubleAnimation(borderOpacity, duration) { EasingFunction = ease };
            outlineAnim.Completed += (s, ev) =>
            {
                if (_isNotesTranslucent && Math.Abs(_currentNotesTargetOpacity - targetOpacity) < 0.001)
                {
                    CollapsedNotchOutline.BeginAnimation(OpacityProperty, null);
                    CollapsedNotchOutline.Opacity = borderOpacity;
                }
            };
            CollapsedNotchOutline.BeginAnimation(OpacityProperty, outlineAnim);
        }

        if (MascotNotchBoundaryIndicator != null)
        {
            var shelfAnim = new DoubleAnimation(borderOpacity, duration) { EasingFunction = ease };
            shelfAnim.Completed += (s, ev) =>
            {
                if (_isNotesTranslucent && Math.Abs(_currentNotesTargetOpacity - targetOpacity) < 0.001)
                {
                    MascotNotchBoundaryIndicator.BeginAnimation(OpacityProperty, null);
                    MascotNotchBoundaryIndicator.Opacity = borderOpacity;
                }
            };
            MascotNotchBoundaryIndicator.BeginAnimation(OpacityProperty, shelfAnim);
        }
    }

    #endregion

    #region Charging Animation & Progress Border

    private void OnBatteryChargingStarted(BatteryStateSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!snapshot.HasBattery || !snapshot.IsCharging) return;

            _isChargingCelebrationActive = true;
            _chargingCelebrationTimer.Stop();
            _chargingCelebrationTimer.Interval = TimeSpan.FromSeconds(10);
            _chargingCelebrationTimer.Start();

            AnimateChargingProgress(snapshot.BatteryPercent, immediate: !_isChargingBorderVisible);
            _chargingAtmosphereController?.SetChargingState(true);
            SyncLowBatteryVisualState();
            SyncChargingVisualState();
        });
    }

    private void OnBatteryChargingStopped(BatteryStateSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _chargingCelebrationTimer.Stop();
            _isChargingCelebrationActive = false;
            _isChargingHoverActive = false;
            _chargingAtmosphereController?.SetChargingState(false);
            SyncChargingVisualState();
            SyncLowBatteryVisualState();
        });
    }

    private void OnBatteryPercentageChanged(int percent)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // Only update the progress border smoothly; never restart the 10s timer or facial animations
            AnimateChargingProgress(percent, immediate: !_isChargingBorderVisible);
            SyncLowBatteryVisualState();
        });
    }

    private void OnChargingCelebrationTimerTick(object? sender, EventArgs e)
    {
        _chargingCelebrationTimer.Stop();
        _isChargingCelebrationActive = false;
        SyncChargingVisualState();
    }

    private bool IsChargingVisualEligible()
    {
        bool isCollapsed = _lifecycleService == null || _lifecycleService.CurrentState == CompanionState.Collapsed;
        return isCollapsed &&
               !_isQuickActionsOpen &&
               !_isHoverExpanding &&
               !_isTransitioningToFullExpand &&
               !_isFileDockOpen &&
               !_isFileDockTransitioning &&
               !_isVoiceModeActive &&
               !_isAnnotationModeActive &&
               !_isAiGenerating &&
               !_isAiResponseBubbleOpen &&
               !PillMascot.IsExpanded;
    }

    private void SyncLowBatteryVisualState()
    {
        var state = _batteryMonitorService?.CurrentState;
        bool isLow = state is { HasBattery: true, IsCharging: false, BatteryPercent: > 0 and <= 30 };
        bool isSevere = isLow && state!.Value.BatteryPercent <= 20;

        PillMascot?.SetLowBatteryState(isLow, isSevere);

        bool shouldShowBorder = isLow &&
                                IsChargingVisualEligible() &&
                                !_isSystemFeedbackBorderVisible &&
                                _currentAgentState == Orbit.Models.AgentState.Idle &&
                                !PillMascot.IsHoldingDoneState;

        if (LowBatteryOutline == null || _isLowBatteryBorderVisible == shouldShowBorder) return;
        _isLowBatteryBorderVisible = shouldShowBorder;

        if (shouldShowBorder)
        {
            LowBatteryOutline.Visibility = Visibility.Visible;
            var breathe = new DoubleAnimation(0.25, 0.72, TimeSpan.FromSeconds(1.3))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            LowBatteryOutline.BeginAnimation(OpacityProperty, breathe);
        }
        else
        {
            LowBatteryOutline.BeginAnimation(OpacityProperty, null);
            LowBatteryOutline.Opacity = 0.0;
            LowBatteryOutline.Visibility = Visibility.Collapsed;
        }
    }

    private void SyncChargingVisualState()
    {
        bool isChargingNow = _batteryMonitorService?.CurrentState is { HasBattery: true, IsCharging: true };
        bool eligible = isChargingNow && IsChargingVisualEligible() && !_isSystemFeedbackBorderVisible;
        bool shouldShow = eligible && (_isChargingCelebrationActive || _isChargingHoverActive);

        SetChargingBorderVisible(shouldShow);
        PillMascot?.SetChargingVisualActive(shouldShow);
    }

    private void SetChargingBorderVisible(bool visible)
    {
        if (ChargingTrackOutline == null || ChargingProgressOutline == null) return;
        if (_isChargingBorderVisible == visible) return;
        _isChargingBorderVisible = visible;

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

        if (visible)
        {
            ChargingTrackOutline.Visibility = Visibility.Visible;
            ChargingProgressOutline.Visibility = Visibility.Visible;
            if (ChargingPulseGlowOutline != null) ChargingPulseGlowOutline.Visibility = Visibility.Visible;
            if (ChargingPulseCoreOutline != null) ChargingPulseCoreOutline.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            ChargingTrackOutline.BeginAnimation(OpacityProperty, fadeIn);
            ChargingProgressOutline.BeginAnimation(OpacityProperty, fadeIn);
            StartChargingPulseAnimation();
        }
        else
        {
            StopChargingPulseAnimation();

            var fadeOutTrack = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
            fadeOutTrack.Completed += (_, _) =>
            {
                if (!_isChargingBorderVisible && ChargingTrackOutline != null)
                {
                    ChargingTrackOutline.Visibility = Visibility.Collapsed;
                }
            };
            ChargingTrackOutline.BeginAnimation(OpacityProperty, fadeOutTrack);

            var fadeOutProg = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };
            fadeOutProg.Completed += (_, _) =>
            {
                if (!_isChargingBorderVisible && ChargingProgressOutline != null)
                {
                    ChargingProgressOutline.Visibility = Visibility.Collapsed;
                }
            };
            ChargingProgressOutline.BeginAnimation(OpacityProperty, fadeOutProg);
        }
    }

    private void StartChargingPulseAnimation()
    {
        if (_isChargingPulseRunning) return;
        _isChargingPulseRunning = true;

        ApplyChargingPulse(0.0);

        if (!IsLoaded) return;

        var pulseAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(1800))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        BeginAnimation(ChargingPulsePhaseProperty, pulseAnim);
    }

    private void StopChargingPulseAnimation()
    {
        if (_isChargingPulseRunning)
        {
            _isChargingPulseRunning = false;
            BeginAnimation(ChargingPulsePhaseProperty, null);
            ChargingPulsePhase = 0.0;
        }

        if (ChargingPulseGlowOutline != null)
        {
            ChargingPulseGlowOutline.Opacity = 0.0;
            ChargingPulseGlowOutline.Visibility = Visibility.Collapsed;
        }
        if (ChargingPulseCoreOutline != null)
        {
            ChargingPulseCoreOutline.Opacity = 0.0;
            ChargingPulseCoreOutline.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyChargingPulse(double phase)
    {
        if (ChargingPulseGlowOutline == null || ChargingPulseCoreOutline == null) return;

        if (!_isChargingBorderVisible || !_isChargingPulseRunning)
        {
            ChargingPulseGlowOutline.Opacity = 0.0;
            ChargingPulseCoreOutline.Opacity = 0.0;
            return;
        }

        var layout = ComputeChargingPulseLayout(_chargingNotchPathLength, ChargingProgress, phase);
        if (layout.Envelope <= 0.001 || layout.GlowLength <= 0.001)
        {
            ChargingPulseGlowOutline.Opacity = 0.0;
            ChargingPulseCoreOutline.Opacity = 0.0;
            return;
        }

        double gapTail = Math.Max(10.0, _chargingNotchPathLength * 2.0);

        double glowThickness = Math.Max(0.1, ChargingPulseGlowOutline.StrokeThickness);
        ChargingPulseGlowOutline.StrokeDashArray = new System.Windows.Media.DoubleCollection
        {
            0.0,
            layout.GlowStart / glowThickness,
            layout.GlowLength / glowThickness,
            gapTail / glowThickness
        };
        ChargingPulseGlowOutline.StrokeDashOffset = 0.0;
        ChargingPulseGlowOutline.Opacity = layout.Envelope * 0.78;

        double coreThickness = Math.Max(0.1, ChargingPulseCoreOutline.StrokeThickness);
        ChargingPulseCoreOutline.StrokeDashArray = new System.Windows.Media.DoubleCollection
        {
            0.0,
            layout.CoreStart / coreThickness,
            layout.CoreLength / coreThickness,
            gapTail / coreThickness
        };
        ChargingPulseCoreOutline.StrokeDashOffset = 0.0;
        ChargingPulseCoreOutline.Opacity = layout.Envelope * 0.96;
    }

    internal readonly record struct ChargingPulseLayout(
        double GlowStart,
        double GlowLength,
        double CoreStart,
        double CoreLength,
        double Envelope);

    internal static ChargingPulseLayout ComputeChargingPulseLayout(double totalLength, double progress, double phase)
    {
        double clampedProgress = Math.Clamp(progress, 0.0, 1.0);
        double filledLength = clampedProgress * Math.Max(0.0, totalLength);
        if (filledLength < 4.0)
        {
            return new ChargingPulseLayout(0, 0, 0, 0, 0);
        }

        // ~10% of total outline length, gracefully scaled down if battery % is very low
        double glowLength = Math.Min(totalLength * 0.10, filledLength * 0.65);
        double coreLength = glowLength * 0.50;

        double clampedPhase = Math.Clamp(phase, 0.0, 1.0);
        double travelDistance = Math.Max(0.0, filledLength - glowLength);
        double glowStart = clampedPhase * travelDistance;
        double coreStart = glowStart + (glowLength - coreLength) * 0.5;

        // Smoothstep fade-in / fade-out at travel endpoints for seamless looping
        double fadeIn = Math.Clamp(clampedPhase / 0.15, 0.0, 1.0);
        double fadeOut = Math.Clamp((1.0 - clampedPhase) / 0.15, 0.0, 1.0);
        double t = Math.Min(fadeIn, fadeOut);
        double envelope = t * t * (3.0 - 2.0 * t);

        return new ChargingPulseLayout(glowStart, glowLength, coreStart, coreLength, envelope);
    }

    private void AnimateChargingProgress(int batteryPercent, bool immediate = false)
    {
        if (batteryPercent < 0) return;
        double target = Math.Clamp(batteryPercent / 100.0, 0.0, 1.0);

        if (immediate || !IsLoaded)
        {
            BeginAnimation(ChargingProgressProperty, null);
            ChargingProgress = target;
            return;
        }

        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(350))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(ChargingProgressProperty, anim);
    }

    private void ApplyChargingBorderDashArray(double progress)
    {
        if (ChargingProgressOutline == null) return;

        double thickness = Math.Max(0.1, ChargingProgressOutline.StrokeThickness);
        double totalUnits = Math.Max(1.0, _chargingNotchPathLength / thickness);
        double clamped = Math.Clamp(progress, 0.0, 1.0);
        double filledUnits = clamped * totalUnits;

        if (filledUnits <= 0.001)
        {
            ChargingProgressOutline.StrokeDashArray = new System.Windows.Media.DoubleCollection { 0.0, totalUnits };
        }
        else
        {
            ChargingProgressOutline.StrokeDashArray = new System.Windows.Media.DoubleCollection { filledUnits, totalUnits };
        }
        ChargingProgressOutline.StrokeDashOffset = 0.0;
    }

    private static double ComputeGeometryLength(System.Windows.Media.Geometry? geometry)
    {
        if (geometry == null) return 152.0;

        var flattened = geometry.GetFlattenedPathGeometry(0.25, System.Windows.Media.ToleranceType.Absolute);
        double totalLength = 0.0;

        foreach (var figure in flattened.Figures)
        {
            Point current = figure.StartPoint;
            foreach (var segment in figure.Segments)
            {
                if (segment is System.Windows.Media.LineSegment line)
                {
                    totalLength += (line.Point - current).Length;
                    current = line.Point;
                }
                else if (segment is System.Windows.Media.PolyLineSegment poly)
                {
                    foreach (var pt in poly.Points)
                    {
                        totalLength += (pt - current).Length;
                        current = pt;
                    }
                }
            }
        }

        return totalLength > 1.0 ? totalLength : 152.0;
    }

    #endregion

    #region Layer 3: Temporary System Feedback (Volume & Brightness)

    private async Task InitializeSystemControlsAndSeedBaselineAsync()
    {
        if (_systemControlsService == null) return;

        await _systemControlsService.InitializeAsync();

        await Dispatcher.InvokeAsync(() =>
        {
            if (_systemControlsService == null) return;

            _lastSystemVolumePct = _systemControlsService.GetSystemVolumePercentage();
            var volStatus = _systemControlsService.GetStatus(SystemControlType.SystemVolume);
            _lastSystemVolumeMuted = volStatus.IsAvailable && !volStatus.IsEnabled;
            _hasSystemVolumeBaseline = true;

            var brightness = _systemControlsService.GetBrightnessStatus();
            _isBrightnessFeedbackSupported = brightness.IsAvailable;
            if (brightness.IsAvailable && brightness.CurrentPercentage is >= 0 and <= 100)
            {
                _lastSystemBrightnessPct = brightness.CurrentPercentage;
                _hasSystemBrightnessBaseline = true;
            }
        });
    }

    private void OnSystemVolumeChangedForMascot(int percentage, bool isMuted)
    {
        Dispatcher.BeginInvoke(() =>
        {
            int clamped = Math.Clamp(percentage, 0, 100);
            if (!_hasSystemVolumeBaseline)
            {
                _lastSystemVolumePct = clamped;
                _lastSystemVolumeMuted = isMuted;
                _hasSystemVolumeBaseline = true;
                return;
            }

            if (clamped == _lastSystemVolumePct && isMuted == _lastSystemVolumeMuted)
            {
                return;
            }

            _lastSystemVolumePct = clamped;
            _lastSystemVolumeMuted = isMuted;

            if (!IsChargingVisualEligible()) return;

            TriggerSystemFeedback(
                SystemControlType.SystemVolume,
                clamped,
                isMuted,
                BrushVolumeFeedbackTrack,
                BrushVolumeFeedbackProgress,
                ColorVolumeFeedbackGlow);
        });
    }

    private void OnSystemBrightnessChangedForMascot(int percentage)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (percentage < 0 || percentage > 100) return;

            if (!_hasSystemBrightnessBaseline)
            {
                _lastSystemBrightnessPct = percentage;
                _hasSystemBrightnessBaseline = true;
                _isBrightnessFeedbackSupported = true;
                return;
            }

            if (!_isBrightnessFeedbackSupported && _systemControlsService != null)
            {
                _isBrightnessFeedbackSupported = _systemControlsService.GetBrightnessStatus().IsAvailable;
                if (!_isBrightnessFeedbackSupported) return;
            }

            if (percentage == _lastSystemBrightnessPct)
            {
                return;
            }

            _lastSystemBrightnessPct = percentage;

            if (!IsChargingVisualEligible()) return;

            TriggerSystemFeedback(
                SystemControlType.Brightness,
                percentage,
                isMuted: false,
                BrushBrightnessFeedbackTrack,
                BrushBrightnessFeedbackProgress,
                ColorBrightnessFeedbackGlow);
        });
    }

    private void TriggerSystemFeedback(
        SystemControlType controlType,
        int percentage,
        bool isMuted,
        System.Windows.Media.Brush trackBrush,
        System.Windows.Media.Brush progressBrush,
        System.Windows.Media.Color glowColor)
    {
        if (SystemFeedbackTrackOutline != null)
        {
            SystemFeedbackTrackOutline.Stroke = trackBrush;
        }
        if (SystemFeedbackProgressOutline != null)
        {
            SystemFeedbackProgressOutline.Stroke = progressBrush;
        }
        if (SystemFeedbackProgressGlow != null)
        {
            SystemFeedbackProgressGlow.Color = glowColor;
        }

        double targetProgress = isMuted ? 0.0 : Math.Clamp(percentage / 100.0, 0.0, 1.0);
        AnimateSystemFeedbackProgress(targetProgress, immediate: !_isSystemFeedbackBorderVisible);
        SetSystemFeedbackBorderVisible(true);

        // Temporarily override charging border if active, without touching _chargingCelebrationTimer
        SyncChargingVisualState();
        SyncLowBatteryVisualState();

        PillMascot?.ShowSystemFeedback(controlType, percentage, isMuted);

        // Reset 1.2s inactivity timer without restarting any fade-in animation
        _systemFeedbackTimer.Stop();
        _systemFeedbackTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _systemFeedbackTimer.Start();
    }

    private void OnSystemFeedbackTimerTick(object? sender, EventArgs e)
    {
        _systemFeedbackTimer.Stop();
        HideSystemFeedbackVisuals(immediate: false);
    }

    private void HideSystemFeedbackVisuals(bool immediate)
    {
        SetSystemFeedbackBorderVisible(false, immediate);
        PillMascot?.HideSystemFeedback(immediate);
        SyncChargingVisualState();
        SyncLowBatteryVisualState();
    }

    private void SetSystemFeedbackBorderVisible(bool visible, bool immediate = false)
    {
        if (SystemFeedbackTrackOutline == null || SystemFeedbackProgressOutline == null) return;
        if (_isSystemFeedbackBorderVisible == visible) return;
        _isSystemFeedbackBorderVisible = visible;

        if (immediate || !IsLoaded)
        {
            SystemFeedbackTrackOutline.BeginAnimation(OpacityProperty, null);
            SystemFeedbackProgressOutline.BeginAnimation(OpacityProperty, null);
            SystemFeedbackTrackOutline.Opacity = visible ? 1.0 : 0.0;
            SystemFeedbackProgressOutline.Opacity = visible ? 1.0 : 0.0;
            SystemFeedbackTrackOutline.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            SystemFeedbackProgressOutline.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        if (visible)
        {
            SystemFeedbackTrackOutline.Visibility = Visibility.Visible;
            SystemFeedbackProgressOutline.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
            SystemFeedbackTrackOutline.BeginAnimation(OpacityProperty, fadeIn);
            SystemFeedbackProgressOutline.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            var fadeOutTrack = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            fadeOutTrack.Completed += (_, _) =>
            {
                if (!_isSystemFeedbackBorderVisible && SystemFeedbackTrackOutline != null)
                {
                    SystemFeedbackTrackOutline.Visibility = Visibility.Collapsed;
                }
            };
            SystemFeedbackTrackOutline.BeginAnimation(OpacityProperty, fadeOutTrack);

            var fadeOutProg = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            fadeOutProg.Completed += (_, _) =>
            {
                if (!_isSystemFeedbackBorderVisible && SystemFeedbackProgressOutline != null)
                {
                    SystemFeedbackProgressOutline.Visibility = Visibility.Collapsed;
                }
            };
            SystemFeedbackProgressOutline.BeginAnimation(OpacityProperty, fadeOutProg);
        }
    }

    private void AnimateSystemFeedbackProgress(double target, bool immediate)
    {
        double clamped = Math.Clamp(target, 0.0, 1.0);
        if (immediate || !IsLoaded)
        {
            BeginAnimation(SystemFeedbackProgressProperty, null);
            SystemFeedbackProgress = clamped;
            return;
        }

        var anim = new DoubleAnimation(clamped, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(SystemFeedbackProgressProperty, anim);
    }

    private void ApplySystemFeedbackDashArray(double progress)
    {
        if (SystemFeedbackProgressOutline == null) return;

        double thickness = Math.Max(0.1, SystemFeedbackProgressOutline.StrokeThickness);
        double totalUnits = Math.Max(1.0, _chargingNotchPathLength / thickness);
        double clamped = Math.Clamp(progress, 0.0, 1.0);
        double filledUnits = clamped * totalUnits;

        if (filledUnits <= 0.001)
        {
            SystemFeedbackProgressOutline.StrokeDashArray = new System.Windows.Media.DoubleCollection { 0.0, totalUnits };
        }
        else
        {
            SystemFeedbackProgressOutline.StrokeDashArray = new System.Windows.Media.DoubleCollection { filledUnits, totalUnits };
        }
        SystemFeedbackProgressOutline.StrokeDashOffset = 0.0;
    }

    #endregion

    #region Proximity Attention (Cursor Approach Tracking)

    private void SyncProximityTimerState()
    {
        bool shouldRun = IsVisible &&
                         _lifecycleService?.CurrentState == CompanionState.Collapsed &&
                         !_isQuickActionsOpen &&
                         !_isHoverExpanding &&
                         !_isTransitioningToFullExpand &&
                         !_isFileDockOpen &&
                         !_isFileDockTransitioning &&
                         !_isVoiceModeActive &&
                         !_isAnnotationModeActive &&
                         !PillMascot.IsExpanded;

        if (shouldRun)
        {
            if (!_proximityCursorTimer.IsEnabled)
            {
                _proximityCursorTimer.Start();
            }
        }
        else
        {
            StopProximityTracking();
        }
    }

    private void StopProximityTracking()
    {
        if (_proximityCursorTimer.IsEnabled)
        {
            _proximityCursorTimer.Stop();
        }
        if (_isCursorInProximityHalo)
        {
            _isCursorInProximityHalo = false;
            _proximityIdleTicks = 0;
            PillMascot?.OnWindowMouseLeave();
        }
    }

    private void OnProximityCursorTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsLoaded || _lifecycleService?.CurrentState != CompanionState.Collapsed)
        {
            StopProximityTracking();
            return;
        }

        if (!NativeMethods.GetCursorPos(out var pt))
        {
            return;
        }

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget == null)
        {
            return;
        }

        var fromDevice = source.CompositionTarget.TransformFromDevice;
        Point cursorDip = fromDevice.Transform(new Point(pt.X, pt.Y));

        double notchCenterX = Left + (Width / 2.0);
        double notchCenterY = Top + 16.0;
        double dx = cursorDip.X - notchCenterX;
        double dy = cursorDip.Y - notchCenterY;

        bool inside = IsWithinProximityHalo(dx, dy, _isCursorInProximityHalo);
        if (!inside)
        {
            if (_isCursorInProximityHalo)
            {
                _isCursorInProximityHalo = false;
                _proximityIdleTicks = 0;
                PillMascot?.OnWindowMouseLeave();
            }
            return;
        }

        bool moved = Math.Abs(pt.X - _lastProximityCursorPt.X) > 2 ||
                     Math.Abs(pt.Y - _lastProximityCursorPt.Y) > 2;
        if (moved)
        {
            _lastProximityCursorPt = pt;
            _proximityIdleTicks = 0;
        }
        else
        {
            _proximityIdleTicks++;
        }

        _isCursorInProximityHalo = true;

        if (_proximityIdleTicks >= ProximityIdleThresholdTicks)
        {
            // Relax back to center if cursor is parked motionless inside the halo
            PillMascot?.OnWindowMouseLeave();
            return;
        }

        try
        {
            Point relativeToMascot = PillMascot.PointFromScreen(new Point(pt.X, pt.Y));
            PillMascot.TrackCursor(relativeToMascot);
        }
        catch
        {
            // Ignore transient visual-tree disconnect
        }
    }

    internal static bool IsWithinProximityHalo(double dx, double dy, bool currentlyInside)
    {
        double maxAbsX = currentlyInside ? 240.0 : 210.0;
        double minY = currentlyInside ? -40.0 : -24.0;
        double maxY = currentlyInside ? 175.0 : 145.0;
        return Math.Abs(dx) <= maxAbsX && dy >= minY && dy <= maxY;
    }

    #endregion
}