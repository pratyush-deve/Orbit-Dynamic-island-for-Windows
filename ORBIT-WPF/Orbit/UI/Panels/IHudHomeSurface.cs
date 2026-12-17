using Orbit.Core;

namespace Orbit.UI.Panels;

/// <summary>
/// Contract for interchangeable expanded HUD home surfaces (Old HUD / New HUD).
/// Business logic and the 12 functional sub-views remain hosted centrally in ExpandedIsland.
/// </summary>
public interface IHudHomeSurface : IDisposable
{
    HudTheme Theme { get; }
    double TargetExpandedWidth { get; }
    double TargetExpandedHeight { get; }

    event Action? DevModeRequested;
    event Action? ActiveAppsRequested;
    event Action? AiAgentRequested;
    event Action? ControlsRequested;
    event Action? SocialHubRequested;
    event Action? WorkHubRequested;
    event Action? NotesRequested;
    event Action? SystemMonitorRequested;
    event Action? MobileRequested;
    event Action? FileExplorerRequested;
    event Action? HideRequested;

    void OnActivated();
    void OnDeactivated();
    void PauseAnimations();
    void ResumeAnimations();
    void ResetScroll();
    void RefreshTelemetry();
}
