namespace Orbit.Core;

/// <summary>
/// Supported HUD visual themes for ORBIT 2.0.
/// </summary>
public enum HudTheme
{
    OldHud = 0,
    NewHud = 1
}

public static class HudThemeExtensions
{
    public const string OldHudKey = "OldHud";
    public const string NewHudKey = "NewHud";

    public static HudTheme ParseOrDefault(string? value)
    {
        if (string.Equals(value?.Trim(), NewHudKey, StringComparison.OrdinalIgnoreCase))
        {
            return HudTheme.NewHud;
        }

        return HudTheme.OldHud;
    }

    public static string ToSettingValue(this HudTheme theme)
    {
        return theme == HudTheme.NewHud ? NewHudKey : OldHudKey;
    }
}
