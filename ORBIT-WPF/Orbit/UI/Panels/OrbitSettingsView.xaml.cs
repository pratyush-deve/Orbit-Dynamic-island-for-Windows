using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Orbit.Core;
using Orbit.Services;
using Orbit.Services.SystemControls;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace Orbit.UI.Panels;

/// <summary>
/// Interaction logic for OrbitSettingsView.xaml.
/// Provides HUD theme selection (Old HUD / New HUD) and direct Windows Settings access.
/// </summary>
public partial class OrbitSettingsView : UserControl
{
    private const string LogCategory = "ORBIT_SETTINGS";
    private const double DesiredPanelHeight = 290.0;

    private static readonly SolidColorBrush SelectedBorderBrush = CreateFrozenBrush(MediaColor.FromRgb(0xA8, 0x55, 0xF7));
    private static readonly SolidColorBrush UnselectedBorderBrush = CreateFrozenBrush(MediaColor.FromArgb(0x55, 0x4B, 0x43, 0x6B));
    private static readonly SolidColorBrush SelectedBgBrush = CreateFrozenBrush(MediaColor.FromArgb(0xE0, 0x26, 0x1F, 0x3D));
    private static readonly SolidColorBrush UnselectedBgBrush = CreateFrozenBrush(MediaColor.FromArgb(0xCC, 0x1A, 0x18, 0x28));

    public event Action? BackRequested;
    public event Action<double>? DesiredHeightChanged;

    private ISettingsService? _settingsService;
    private ISystemControlsService? _controlsService;

    public OrbitSettingsView()
    {
        InitializeComponent();
        Loaded += (s, e) => RefreshSelectedThemeVisuals();
    }

    public void Initialize(ISettingsService settingsService, ISystemControlsService? controlsService = null)
    {
        if (_settingsService != null)
        {
            _settingsService.HudThemeChanged -= OnHudThemeChanged;
        }

        _settingsService = settingsService;
        _controlsService = controlsService;
        _settingsService.HudThemeChanged += OnHudThemeChanged;

        RefreshSelectedThemeVisuals();
    }

    public double GetDesiredHeight() => DesiredPanelHeight;

    private void OnHudThemeChanged(HudTheme theme)
    {
        Dispatcher.Invoke(RefreshSelectedThemeVisuals);
    }

    public void RefreshSelectedThemeVisuals()
    {
        var currentTheme = _settingsService?.CurrentHudTheme ?? HudTheme.OldHud;

        ApplyCardSelectionState(BtnSelectOldHud, "OldHudActiveBadge", currentTheme == HudTheme.OldHud);
        ApplyCardSelectionState(BtnSelectNewHud, "NewHudActiveBadge", currentTheme == HudTheme.NewHud);
    }

    private static void ApplyCardSelectionState(System.Windows.Controls.Button button, string badgeName, bool isSelected)
    {
        if (button == null) return;
        button.ApplyTemplate();

        if (button.Template.FindName("CardBorder", button) is Border border)
        {
            border.BorderBrush = isSelected ? SelectedBorderBrush : UnselectedBorderBrush;
            border.Background = isSelected ? SelectedBgBrush : UnselectedBgBrush;
        }

        if (button.Template.FindName(badgeName, button) is Border badge)
        {
            badge.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnSelectOldHudClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_settingsService == null) return;
        OrbitLogger.Info(LogCategory, "User selected Old HUD theme.");
        _settingsService.UpdateHudTheme(HudTheme.OldHud);
        RefreshSelectedThemeVisuals();
    }

    private void OnSelectNewHudClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_settingsService == null) return;
        OrbitLogger.Info(LogCategory, "User selected New HUD theme.");
        _settingsService.UpdateHudTheme(HudTheme.NewHud);
        RefreshSelectedThemeVisuals();
    }

    private async void OnOpenWindowsSettingsClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            OrbitLogger.Info(LogCategory, "Open Windows Settings clicked from ORBIT Settings.");
            if (_controlsService != null)
            {
                await _controlsService.ToggleControlAsync(SystemControlType.Settings);
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, "Failed to launch Windows Settings.", ex);
        }
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        BackRequested?.Invoke();
    }

    private static SolidColorBrush CreateFrozenBrush(MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
