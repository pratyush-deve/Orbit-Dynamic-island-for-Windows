using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Orbit.Core;

namespace Orbit.UI.Panels;

/// <summary>
/// Extracted Old HUD home surface preserving the exact 480x168 layout, colors, and interactions.
/// </summary>
public partial class OldHudHomeView : UserControl, IHudHomeSurface
{
    public HudTheme Theme => HudTheme.OldHud;
    public double TargetExpandedWidth => 480.0;
    public double TargetExpandedHeight => 168.0;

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

    public OldHudHomeView()
    {
        InitializeComponent();

        CardActiveApps.Click += OnCardActiveAppsClicked;
        CardActiveApps.MouseLeftButtonUp += (s, e) => OnCardActiveAppsClicked(s, e);

        CardControls.Click += OnCardControlsClicked;
        CardControls.MouseLeftButtonUp += (s, e) => OnCardControlsClicked(s, e);

        CardDevMode.Click += OnCardDevModeClicked;
        CardDevMode.MouseLeftButtonUp += (s, e) => OnCardDevModeClicked(s, e);

        CardAiAgent.Click += OnCardAiAgentClicked;
        CardAiAgent.MouseLeftButtonUp += (s, e) => OnCardAiAgentClicked(s, e);

        CardSocial.Click += OnCardSocialClicked;
        CardSocial.MouseLeftButtonUp += (s, e) => OnCardSocialClicked(s, e);

        CardWork.Click += OnCardWorkClicked;
        CardWork.MouseLeftButtonUp += (s, e) => OnCardWorkClicked(s, e);
    }

    public void OnActivated() { }
    public void OnDeactivated() { }
    public void PauseAnimations() { }
    public void ResumeAnimations() { }
    public void RefreshTelemetry() { }

    public void ResetScroll()
    {
        HomeCardsScrollViewer?.ScrollToHorizontalOffset(0);
        UpdateHomeCardsScrollProgress();
    }

    private void OnMobileButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        MobileRequested?.Invoke();
    }

    private void OnNotesButtonClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        NotesRequested?.Invoke();
    }

    private void OnCardDevModeClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DevModeRequested?.Invoke();
    }

    private void OnCardActiveAppsClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ActiveAppsRequested?.Invoke();
    }

    private void OnCardAiAgentClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        AiAgentRequested?.Invoke();
    }

    private void OnCardControlsClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ControlsRequested?.Invoke();
    }

    private void OnCardSocialClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SocialHubRequested?.Invoke();
    }

    private void OnCardWorkClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        WorkHubRequested?.Invoke();
    }

    private void OnHomeCardsScrollViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (HomeCardsScrollViewer == null || HomeCardsScrollViewer.ScrollableWidth <= 0) return;

        double newOffset = HomeCardsScrollViewer.HorizontalOffset - (e.Delta * 0.65);
        newOffset = Math.Clamp(newOffset, 0, HomeCardsScrollViewer.ScrollableWidth);
        HomeCardsScrollViewer.ScrollToHorizontalOffset(newOffset);
        UpdateHomeCardsScrollProgress();
        e.Handled = true;
    }

    private void OnHomeCardsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdateHomeCardsScrollProgress();
    }

    private void UpdateHomeCardsScrollProgress()
    {
        if (HomeCardsScrollViewer == null || HomeCardsScrollTrack == null || HomeCardsScrollThumb == null || HomeCardsScrollThumbTransform == null)
        {
            return;
        }

        double scrollableWidth = HomeCardsScrollViewer.ScrollableWidth;
        if (scrollableWidth <= 1.0)
        {
            HomeCardsScrollTrack.Visibility = Visibility.Collapsed;
            return;
        }

        HomeCardsScrollTrack.Visibility = Visibility.Collapsed;
        double trackWidth = HomeCardsScrollTrack.Width;
        double thumbWidth = HomeCardsScrollThumb.Width;
        double maxTravel = Math.Max(0, trackWidth - thumbWidth);
        double progress = Math.Clamp(HomeCardsScrollViewer.HorizontalOffset / scrollableWidth, 0.0, 1.0);
        HomeCardsScrollThumbTransform.X = progress * maxTravel;
    }

    public void Dispose()
    {
        // No unmanaged resources or timers in OldHudHomeView
    }
}
