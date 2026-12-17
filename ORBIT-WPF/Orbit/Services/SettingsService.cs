using System.IO;
using System.Text.Json;
using Orbit.Core;
using Orbit.Platform.Windows;

namespace Orbit.Services;

public interface ISettingsService
{
    OrbitSettings CurrentSettings { get; }
    HudTheme CurrentHudTheme { get; }
    event Action<HudTheme>? HudThemeChanged;
    void LoadSettings();
    void SaveSettings();
    void UpdateHudTheme(HudTheme theme);
    void UpdateEyeGlow(bool enabled);
    void UpdateMobileClipboardSync(bool enabled);
    void UpdateClipboardReactions(bool enabled);
    void UpdateQuickNotesTranslucencySettings(bool autoTranslucencyEnabled, int idleDelaySeconds, int translucentOpacityPercent);
    (double X, double Y) GetTopCenterPosition(double windowWidth);
}

/// <summary>
/// Service managing local persistence of OrbitSettings in %LOCALAPPDATA%\ORBIT\settings.json.
/// Window is always deterministically positioned at top-centre of primary monitor.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private const string LogCategory = "SETTINGS";
    private readonly IMonitorService _monitorService;
    private readonly string _settingsFilePath;
    private readonly object _fileLock = new();

    public OrbitSettings CurrentSettings { get; private set; } = new();
    public HudTheme CurrentHudTheme => HudThemeExtensions.ParseOrDefault(CurrentSettings.HudTheme);
    public event Action<HudTheme>? HudThemeChanged;

    public SettingsService(IMonitorService monitorService)
    {
        _monitorService = monitorService;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(localAppData, "ORBIT");
        Directory.CreateDirectory(dir);
        _settingsFilePath = Path.Combine(dir, "settings.json");

        LoadSettings();
    }

    public void LoadSettings()
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(_settingsFilePath))
                {
                    var json = File.ReadAllText(_settingsFilePath);
                    var loaded = JsonSerializer.Deserialize<OrbitSettings>(json);
                    if (loaded != null)
                    {
                        if (loaded.QuickNotesIdleDelaySeconds < 2 || loaded.QuickNotesIdleDelaySeconds > 30)
                        {
                            loaded.QuickNotesIdleDelaySeconds = 5;
                        }
                        if (loaded.QuickNotesTranslucentOpacityPercent < 10 || loaded.QuickNotesTranslucentOpacityPercent > 80)
                        {
                            loaded.QuickNotesTranslucentOpacityPercent = 30;
                        }
                        var normalizedTheme = HudThemeExtensions.ParseOrDefault(loaded.HudTheme);
                        loaded.HudTheme = normalizedTheme.ToSettingValue();
                        CurrentSettings = loaded;
                        OrbitLogger.Info(LogCategory, $"Loaded settings from {_settingsFilePath}. EyeGlow: {CurrentSettings.EyeGlowEnabled}, HudTheme: {CurrentSettings.HudTheme}");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, "Failed to load settings file, using defaults.", ex);
            }

            CurrentSettings = new OrbitSettings();
        }
    }

    public void SaveSettings()
    {
        lock (_fileLock)
        {
            try
            {
                CurrentSettings.LastSavedUtc = DateTime.UtcNow;
                var options = new JsonSerializerOptions { WriteIndented = true };
                var json = JsonSerializer.Serialize(CurrentSettings, options);
                File.WriteAllText(_settingsFilePath, json);
                OrbitLogger.Debug(LogCategory, "Settings successfully saved.");
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, "Failed to save settings to disk.", ex);
            }
        }
    }

    public void UpdateHudTheme(HudTheme theme)
    {
        var settingValue = theme.ToSettingValue();
        bool changed = !string.Equals(CurrentSettings.HudTheme, settingValue, StringComparison.Ordinal);
        CurrentSettings.HudTheme = settingValue;
        SaveSettings();
        OrbitLogger.Info(LogCategory, $"HUD theme preference updated: {settingValue}");
        if (changed)
        {
            HudThemeChanged?.Invoke(theme);
        }
    }

    public void UpdateEyeGlow(bool enabled)
    {
        CurrentSettings.EyeGlowEnabled = enabled;
        SaveSettings();
        OrbitLogger.Info(LogCategory, $"Eye glow preference updated: {enabled}");
    }

    public void UpdateMobileClipboardSync(bool enabled)
    {
        CurrentSettings.MobileClipboardSyncEnabled = enabled;
        SaveSettings();
        OrbitLogger.Info(LogCategory, $"Mobile clipboard sync preference updated: {enabled}");
    }

    public void UpdateClipboardReactions(bool enabled)
    {
        CurrentSettings.ClipboardReactionsEnabled = enabled;
        SaveSettings();
        OrbitLogger.Info(LogCategory, $"Clipboard reactions preference updated: {enabled}");
    }

    public void UpdateQuickNotesTranslucencySettings(bool autoTranslucencyEnabled, int idleDelaySeconds, int translucentOpacityPercent)
    {
        CurrentSettings.QuickNotesAutoTranslucency = autoTranslucencyEnabled;
        CurrentSettings.QuickNotesIdleDelaySeconds = Math.Clamp(idleDelaySeconds, 2, 30);
        CurrentSettings.QuickNotesTranslucentOpacityPercent = Math.Clamp(translucentOpacityPercent, 10, 80);
        SaveSettings();
        OrbitLogger.Info(
            LogCategory,
            $"Quick Notes translucency settings updated: Enabled={autoTranslucencyEnabled}, IdleDelay={CurrentSettings.QuickNotesIdleDelaySeconds}s, Opacity={CurrentSettings.QuickNotesTranslucentOpacityPercent}%");
    }

    public (double X, double Y) GetTopCenterPosition(double windowWidth)
    {
        var primaryMonitor = _monitorService.GetPrimaryMonitor();
        var (x, y) = _monitorService.GetTopCenterPosition(primaryMonitor, windowWidth, 14.0);
        OrbitLogger.Info(LogCategory, $"Computed top-center on {primaryMonitor.DeviceName}: ({x:0.#}, {y:0.#})");
        return (x, y);
    }
}
