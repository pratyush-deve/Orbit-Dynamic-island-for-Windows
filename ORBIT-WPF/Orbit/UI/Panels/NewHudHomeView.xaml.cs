using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Orbit.Core;
using Orbit.Integrations.Desktop;
using Orbit.Services.AiObserver;
using Orbit.Services.DevWorkspace;
using Orbit.Services.Hubs;
using Orbit.Services.Notes;
using Orbit.Services.SystemControls;
using Orbit.Services.SystemMonitor;
using Orbit.UI.Components;
using Orbit.UI.Effects;
using MediaPoint = System.Windows.Point;
using MediaBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace Orbit.UI.Panels;

/// <summary>
/// Redesigned diagonal-card New HUD home surface implementing IHudHomeSurface.
/// </summary>
public partial class NewHudHomeView : UserControl, IHudHomeSurface
{
    public const double DefaultExpandedWidth = 480.0;
    public const double DefaultExpandedHeight = 168.0;

    public HudTheme Theme => HudTheme.NewHud;
    public double TargetExpandedWidth => DefaultExpandedWidth;
    public double TargetExpandedHeight => DefaultExpandedHeight;

    public event Action? DevModeRequested;
    public event Action? ActiveAppsRequested;
    public event Action? AiAgentRequested;
    public event Action? ControlsRequested;
    public event Action? SocialHubRequested;
    public event Action? WorkHubRequested;
    public event Action? NotesRequested;
    public event Action? SystemMonitorRequested;
    public event Action? MobileRequested;
    public event Action? FileExplorerRequested;
    public event Action? HideRequested;

    private readonly NewHudCardAnimators _cardAnimators = new();
    private readonly List<Storyboard> _utilityStoryboards = new(4);

    // Optional service references for real live telemetry
    private readonly INotesService? _notesService;
    private readonly ISystemMonitorService? _systemMonitorService;
    private readonly IDevWorkspaceService? _devWorkspaceService;
    private readonly IWindowManager? _windowManager;
    private readonly IAgentStateManager? _agentStateManager;
    private readonly ISystemControlsService? _controlsService;
    private readonly ISocialHubService? _socialHubService;
    private readonly IWorkHubService? _workHubService;
    private readonly MobileDeviceViewModel? _mobileViewModel;

    // Drag-to-scroll state
    private bool _isDragging;
    private bool _hasDragged;
    private MediaPoint _dragStartPt;
    private double _dragStartOffset;
    private bool _isActive;
    private bool _disposed;

    private static readonly SolidColorBrush UtilityHoverBg = CreateFrozenBrush(WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

    public NewHudHomeView(
        INotesService? notesService = null,
        ISystemMonitorService? systemMonitorService = null,
        IDevWorkspaceService? devWorkspaceService = null,
        IWindowManager? windowManager = null,
        IAgentStateManager? agentStateManager = null,
        ISystemControlsService? controlsService = null,
        ISocialHubService? socialHubService = null,
        IWorkHubService? workHubService = null,
        MobileDeviceViewModel? mobileViewModel = null)
    {
        InitializeComponent();

        _notesService = notesService;
        _systemMonitorService = systemMonitorService;
        _devWorkspaceService = devWorkspaceService;
        _windowManager = windowManager;
        _agentStateManager = agentStateManager;
        _controlsService = controlsService;
        _socialHubService = socialHubService;
        _workHubService = workHubService;
        _mobileViewModel = mobileViewModel;

        InitializeCards();
        InitializeUtilityAnimations();

        IsVisibleChanged += (_, e) =>
        {
            if (_disposed) return;
            if (e.NewValue is true)
            {
                ResumeAnimations();
                RefreshTelemetry();
            }
            else
            {
                PauseAnimations();
            }
        };
    }

    private void InitializeCards()
    {
        Func<bool> suppressClick = () => _hasDragged;

        SlantedCard[] cards = [CardDev, CardApps, CardAi, CardCtrl, CardSocial, CardWork];
        foreach (var card in cards)
        {
            card.ShouldSuppressClick = suppressClick;
            card.CardHoverChanged += OnCardHoverChanged;
        }

        CardDev.CardClicked += _ => DevModeRequested?.Invoke();
        CardApps.CardClicked += _ => ActiveAppsRequested?.Invoke();
        CardAi.CardClicked += _ => AiAgentRequested?.Invoke();
        CardCtrl.CardClicked += _ => ControlsRequested?.Invoke();
        CardSocial.CardClicked += _ => SocialHubRequested?.Invoke();
        CardWork.CardClicked += _ => WorkHubRequested?.Invoke();

        _cardAnimators.RegisterDevCard(CardDev, () => IsCardInViewport(CardDev));
        _cardAnimators.RegisterAppsCard(CardApps, () => IsCardInViewport(CardApps));
        _cardAnimators.RegisterAiCard(CardAi, () => IsCardInViewport(CardAi));
        _cardAnimators.RegisterCtrlCard(CardCtrl, () => IsCardInViewport(CardCtrl));
        _cardAnimators.RegisterSocialCard(CardSocial, () => IsCardInViewport(CardSocial));
        _cardAnimators.RegisterWorkCard(CardWork, () => IsCardInViewport(CardWork));
    }

    private bool IsCardInViewport(SlantedCard card)
    {
        if (!_isActive || CardsViewport == null || CardsViewport.ViewportWidth <= 0)
        {
            return true;
        }

        try
        {
            var pt = card.TransformToAncestor(CardsViewport).Transform(new MediaPoint(0, 0));
            return pt.X + card.ActualWidth >= -120 && pt.X <= CardsViewport.ViewportWidth + 120;
        }
        catch
        {
            return true;
        }
    }

    private void InitializeUtilityAnimations()
    {
        // 1. Notes shimmer
        var notesSb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var notesAnim = new DoubleAnimation(-90, 185, TimeSpan.FromSeconds(3.6));
        Storyboard.SetTarget(notesAnim, NotesShimmerTransform);
        Storyboard.SetTargetProperty(notesAnim, new PropertyPath(TranslateTransform.XProperty));
        notesSb.Children.Add(notesAnim);
        _utilityStoryboards.Add(notesSb);

        // 2. System Health ECG trace
        var ecgSb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var ecgAnim = new DoubleAnimation(180, -180, TimeSpan.FromSeconds(2.4));
        Storyboard.SetTarget(ecgAnim, EcgWaveformPath);
        Storyboard.SetTargetProperty(ecgAnim, new PropertyPath(System.Windows.Shapes.Shape.StrokeDashOffsetProperty));
        ecgSb.Children.Add(ecgAnim);
        _utilityStoryboards.Add(ecgSb);

        // 3. Mobile 3 staggered pulse rings
        AddPulseRingStoryboard(MobileRing1, MobileRing1Scale, TimeSpan.Zero);
        AddPulseRingStoryboard(MobileRing2, MobileRing2Scale, TimeSpan.FromSeconds(1));
        AddPulseRingStoryboard(MobileRing3, MobileRing3Scale, TimeSpan.FromSeconds(2));

        // 4. File Explorer horizontal sweep
        var filesSb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var filesAnim = new DoubleAnimation(-75, 175, TimeSpan.FromSeconds(3.4));
        Storyboard.SetTarget(filesAnim, FilesSweepTransform);
        Storyboard.SetTargetProperty(filesAnim, new PropertyPath(TranslateTransform.XProperty));
        filesSb.Children.Add(filesAnim);
        _utilityStoryboards.Add(filesSb);
    }

    private void AddPulseRingStoryboard(UIElement ring, ScaleTransform scale, TimeSpan beginTime)
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever, BeginTime = beginTime };
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var sx = new DoubleAnimation(0.35, 5.0, TimeSpan.FromSeconds(3.0)) { EasingFunction = ease };
        Storyboard.SetTarget(sx, scale);
        Storyboard.SetTargetProperty(sx, new PropertyPath(ScaleTransform.ScaleXProperty));

        var sy = new DoubleAnimation(0.35, 5.0, TimeSpan.FromSeconds(3.0)) { EasingFunction = ease };
        Storyboard.SetTarget(sy, scale);
        Storyboard.SetTargetProperty(sy, new PropertyPath(ScaleTransform.ScaleYProperty));

        var op = new DoubleAnimation(0.9, 0.0, TimeSpan.FromSeconds(3.0)) { EasingFunction = ease };
        Storyboard.SetTarget(op, ring);
        Storyboard.SetTargetProperty(op, new PropertyPath(OpacityProperty));

        sb.Children.Add(sx);
        sb.Children.Add(sy);
        sb.Children.Add(op);
        _utilityStoryboards.Add(sb);
    }

    public void OnActivated()
    {
        _isActive = true;
        ResumeAnimations();
        RefreshTelemetry();
    }

    public void OnDeactivated()
    {
        _isActive = false;
        PauseAnimations();
    }

    public void PauseAnimations()
    {
        _cardAnimators.Pause();
        foreach (var sb in _utilityStoryboards)
        {
            sb.Stop(this);
        }
    }

    public void ResumeAnimations()
    {
        if (_disposed) return;
        _isActive = true;
        _cardAnimators.Start();
        foreach (var sb in _utilityStoryboards)
        {
            sb.Begin(this, true);
        }
    }

    public void ResetScroll()
    {
        CardsViewport?.ScrollToHorizontalOffset(0);
        CardDev.ResetHoverImmediate();
        CardApps.ResetHoverImmediate();
        CardAi.ResetHoverImmediate();
        CardCtrl.ResetHoverImmediate();
        CardSocial.ResetHoverImmediate();
        CardWork.ResetHoverImmediate();
    }

    public void RefreshTelemetry()
    {
        // Populate real status pills from live ORBIT services
        if (_devWorkspaceService != null)
        {
            int devCount = _devWorkspaceService.SelectedApps.Count;
            CardDev.StatusText = devCount == 1 ? "1 App" : $"{devCount} Apps";
            CardDev.DetailText = $"{devCount} selected developer {(devCount == 1 ? "app" : "apps")}";
        }
        else
        {
            CardDev.StatusText = "Workspace";
            CardDev.DetailText = "Developer workspace & quick launch";
        }

        if (_windowManager != null)
        {
            _ = RefreshActiveWindowsTelemetryAsync();
        }
        else
        {
            CardApps.StatusText = "Windows";
            CardApps.DetailText = "Active desktop window switcher";
        }

        if (_agentStateManager != null)
        {
            var st = _agentStateManager.AntigravitySession.State;
            CardAi.StatusText = st.ToString();
            CardAi.DetailText = $"ORBIT AI Agent • State: {st}";
        }
        else
        {
            CardAi.StatusText = "Ready";
            CardAi.DetailText = "ORBIT AI Agent & monitor";
        }

        if (_controlsService != null)
        {
            var vol = _controlsService.GetStatus(SystemControlType.SystemVolume);
            CardCtrl.StatusText = string.IsNullOrWhiteSpace(vol.StatusLabel) ? (vol.IsEnabled ? "On" : "Muted") : vol.StatusLabel;
            CardCtrl.DetailText = string.IsNullOrWhiteSpace(vol.Detail)
                ? $"System audio: {CardCtrl.StatusText}"
                : $"System audio • {vol.Detail}";
        }
        else
        {
            CardCtrl.StatusText = "Controls";
            CardCtrl.DetailText = "Wi-Fi, Bluetooth, Volume & ORBIT Settings";
        }

        if (_socialHubService != null)
        {
            int socialCount = _socialHubService.SelectedApps.Count;
            CardSocial.StatusText = $"{socialCount} Apps";
            CardSocial.DetailText = $"{socialCount} configured social {(socialCount == 1 ? "app" : "apps")}";
        }
        else
        {
            CardSocial.StatusText = "Social";
            CardSocial.DetailText = "Social & messaging hub";
        }

        if (_workHubService != null)
        {
            int workCount = _workHubService.SelectedApps.Count;
            CardWork.StatusText = $"{workCount} Apps";
            CardWork.DetailText = $"{workCount} configured productivity {(workCount == 1 ? "app" : "apps")}";
        }
        else
        {
            CardWork.StatusText = "Work";
            CardWork.DetailText = "Work & productivity hub";
        }

        UpdateDefaultFooterTelemetry();
    }

    private async Task RefreshActiveWindowsTelemetryAsync()
    {
        if (_windowManager == null || _disposed) return;
        try
        {
            var windows = await _windowManager.GetOpenWindowsAsync();
            if (_disposed) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                int winCount = windows.Count;
                CardApps.StatusText = $"{winCount} Running";
                CardApps.DetailText = $"{winCount} active desktop {(winCount == 1 ? "window" : "windows")}";
            });
        }
        catch
        {
            // Keep existing label if enumeration fails
        }
    }

    private void UpdateDefaultFooterTelemetry()
    {
        // Bottom footer removed to maintain compact 480x168 island size
    }

    private void OnCardHoverChanged(SlantedCard card, bool hovered)
    {
    }

    private void OnUtilityRowMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Border row) return;
        row.Background = UtilityHoverBg;
    }

    private void OnUtilityRowMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border row)
        {
            row.Background = MediaBrushes.Transparent;
        }
    }

    private void OnNotesRowClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        NotesRequested?.Invoke();
    }

    private void OnHealthRowClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SystemMonitorRequested?.Invoke();
    }

    private void OnMobileRowClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        MobileRequested?.Invoke();
    }

    private void OnFilesRowClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        FileExplorerRequested?.Invoke();
    }

    private void OnHideButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HideRequested?.Invoke();
    }

    private void OnCardsViewportPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (CardsViewport.ScrollableWidth <= 0) return;
        double next = Math.Clamp(CardsViewport.HorizontalOffset - (e.Delta * 0.75), 0, CardsViewport.ScrollableWidth);
        CardsViewport.ScrollToHorizontalOffset(next);
        e.Handled = true;
    }

    private void OnCardsViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _hasDragged = false;
        _dragStartPt = e.GetPosition(CardsViewport);
        _dragStartOffset = CardsViewport.HorizontalOffset;
    }

    private void OnCardsViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _isDragging = false;
            return;
        }

        var currentPt = e.GetPosition(CardsViewport);
        double dx = currentPt.X - _dragStartPt.X;
        if (Math.Abs(dx) > 6)
        {
            _hasDragged = true;
            CardsViewport.CaptureMouse();
        }
        if (_hasDragged)
        {
            double next = Math.Clamp(_dragStartOffset - dx * 1.25, 0, CardsViewport.ScrollableWidth);
            CardsViewport.ScrollToHorizontalOffset(next);
        }
    }

    private void OnCardsViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            if (CardsViewport.IsMouseCaptured)
            {
                CardsViewport.ReleaseMouseCapture();
            }
            if (_hasDragged)
            {
                e.Handled = true;
                Dispatcher.BeginInvoke(() => _hasDragged = false, System.Windows.Threading.DispatcherPriority.Background);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isActive = false;

        _cardAnimators.Dispose();
        foreach (var sb in _utilityStoryboards)
        {
            sb.Stop(this);
        }
        _utilityStoryboards.Clear();
    }

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
