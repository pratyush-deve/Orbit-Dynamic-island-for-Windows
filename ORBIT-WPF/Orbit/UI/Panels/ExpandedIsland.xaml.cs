using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Orbit.Core;
using Orbit.Integrations.Desktop;
using Orbit.Services;
using Orbit.Services.AiObserver;
using Orbit.Services.DevWorkspace;
using Orbit.Services.Hubs;
using Orbit.Services.Notes;
using Orbit.Services.SystemControls;
using Orbit.Services.SystemMonitor;
using Orbit.UI.Mascot;

namespace Orbit.UI.Panels;

/// <summary>
/// Interaction logic for ExpandedIsland.xaml.
/// Controls island actions, body content transitions, Active Apps management view,
/// top-right hide command, task manager shortcut, and card navigation.
/// </summary>
public partial class ExpandedIsland : UserControl
{
    private const string LogCategory = "EXPANDED_ISLAND";

    public event Action? CollapseRequested;
    public event Action? HideRequested;
    public event Action<double>? DesiredHeightChanged;

    public EyeMascot Mascot => IslandMascot;
    public Orbit.UI.Components.NavigationCard? CardDevMode => (_activeHomeSurface as OldHudHomeView)?.CardDevMode;
    public Orbit.UI.Components.NavigationCard? CardControls => (_activeHomeSurface as OldHudHomeView)?.CardControls;
    public bool IsInActiveAppsView { get; private set; }
    public bool IsInControlsView { get; private set; }
    public bool IsInDevModeView { get; private set; }
    public bool IsInManageAppsView { get; private set; }
    public bool IsInAiMonitorView { get; private set; }
    public bool IsInSocialHubView { get; private set; }
    public bool IsInManageSocialAppsView { get; private set; }
    public bool IsInWorkHubView { get; private set; }
    public bool IsInManageWorkAppsView { get; private set; }
    public bool IsInNotesView { get; private set; }
    public bool IsNotesModeActive => IsInNotesView;
    public bool IsNotesInteractionHolding => IsInNotesView && (NotesPanel.IsExportDialogOpen || NotesPanel.IsSliderDragging);
    public bool IsInSystemMonitorView { get; private set; }
    public bool IsInMobileView { get; private set; }
    public bool IsInOrbitSettingsView { get; private set; }
    public bool IsMobileModeActive => IsInMobileView;
    public HudTheme CurrentHudTheme => _activeHomeSurface?.Theme ?? HudTheme.OldHud;
    public double CurrentHomeExpandedWidth => _activeHomeSurface?.TargetExpandedWidth ?? MainWindow.ExpandedWidth;
    public double CurrentHomeExpandedHeight => _activeHomeSurface?.TargetExpandedHeight ?? MainWindow.ExpandedHeight;
    public bool IsOnHomeView =>
        !IsInActiveAppsView && !IsInControlsView && !IsInDevModeView && !IsInManageAppsView &&
        !IsInAiMonitorView && !IsInSocialHubView && !IsInManageSocialAppsView &&
        !IsInWorkHubView && !IsInManageWorkAppsView && !IsInNotesView &&
        !IsInSystemMonitorView && !IsInMobileView && !IsInOrbitSettingsView;

    public event Action<bool>? NotesModeChanged;
    public event Action<bool>? AiModeChanged;
    public event Action<bool>? MobileModeChanged;
    public event Action<HudTheme>? ThemeSwitched;
    public event Action? NotesActivityDetected;
    public event Action? NotesTranslucencySettingsChanged;

    private IAgentStateManager? _agentStateManager;
    private ISocialHubService? _socialHubService;
    private IWorkHubService? _workHubService;
    private ISystemMonitorService? _systemMonitorService;
    private ISettingsService? _settingsService;
    private INotesService? _notesService;
    private IWindowManager? _windowManager;
    private IDevWorkspaceService? _workspaceService;
    private ISystemControlsService? _controlsService;
    private MobileDeviceViewModel? _mobileViewModel;
    private IHudHomeSurface? _activeHomeSurface;
    private bool _glowEnabled = true;
    private DateTime _lastTaskManagerLaunch = DateTime.MinValue;
    private DateTime _lastFileExplorerLaunch = DateTime.MinValue;

    public ExpandedIsland()
    {
        InitializeComponent();
        ActiveAppsPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInActiveAppsView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        DevModePanel.DesiredHeightChanged += (height) =>
        {
            if (IsInDevModeView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        ManageAppsPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInManageAppsView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        AiMonitorPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInAiMonitorView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        SocialHubPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInSocialHubView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        WorkHubPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInWorkHubView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        ManageSocialAppsPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInManageSocialAppsView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        ManageWorkAppsPanel.DesiredHeightChanged += (height) =>
        {
            if (IsInManageWorkAppsView)
            {
                DesiredHeightChanged?.Invoke(height);
            }
        };

        ActiveAppsPanel.DismissAndCollapseRequested += OnActiveAppsDismissAndCollapseRequested;
        NotesPanel.UserActivityDetected += () => NotesActivityDetected?.Invoke();
        NotesPanel.TranslucencySettingsChanged += () => NotesTranslucencySettingsChanged?.Invoke();
        ControlsPanel.OrbitSettingsRequested += OnOrbitSettingsRequested;

        Loaded += (s, e) =>
        {
            IslandMascot.IsEmbeddedInNotch = true;
            UpdateIslandFrameGeometry(RootIsland.ActualWidth, RootIsland.ActualHeight);
            UpdateParentIslandGlowState(Orbit.Models.AgentState.Idle);
        };
        RootIsland.SizeChanged += (s, e) => UpdateIslandFrameGeometry(e.NewSize.Width, e.NewSize.Height);

        ApplyHomeSurface(HudTheme.OldHud);
    }

    public void Initialize(
        IWindowManager windowManager,
        ISystemControlsService? controlsService = null,
        IDevWorkspaceService? workspaceService = null,
        IAgentStateManager? agentStateManager = null,
        IOrbitAttentionManager? attentionManager = null,
        ISocialHubService? socialHubService = null,
        IWorkHubService? workHubService = null,
        INotesService? notesService = null,
        ISystemMonitorService? systemMonitorService = null,
        Orbit.Services.Ai.IOllamaServerManager? ollamaServerManager = null,
        Orbit.Services.Ai.IAiAssistantService? aiAssistantService = null,
        ISettingsService? settingsService = null,
        MobileDeviceViewModel? mobileViewModel = null)
    {
        _windowManager = windowManager;
        _controlsService = controlsService;
        _workspaceService = workspaceService;
        _notesService = notesService;
        _mobileViewModel = mobileViewModel;

        ActiveAppsPanel.Initialize(windowManager);
        if (controlsService != null)
        {
            ControlsPanel.Initialize(controlsService);
        }
        if (workspaceService != null)
        {
            DevModePanel.Initialize(workspaceService);
            ManageAppsPanel.Initialize(workspaceService);
        }
        if (agentStateManager != null)
        {
            _agentStateManager = agentStateManager;
            AiMonitorPanel.Initialize(agentStateManager, ollamaServerManager, aiAssistantService);
        }
        if (socialHubService != null)
        {
            _socialHubService = socialHubService;
            SocialHubPanel.Initialize(socialHubService);
            ManageSocialAppsPanel.Initialize(socialHubService, "MANAGE SOCIAL APPS", "SOCIAL");
        }
        if (workHubService != null)
        {
            _workHubService = workHubService;
            WorkHubPanel.Initialize(workHubService);
            ManageWorkAppsPanel.Initialize(workHubService, "MANAGE WORK APPS", "WORK");
        }
        NotesPanel.Initialize(notesService, settingsService);
        if (systemMonitorService != null)
        {
            _systemMonitorService = systemMonitorService;
            SystemMonitorPanel.Initialize(systemMonitorService);
        }
        if (mobileViewModel != null)
        {
            MobilePanel.Initialize(mobileViewModel);
        }
        if (settingsService != null)
        {
            if (_settingsService != null)
            {
                _settingsService.HudThemeChanged -= OnHudThemeChanged;
            }
            _settingsService = settingsService;
            _settingsService.HudThemeChanged += OnHudThemeChanged;
            OrbitSettingsPanel.Initialize(settingsService, controlsService);
        }

        ApplyHomeSurface(_settingsService?.CurrentHudTheme ?? HudTheme.OldHud);
        if (attentionManager != null)
        {
            attentionManager.MascotStateChanged += (state, msg) =>
            {
                Dispatcher.Invoke(() =>
                {
                    IslandMascot.SetAiState(state, msg);
                    UpdateParentIslandGlowState(state);
                });
            };
        }
    }

    public void SetGlowStatus(bool enabled)
    {
        _glowEnabled = enabled;
        IslandMascot.SetGlowEnabled(enabled);
        UpdateParentIslandGlowState(Orbit.Models.AgentState.Idle);
    }

    /// <summary>
    /// Generates dynamic StreamGeometry for the screen-top Dynamic Island notch parent window contour.
    /// Perfectly traces the left shoulder, central notch cradle holding the mascot, right shoulder,
    /// and rounded perimeter corners with hardware-accelerated direct rendering.
    /// </summary>
    private void UpdateIslandFrameGeometry(double width, double height)
    {
        if (width < 60 || height < 60) return;

        const double marginX = 8.0;
        const double marginTop = 2.0;
        const double marginBottom = 8.0;

        double left = marginX;
        double top = marginTop;
        double right = width - marginX;
        double bottom = height - marginBottom;
        double cardW = right - left;
        double cardH = bottom - top;

        double r = Math.Min(22.0, Math.Min(cardW / 4.0, cardH / 4.0));
        double cx = left + (cardW / 2.0);

        // Dynamic Island notch parameters
        double notchHalfW = Math.Min(88.0, (cardW / 2.0) - r - 20.0);
        double notchDepth = Math.Min(36.0, cardH / 4.0);
        double curveW = Math.Min(42.0, notchHalfW * 0.48);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            // Start at top edge just past top-left corner fillet
            ctx.BeginFigure(new Point(left + r, top), isFilled: true, isClosed: true);

            // Left shoulder (horizontal line towards center)
            ctx.LineTo(new Point(cx - notchHalfW, top), isStroked: true, isSmoothJoin: true);

            // Concave S-curve dipping smoothly down into the central notch
            ctx.BezierTo(
                new Point(cx - notchHalfW + (curveW * 0.42), top),
                new Point(cx - notchHalfW + (curveW * 0.58), top + notchDepth),
                new Point(cx - notchHalfW + curveW, top + notchDepth),
                isStroked: true, isSmoothJoin: true);

            // Notch cradle floor (supporting the mascot eyes)
            ctx.LineTo(new Point(cx + notchHalfW - curveW, top + notchDepth), isStroked: true, isSmoothJoin: true);

            // Concave S-curve rising smoothly up to the right shoulder
            ctx.BezierTo(
                new Point(cx + notchHalfW - (curveW * 0.58), top + notchDepth),
                new Point(cx + notchHalfW - (curveW * 0.42), top),
                new Point(cx + notchHalfW, top),
                isStroked: true, isSmoothJoin: true);

            // Right shoulder (horizontal line towards top-right corner)
            ctx.LineTo(new Point(right - r, top), isStroked: true, isSmoothJoin: true);

            // Top-right corner arc
            ctx.ArcTo(new Point(right, top + r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);

            // Right perimeter edge
            ctx.LineTo(new Point(right, bottom - r), isStroked: true, isSmoothJoin: true);

            // Bottom-right corner arc
            ctx.ArcTo(new Point(right - r, bottom), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);

            // Bottom perimeter edge
            ctx.LineTo(new Point(left + r, bottom), isStroked: true, isSmoothJoin: true);

            // Bottom-left corner arc
            ctx.ArcTo(new Point(left, bottom - r), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);

            // Left perimeter edge
            ctx.LineTo(new Point(left, top + r), isStroked: true, isSmoothJoin: true);

            // Top-left corner arc
            ctx.ArcTo(new Point(left + r, top), new System.Windows.Size(r, r), 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        geometry.Freeze();
        IslandFramePath.Data = geometry;

        // Dynamic Island notch accent shelf (subtle glowing rim highlight under the notch cradle)
        var accentGeom = new StreamGeometry();
        using (var actx = accentGeom.Open())
        {
            actx.BeginFigure(new Point(cx - notchHalfW + curveW + 4.0, top + notchDepth + 2.0), isFilled: false, isClosed: false);
            actx.QuadraticBezierTo(
                new Point(cx, top + notchDepth + 4.0),
                new Point(cx + notchHalfW - curveW - 4.0, top + notchDepth + 2.0),
                isStroked: true, isSmoothJoin: true);
        }
        accentGeom.Freeze();
        NotchAccentPath.Data = accentGeom;
    }

    private void UpdateParentIslandGlowState(Orbit.Models.AgentState state)
    {
        if (IslandGlow == null) return;
        var colorEase = new SineEase { EasingMode = EasingMode.EaseInOut };

        switch (state)
        {
            case Orbit.Models.AgentState.Working:
                IslandGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C084FC");
                IslandGlow.BlurRadius = 32.0;
                if (_glowEnabled)
                {
                    var workAnim = new DoubleAnimation(0.5, 0.85, TimeSpan.FromSeconds(1.3))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    IslandGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, workAnim);
                }
                break;

            case Orbit.Models.AgentState.Completed:
                IslandGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");
                IslandGlow.BlurRadius = 32.0;
                if (_glowEnabled)
                {
                    var doneAnim = new DoubleAnimation(0.55, 0.85, TimeSpan.FromSeconds(1.5))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    IslandGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, doneAnim);
                }
                break;

            case Orbit.Models.AgentState.Attention:
            case Orbit.Models.AgentState.Error:
                IslandGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444");
                IslandGlow.BlurRadius = 26.0;
                if (_glowEnabled)
                {
                    var attnAnim = new DoubleAnimation(0.4, 0.75, TimeSpan.FromSeconds(1.0))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    IslandGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, attnAnim);
                }
                break;

            default:
                IslandGlow.Color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A855F7");
                IslandGlow.BlurRadius = 28.0;
                if (_glowEnabled)
                {
                    var idleAnim = new DoubleAnimation(0.35, 0.55, TimeSpan.FromSeconds(2.5))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = colorEase
                    };
                    IslandGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, idleAnim);
                }
                else
                {
                    IslandGlow.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, null);
                    IslandGlow.Opacity = 0.0;
                }
                break;
        }
    }

    public void SetBodyOpacity(double opacity)
    {
        IslandBodyContent.Opacity = opacity;
    }

    public void AnimateBodyOpacity(double targetOpacity, TimeSpan duration)
    {
        var anim = new DoubleAnimation(targetOpacity, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        IslandBodyContent.BeginAnimation(OpacityProperty, anim);
    }

    public void ResetToHomeView(bool notifyModeChange = true)
    {
        bool wasInNotes = IsInNotesView;
        bool wasInAi = IsInAiMonitorView;
        bool wasInMobile = IsInMobileView;
        if (IsInNotesView)
        {
            NotesPanel.CloseSettingsPanel(immediate: true);
            NotesPanel.SaveCurrentNotesSynchronously();
        }

        IsInActiveAppsView = false;
        IsInControlsView = false;
        IsInDevModeView = false;
        IsInManageAppsView = false;
        IsInAiMonitorView = false;
        IsInSocialHubView = false;
        IsInManageSocialAppsView = false;
        IsInWorkHubView = false;
        IsInManageWorkAppsView = false;
        IsInNotesView = false;
        IsInMobileView = false;
        IsInOrbitSettingsView = false;

        if (IsInSystemMonitorView)
        {
            SystemMonitorPanel.StopMonitoring();
            IsInSystemMonitorView = false;
        }

        ActiveAppsContainer.BeginAnimation(OpacityProperty, null);
        ActiveAppsContainer.Visibility = Visibility.Collapsed;
        ActiveAppsContainer.Opacity = 0.0;

        ControlsContainer.BeginAnimation(OpacityProperty, null);
        ControlsContainer.Visibility = Visibility.Collapsed;
        ControlsContainer.Opacity = 0.0;

        DevModeContainer.BeginAnimation(OpacityProperty, null);
        DevModeContainer.Visibility = Visibility.Collapsed;
        DevModeContainer.Opacity = 0.0;

        ManageAppsContainer.BeginAnimation(OpacityProperty, null);
        ManageAppsContainer.Visibility = Visibility.Collapsed;
        ManageAppsContainer.Opacity = 0.0;

        AiMonitorContainer.BeginAnimation(OpacityProperty, null);
        AiMonitorContainer.Visibility = Visibility.Collapsed;
        AiMonitorContainer.Opacity = 0.0;

        SocialHubContainer.BeginAnimation(OpacityProperty, null);
        SocialHubContainer.Visibility = Visibility.Collapsed;
        SocialHubContainer.Opacity = 0.0;

        ManageSocialAppsContainer.BeginAnimation(OpacityProperty, null);
        ManageSocialAppsContainer.Visibility = Visibility.Collapsed;
        ManageSocialAppsContainer.Opacity = 0.0;

        WorkHubContainer.BeginAnimation(OpacityProperty, null);
        WorkHubContainer.Visibility = Visibility.Collapsed;
        WorkHubContainer.Opacity = 0.0;

        ManageWorkAppsContainer.BeginAnimation(OpacityProperty, null);
        ManageWorkAppsContainer.Visibility = Visibility.Collapsed;
        ManageWorkAppsContainer.Opacity = 0.0;

        NotesContainer.BeginAnimation(OpacityProperty, null);
        NotesContainer.Visibility = Visibility.Collapsed;
        NotesContainer.Opacity = 0.0;

        SystemMonitorContainer.BeginAnimation(OpacityProperty, null);
        SystemMonitorContainer.Visibility = Visibility.Collapsed;
        SystemMonitorContainer.Opacity = 0.0;

        MobileContainer.BeginAnimation(OpacityProperty, null);
        MobileContainer.Visibility = Visibility.Collapsed;
        MobileContainer.Opacity = 0.0;

        OrbitSettingsContainer.BeginAnimation(OpacityProperty, null);
        OrbitSettingsContainer.Visibility = Visibility.Collapsed;
        OrbitSettingsContainer.Opacity = 0.0;

        HomeContentView.BeginAnimation(OpacityProperty, null);
        HomeContentView.Visibility = Visibility.Visible;
        HomeContentView.Opacity = 1.0;

        UpdateHeaderBarVisibilityForState(isHome: true);

        _activeHomeSurface?.ResetScroll();
        _activeHomeSurface?.ResumeAnimations();
        _activeHomeSurface?.RefreshTelemetry();

        if (notifyModeChange)
        {
            if (wasInNotes)
            {
                NotesModeChanged?.Invoke(false);
            }
            else if (wasInAi)
            {
                AiModeChanged?.Invoke(false);
            }
            else if (wasInMobile)
            {
                MobileModeChanged?.Invoke(false);
            }
            else
            {
                DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());
            }
        }
    }

    private void OnActiveAppsDismissAndCollapseRequested()
    {
        OrbitLogger.Info(LogCategory, "Application action handled. Navigating back to Home and requesting collapse.");
        ResetToHomeView(notifyModeChange: false);
        CollapseRequested?.Invoke();
    }

    private void SetTopLeftShortcutsVisible(bool visible)
    {
        if (visible && _activeHomeSurface?.Theme == HudTheme.NewHud)
        {
            UpdateHeaderBarVisibilityForState(isHome: true);
            return;
        }
        if (!visible)
        {
            UpdateHeaderBarVisibilityForState(isHome: false);
            _activeHomeSurface?.PauseAnimations();
        }
        else
        {
            UpdateHeaderBarVisibilityForState(isHome: true);
            _activeHomeSurface?.ResumeAnimations();
            _activeHomeSurface?.RefreshTelemetry();
        }

        if (TopLeftShortcutContainer == null) return;

        if (visible)
        {
            TopLeftShortcutContainer.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s, e) =>
            {
                TopLeftShortcutContainer.BeginAnimation(OpacityProperty, null);
                TopLeftShortcutContainer.Opacity = 1.0;
            };
            TopLeftShortcutContainer.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeOut.Completed += (s, e) =>
            {
                TopLeftShortcutContainer.BeginAnimation(OpacityProperty, null);
                TopLeftShortcutContainer.Opacity = 0.0;
                TopLeftShortcutContainer.Visibility = Visibility.Collapsed;
            };
            TopLeftShortcutContainer.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void OnCardActiveAppsClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsInActiveAppsView) return;
        OrbitLogger.Info(LogCategory, "APPS card clicked. Switching to Active Apps view.");

        IsInActiveAppsView = true;
        SetTopLeftShortcutsVisible(false);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            ActiveAppsContainer.Visibility = Visibility.Visible;
            _ = ActiveAppsPanel.LoadWindowsOnOpenAsync();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                ActiveAppsContainer.BeginAnimation(OpacityProperty, null);
                ActiveAppsContainer.Opacity = 1.0;
            };
            ActiveAppsContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnActiveAppsBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Active Apps view. Returning to Home.");

        IsInActiveAppsView = false;
        SetTopLeftShortcutsVisible(true);

        // Reset to content-driven home expanded height
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            ActiveAppsContainer.BeginAnimation(OpacityProperty, null);
            ActiveAppsContainer.Visibility = Visibility.Collapsed;
            ActiveAppsContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        ActiveAppsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnCardControlsClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsInControlsView || IsInActiveAppsView) return;
        OrbitLogger.Info(LogCategory, "CTRL card clicked. Switching to System Controls view.");

        IsInControlsView = true;
        SetTopLeftShortcutsVisible(false);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            ControlsContainer.Visibility = Visibility.Visible;
            _ = ControlsPanel.RefreshStateAsync();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                ControlsContainer.BeginAnimation(OpacityProperty, null);
                ControlsContainer.Opacity = 1.0;
            };
            ControlsContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnControlsBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in System Controls view. Returning to Home.");

        IsInControlsView = false;
        SetTopLeftShortcutsVisible(true);
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            ControlsContainer.BeginAnimation(OpacityProperty, null);
            ControlsContainer.Visibility = Visibility.Collapsed;
            ControlsContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        ControlsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnCardDevModeClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsInDevModeView || IsInControlsView || IsInActiveAppsView) return;
        OrbitLogger.Info(LogCategory, "DEV card clicked. Switching to Dev Mode view.");

        IsInDevModeView = true;
        SetTopLeftShortcutsVisible(false);
        DesiredHeightChanged?.Invoke(DevModePanel.CalculateDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            DevModeContainer.Visibility = Visibility.Visible;
            DevModePanel.UpdateWorkspaceDisplay();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                DevModeContainer.BeginAnimation(OpacityProperty, null);
                DevModeContainer.Opacity = 1.0;
            };
            DevModeContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnDevModeBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Dev Mode view. Returning to Home.");

        IsInDevModeView = false;
        SetTopLeftShortcutsVisible(true);
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            DevModeContainer.BeginAnimation(OpacityProperty, null);
            DevModeContainer.Visibility = Visibility.Collapsed;
            DevModeContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        DevModeContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnDevModeManageAppsRequested()
    {
        OrbitLogger.Info(LogCategory, "Manage Apps clicked in Dev Mode view. Switching to Manage Apps view.");

        IsInDevModeView = false;
        IsInManageAppsView = true;
        DesiredHeightChanged?.Invoke(ManageAppsPanel.GetDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            DevModeContainer.BeginAnimation(OpacityProperty, null);
            DevModeContainer.Visibility = Visibility.Collapsed;
            DevModeContainer.Opacity = 0.0;

            ManageAppsContainer.Visibility = Visibility.Visible;
            ManageAppsPanel.UpdateAppsList();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                ManageAppsContainer.BeginAnimation(OpacityProperty, null);
                ManageAppsContainer.Opacity = 1.0;
            };
            ManageAppsContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        DevModeContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnManageAppsBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Manage Apps view. Returning to Dev Mode view.");

        IsInManageAppsView = false;
        IsInDevModeView = true;
        DesiredHeightChanged?.Invoke(DevModePanel.CalculateDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            ManageAppsContainer.BeginAnimation(OpacityProperty, null);
            ManageAppsContainer.Visibility = Visibility.Collapsed;
            ManageAppsContainer.Opacity = 0.0;

            DevModeContainer.Visibility = Visibility.Visible;
            DevModePanel.UpdateWorkspaceDisplay();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                DevModeContainer.BeginAnimation(OpacityProperty, null);
                DevModeContainer.Opacity = 1.0;
            };
            DevModeContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        ManageAppsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    public void NavigateToAiMonitor()
    {
        if (IsInAiMonitorView) return;
        ResetToHomeView(notifyModeChange: false);
        OnCardAiAgentClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    }

    private void OnCardAiAgentClicked(object sender, RoutedEventArgs e)
    {
        if (e?.RoutedEvent != null)
        {
            e.Handled = true;
        }
        if (IsInAiMonitorView || IsInDevModeView || IsInControlsView || IsInActiveAppsView) return;
        OrbitLogger.Info(LogCategory, "AI card clicked. Switching to AI Agent Monitor view.");

        IsInAiMonitorView = true;
        SetTopLeftShortcutsVisible(false);
        _agentStateManager?.Refresh();
        AiModeChanged?.Invoke(true);
        DesiredHeightChanged?.Invoke(AiMonitorPanel.GetDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            AiMonitorContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                AiMonitorContainer.BeginAnimation(OpacityProperty, null);
                AiMonitorContainer.Opacity = 1.0;
            };
            AiMonitorContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnAiMonitorBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in AI Agent Monitor view. Returning to Home.");

        IsInAiMonitorView = false;
        SetTopLeftShortcutsVisible(true);
        AiModeChanged?.Invoke(false);
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            AiMonitorContainer.BeginAnimation(OpacityProperty, null);
            AiMonitorContainer.Visibility = Visibility.Collapsed;
            AiMonitorContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        AiMonitorContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    /// <summary>
    /// Calculates the standard height required for the Home view (Mascot header + cards carousel).
    /// </summary>
    public double CalculateHomeDesiredHeight()
    {
        return _activeHomeSurface?.TargetExpandedHeight ?? MainWindow.ExpandedHeight;
    }

    private void OnHudThemeChanged(HudTheme newTheme)
    {
        Dispatcher.Invoke(() =>
        {
            ApplyHomeSurface(newTheme);
            ThemeSwitched?.Invoke(newTheme);
        });
    }

    private void ApplyHomeSurface(HudTheme theme)
    {
        if (_activeHomeSurface != null && _activeHomeSurface.Theme == theme)
        {
            return;
        }

        if (_activeHomeSurface != null)
        {
            DetachSurfaceEvents(_activeHomeSurface);
            _activeHomeSurface.OnDeactivated();
            _activeHomeSurface.Dispose();
            _activeHomeSurface = null;
        }

        // Phase 2: OldHudHomeView is used; Phase 3 will instantiate NewHudHomeView when theme == HudTheme.NewHud
        IHudHomeSurface newSurface = theme == HudTheme.NewHud
            ? CreateNewHudSurface()
            : new OldHudHomeView();

        AttachSurfaceEvents(newSurface);
        _activeHomeSurface = newSurface;
        HomeSurfaceHost.Content = newSurface;
        UpdateHeaderBarVisibilityForState(isHome: IsOnHomeView);
        newSurface.OnActivated();
        newSurface.RefreshTelemetry();
    }

    private IHudHomeSurface CreateNewHudSurface()
    {
        return new NewHudHomeView(
            _notesService,
            _systemMonitorService,
            _workspaceService,
            _windowManager,
            _agentStateManager,
            _controlsService,
            _socialHubService,
            _workHubService,
            _mobileViewModel);
    }

    private void AttachSurfaceEvents(IHudHomeSurface surface)
    {
        surface.DevModeRequested += OnSurfaceDevModeRequested;
        surface.ActiveAppsRequested += OnSurfaceActiveAppsRequested;
        surface.AiAgentRequested += OnSurfaceAiAgentRequested;
        surface.ControlsRequested += OnSurfaceControlsRequested;
        surface.SocialHubRequested += OnSurfaceSocialHubRequested;
        surface.WorkHubRequested += OnSurfaceWorkHubRequested;
        surface.NotesRequested += OnSurfaceNotesRequested;
        surface.SystemMonitorRequested += OnSurfaceSystemMonitorRequested;
        surface.MobileRequested += OnSurfaceMobileRequested;
        surface.FileExplorerRequested += OnSurfaceFileExplorerRequested;
        surface.HideRequested += OnSurfaceHideRequested;
    }

    private void DetachSurfaceEvents(IHudHomeSurface surface)
    {
        surface.DevModeRequested -= OnSurfaceDevModeRequested;
        surface.ActiveAppsRequested -= OnSurfaceActiveAppsRequested;
        surface.AiAgentRequested -= OnSurfaceAiAgentRequested;
        surface.ControlsRequested -= OnSurfaceControlsRequested;
        surface.SocialHubRequested -= OnSurfaceSocialHubRequested;
        surface.WorkHubRequested -= OnSurfaceWorkHubRequested;
        surface.NotesRequested -= OnSurfaceNotesRequested;
        surface.SystemMonitorRequested -= OnSurfaceSystemMonitorRequested;
        surface.MobileRequested -= OnSurfaceMobileRequested;
        surface.FileExplorerRequested -= OnSurfaceFileExplorerRequested;
        surface.HideRequested -= OnSurfaceHideRequested;
    }

    private void OnSurfaceDevModeRequested() => OnCardDevModeClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceActiveAppsRequested() => OnCardActiveAppsClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceAiAgentRequested() => OnCardAiAgentClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceControlsRequested() => OnCardControlsClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceSocialHubRequested() => OnCardSocialClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceWorkHubRequested() => OnCardWorkClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceNotesRequested() => SwitchToNotesView();
    private void OnSurfaceSystemMonitorRequested() => SwitchToSystemMonitorView();
    private void OnSurfaceMobileRequested() => OnMobileButtonClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceFileExplorerRequested() => OnFileExplorerClicked(this, new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    private void OnSurfaceHideRequested() => HideRequested?.Invoke();

    public void PauseHomeAnimations() => _activeHomeSurface?.PauseAnimations();
    public void ResumeHomeAnimations()
    {
        if (IsOnHomeView)
        {
            _activeHomeSurface?.ResumeAnimations();
            _activeHomeSurface?.RefreshTelemetry();
        }
    }

    private void UpdateHeaderBarVisibilityForState(bool isHome)
    {
        bool hideHeaderBar = isHome && _activeHomeSurface?.Theme == HudTheme.NewHud;
        if (IslandContentGrid != null)
        {
            IslandContentGrid.Margin = hideHeaderBar ? new Thickness(0) : new Thickness(14, 2, 14, 6);
        }
        if (HeaderRowDefinition != null)
        {
            HeaderRowDefinition.Height = hideHeaderBar ? new GridLength(0) : new GridLength(32);
        }
        if (TopLeftShortcutContainer != null)
        {
            TopLeftShortcutContainer.Visibility = isHome && !hideHeaderBar ? Visibility.Visible : Visibility.Collapsed;
        }
        if (BtnHidePanel != null)
        {
            BtnHidePanel.Visibility = hideHeaderBar ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public void NavigateToOrbitSettings()
    {
        if (IsInOrbitSettingsView) return;
        OrbitLogger.Info(LogCategory, "Navigating to ORBIT Settings view.");

        IsInControlsView = false;
        ControlsContainer.BeginAnimation(OpacityProperty, null);
        ControlsContainer.Visibility = Visibility.Collapsed;
        ControlsContainer.Opacity = 0.0;

        IsInOrbitSettingsView = true;
        _activeHomeSurface?.PauseAnimations();
        UpdateHeaderBarVisibilityForState(isHome: false);
        OrbitSettingsPanel.RefreshSelectedThemeVisuals();
        DesiredHeightChanged?.Invoke(OrbitSettingsPanel.GetDesiredHeight());

        HomeContentView.Visibility = Visibility.Collapsed;
        OrbitSettingsContainer.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeIn.Completed += (s, ev) =>
        {
            OrbitSettingsContainer.BeginAnimation(OpacityProperty, null);
            OrbitSettingsContainer.Opacity = 1.0;
        };
        OrbitSettingsContainer.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void OnOrbitSettingsRequested()
    {
        if (IsInOrbitSettingsView) return;
        OrbitLogger.Info(LogCategory, "Controls Settings clicked. Transitioning to ORBIT Settings.");

        IsInControlsView = false;
        IsInOrbitSettingsView = true;
        UpdateHeaderBarVisibilityForState(isHome: false);
        OrbitSettingsPanel.RefreshSelectedThemeVisuals();
        DesiredHeightChanged?.Invoke(OrbitSettingsPanel.GetDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            ControlsContainer.BeginAnimation(OpacityProperty, null);
            ControlsContainer.Visibility = Visibility.Collapsed;
            ControlsContainer.Opacity = 0.0;

            OrbitSettingsContainer.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                OrbitSettingsContainer.BeginAnimation(OpacityProperty, null);
                OrbitSettingsContainer.Opacity = 1.0;
            };
            OrbitSettingsContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        ControlsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnOrbitSettingsBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in ORBIT Settings. Returning to Home.");

        IsInOrbitSettingsView = false;
        UpdateHeaderBarVisibilityForState(isHome: true);
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            OrbitSettingsContainer.BeginAnimation(OpacityProperty, null);
            OrbitSettingsContainer.Visibility = Visibility.Collapsed;
            OrbitSettingsContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;
            _activeHomeSurface?.ResumeAnimations();
            _activeHomeSurface?.RefreshTelemetry();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        OrbitSettingsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnCardSocialClicked(object sender, RoutedEventArgs e)
    {
        if (e?.RoutedEvent != null)
        {
            e.Handled = true;
        }
        if (IsInSocialHubView) return;
        OrbitLogger.Info(LogCategory, "SOCIAL card clicked. Switching to Social Hub view.");

        IsInSocialHubView = true;
        SetTopLeftShortcutsVisible(false);
        SocialHubPanel.UpdateAppsDisplay();
        DesiredHeightChanged?.Invoke(SocialHubPanel.CalculateDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            SocialHubContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                SocialHubContainer.BeginAnimation(OpacityProperty, null);
                SocialHubContainer.Opacity = 1.0;
            };
            SocialHubContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnSocialHubBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Social Hub view. Returning to Home.");

        IsInSocialHubView = false;
        SetTopLeftShortcutsVisible(true);
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            SocialHubContainer.BeginAnimation(OpacityProperty, null);
            SocialHubContainer.Visibility = Visibility.Collapsed;
            SocialHubContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        SocialHubContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnSocialHubManageAppsRequested()
    {
        OrbitLogger.Info(LogCategory, "Manage Apps clicked in Social Hub. Switching to Manage Social Apps view.");

        IsInSocialHubView = false;
        IsInManageSocialAppsView = true;
        ManageSocialAppsPanel.UpdateAppsList();
        DesiredHeightChanged?.Invoke(ManageSocialAppsPanel.GetDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            SocialHubContainer.BeginAnimation(OpacityProperty, null);
            SocialHubContainer.Visibility = Visibility.Collapsed;
            SocialHubContainer.Opacity = 0.0;

            ManageSocialAppsContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                ManageSocialAppsContainer.BeginAnimation(OpacityProperty, null);
                ManageSocialAppsContainer.Opacity = 1.0;
            };
            ManageSocialAppsContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        SocialHubContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnManageSocialAppsBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Manage Social Apps. Returning to Social Hub view.");

        IsInManageSocialAppsView = false;
        IsInSocialHubView = true;
        SetTopLeftShortcutsVisible(false);
        SocialHubPanel.UpdateAppsDisplay();
        DesiredHeightChanged?.Invoke(SocialHubPanel.CalculateDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            ManageSocialAppsContainer.BeginAnimation(OpacityProperty, null);
            ManageSocialAppsContainer.Visibility = Visibility.Collapsed;
            ManageSocialAppsContainer.Opacity = 0.0;

            SocialHubContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                SocialHubContainer.BeginAnimation(OpacityProperty, null);
                SocialHubContainer.Opacity = 1.0;
            };
            SocialHubContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        ManageSocialAppsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnCardWorkClicked(object sender, RoutedEventArgs e)
    {
        if (e?.RoutedEvent != null)
        {
            e.Handled = true;
        }
        if (IsInWorkHubView) return;
        OrbitLogger.Info(LogCategory, "WORK card clicked. Switching to Work Hub view.");

        IsInWorkHubView = true;
        SetTopLeftShortcutsVisible(false);
        WorkHubPanel.UpdateAppsDisplay();
        DesiredHeightChanged?.Invoke(WorkHubPanel.CalculateDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            WorkHubContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                WorkHubContainer.BeginAnimation(OpacityProperty, null);
                WorkHubContainer.Opacity = 1.0;
            };
            WorkHubContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnWorkHubBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Work Hub view. Returning to Home.");

        IsInWorkHubView = false;
        SetTopLeftShortcutsVisible(true);
        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            WorkHubContainer.BeginAnimation(OpacityProperty, null);
            WorkHubContainer.Visibility = Visibility.Collapsed;
            WorkHubContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        WorkHubContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnWorkHubManageAppsRequested()
    {
        OrbitLogger.Info(LogCategory, "Manage Apps clicked in Work Hub. Switching to Manage Work Apps view.");

        IsInWorkHubView = false;
        IsInManageWorkAppsView = true;
        ManageWorkAppsPanel.UpdateAppsList();
        DesiredHeightChanged?.Invoke(ManageWorkAppsPanel.GetDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            WorkHubContainer.BeginAnimation(OpacityProperty, null);
            WorkHubContainer.Visibility = Visibility.Collapsed;
            WorkHubContainer.Opacity = 0.0;

            ManageWorkAppsContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                ManageWorkAppsContainer.BeginAnimation(OpacityProperty, null);
                ManageWorkAppsContainer.Opacity = 1.0;
            };
            ManageWorkAppsContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        WorkHubContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnManageWorkAppsBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Manage Work Apps. Returning to Work Hub view.");

        IsInManageWorkAppsView = false;
        IsInWorkHubView = true;
        SetTopLeftShortcutsVisible(false);
        WorkHubPanel.UpdateAppsDisplay();
        DesiredHeightChanged?.Invoke(WorkHubPanel.CalculateDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            ManageWorkAppsContainer.BeginAnimation(OpacityProperty, null);
            ManageWorkAppsContainer.Visibility = Visibility.Collapsed;
            ManageWorkAppsContainer.Opacity = 0.0;

            WorkHubContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                WorkHubContainer.BeginAnimation(OpacityProperty, null);
                WorkHubContainer.Opacity = 1.0;
            };
            WorkHubContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        ManageWorkAppsContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnMascotClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            if (IsInNotesView)
            {
                OnNotesBackRequested();
                return;
            }
            if (IsInMobileView)
            {
                OnMobileBackRequested();
                return;
            }
            if (IsInOrbitSettingsView)
            {
                OnOrbitSettingsBackRequested();
                return;
            }
            if (IsInAiMonitorView)
            {
                OnAiMonitorBackRequested();
                return;
            }
            if (IsInControlsView)
            {
                OnControlsBackRequested();
                return;
            }
            if (IsInDevModeView)
            {
                OnDevModeBackRequested();
                return;
            }
            if (IsInSystemMonitorView)
            {
                OnSystemMonitorBackRequested();
                return;
            }
            if (IsInSocialHubView)
            {
                OnSocialHubBackRequested();
                return;
            }
            if (IsInWorkHubView)
            {
                OnWorkHubBackRequested();
                return;
            }
            CollapseRequested?.Invoke();
        }
    }

    private void OnNotesButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsInNotesView)
        {
            OnNotesBackRequested();
            return;
        }

        SwitchToNotesView();
    }

    public void SwitchToNotesView()
    {
        if (IsInNotesView) return;
        OrbitLogger.Info(LogCategory, "Notes button clicked. Switching to Notes mode view.");

        // Cleanly exit any active workspace or hub before entering Notes mode
        if (IsInActiveAppsView || IsInControlsView || IsInDevModeView || IsInManageAppsView ||
            IsInAiMonitorView || IsInSocialHubView || IsInManageSocialAppsView ||
            IsInWorkHubView || IsInManageWorkAppsView || IsInSystemMonitorView || IsInMobileView)
        {
            ResetToHomeView(notifyModeChange: false);
        }

        IsInNotesView = true;
        NotesPanel.RefreshNotes();
        SetTopLeftShortcutsVisible(false);
        NotesModeChanged?.Invoke(true);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            NotesContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                NotesContainer.BeginAnimation(OpacityProperty, null);
                NotesContainer.Opacity = 1.0;
            };
            NotesContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnNotesBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Notes view. Returning to Home.");

        NotesPanel.CloseSettingsPanel(immediate: true);
        NotesPanel.SaveCurrentNotesSynchronously();
        IsInNotesView = false;
        SetTopLeftShortcutsVisible(true);

        // Ensure Home view is visible and reset scroll before transition begins
        HomeContentView.Visibility = Visibility.Visible;
        HomeContentView.Opacity = 0.0;
        _activeHomeSurface?.ResetScroll();
        _activeHomeSurface?.ResumeAnimations();
        _activeHomeSurface?.RefreshTelemetry();
        HomeContentView.InvalidateMeasure();

        // Immediately notify window to animate back to normal Home dimensions (440x266)
        NotesModeChanged?.Invoke(false);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            NotesContainer.BeginAnimation(OpacityProperty, null);
            NotesContainer.Visibility = Visibility.Collapsed;
            NotesContainer.Opacity = 0.0;
        };
        NotesContainer.BeginAnimation(OpacityProperty, fadeOut);

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeIn.Completed += (s2, ev2) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Opacity = 1.0;
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void OnMobileButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsInMobileView) return;
        OrbitLogger.Info(LogCategory, "Mobile button clicked. Switching to ORBIT Mobile view.");

        if (IsInActiveAppsView || IsInControlsView || IsInDevModeView || IsInManageAppsView ||
            IsInAiMonitorView || IsInSocialHubView || IsInManageSocialAppsView ||
            IsInWorkHubView || IsInManageWorkAppsView || IsInSystemMonitorView || IsInNotesView)
        {
            ResetToHomeView(notifyModeChange: false);
        }

        IsInMobileView = true;
        SetTopLeftShortcutsVisible(false);
        MobileModeChanged?.Invoke(true);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;

            MobileContainer.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                MobileContainer.BeginAnimation(OpacityProperty, null);
                MobileContainer.Opacity = 1.0;
            };
            MobileContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnMobileBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in Mobile view. Returning to Home.");

        IsInMobileView = false;
        SetTopLeftShortcutsVisible(true);

        HomeContentView.Visibility = Visibility.Visible;
        HomeContentView.Opacity = 0.0;
        _activeHomeSurface?.ResetScroll();
        _activeHomeSurface?.ResumeAnimations();
        _activeHomeSurface?.RefreshTelemetry();
        HomeContentView.InvalidateMeasure();

        MobileModeChanged?.Invoke(false);

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            MobileContainer.BeginAnimation(OpacityProperty, null);
            MobileContainer.Visibility = Visibility.Collapsed;
            MobileContainer.Opacity = 0.0;
        };
        MobileContainer.BeginAnimation(OpacityProperty, fadeOut);

        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeIn.Completed += (s2, ev2) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Opacity = 1.0;
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void OnHideButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HideRequested?.Invoke();
    }

    private void OnTaskManagerClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsInSystemMonitorView) return;
        OrbitLogger.Info(LogCategory, "Task Manager button clicked. Navigating to native System Monitor view.");

        SwitchToSystemMonitorView();
    }

    public void SwitchToSystemMonitorView()
    {
        if (IsInSystemMonitorView) return;
        OrbitLogger.Info(LogCategory, "Switching to System Monitor view.");

        // Cleanly exit any active workspace, hub, or notes mode
        if (IsInActiveAppsView || IsInControlsView || IsInDevModeView || IsInManageAppsView ||
            IsInAiMonitorView || IsInSocialHubView || IsInManageSocialAppsView ||
            IsInWorkHubView || IsInManageWorkAppsView || IsInNotesView || IsInMobileView)
        {
            ResetToHomeView(notifyModeChange: false);
        }

        IsInSystemMonitorView = true;
        SetTopLeftShortcutsVisible(false);

        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            HomeContentView.BeginAnimation(OpacityProperty, null);
            HomeContentView.Visibility = Visibility.Collapsed;
            HomeContentView.Opacity = 0.0;

            SystemMonitorContainer.Visibility = Visibility.Visible;
            SystemMonitorPanel.StartMonitoring();

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                SystemMonitorContainer.BeginAnimation(OpacityProperty, null);
                SystemMonitorContainer.Opacity = 1.0;
            };
            SystemMonitorContainer.BeginAnimation(OpacityProperty, fadeIn);
        };
        HomeContentView.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnSystemMonitorBackRequested()
    {
        OrbitLogger.Info(LogCategory, "Back clicked in System Monitor view. Returning to Home.");

        IsInSystemMonitorView = false;
        SystemMonitorPanel.StopMonitoring();
        SetTopLeftShortcutsVisible(true);

        DesiredHeightChanged?.Invoke(CalculateHomeDesiredHeight());

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (s, ev) =>
        {
            SystemMonitorContainer.BeginAnimation(OpacityProperty, null);
            SystemMonitorContainer.Visibility = Visibility.Collapsed;
            SystemMonitorContainer.Opacity = 0.0;

            HomeContentView.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (s2, ev2) =>
            {
                HomeContentView.BeginAnimation(OpacityProperty, null);
                HomeContentView.Opacity = 1.0;
            };
            HomeContentView.BeginAnimation(OpacityProperty, fadeIn);
        };
        SystemMonitorContainer.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnFileExplorerClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (DateTime.UtcNow - _lastFileExplorerLaunch < TimeSpan.FromSeconds(1.5))
        {
            OrbitLogger.Debug(LogCategory, "Ignored duplicate File Explorer launch request (cooldown active).");
            return;
        }

        _lastFileExplorerLaunch = DateTime.UtcNow;

        try
        {
            OrbitLogger.Info(LogCategory, "Launching native Windows File Explorer...");
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true
            };
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, "Failed to launch Windows File Explorer.", ex);
        }
    }
}
