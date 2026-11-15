using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Orbit.Core;
using Orbit.Models;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace Orbit.UI.Components;

public partial class DevAppCard : UserControl
{
    private const string LogCategory = "DEV_APP_CARD";

    public static readonly DependencyProperty AppProperty =
        DependencyProperty.Register(
            nameof(App),
            typeof(OrbitApp),
            typeof(DevAppCard),
            new PropertyMetadata(null, OnAppChanged));

    public OrbitApp? App
    {
        get => (OrbitApp?)GetValue(AppProperty);
        set => SetValue(AppProperty, value);
    }

    public static readonly RoutedEvent ClickEvent =
        EventManager.RegisterRoutedEvent(
            nameof(Click),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(DevAppCard));

    public event RoutedEventHandler Click
    {
        add => AddHandler(ClickEvent, value);
        remove => RemoveHandler(ClickEvent, value);
    }

    private readonly record struct AppCardPalette(
        WpfBrush DefaultBg,
        WpfBrush HoverBg,
        WpfBrush PressedBg,
        WpfBrush DefaultBorder,
        WpfBrush HoverBorder,
        WpfColor GlowColor);

    private static readonly AppCardPalette LavenderPalette = CreatePalette(
        topNormal: WpfColor.FromArgb(0xDC, 0x3D, 0x2F, 0x5C),
        bottomNormal: WpfColor.FromArgb(0xE4, 0x2C, 0x21, 0x44),
        topHover: WpfColor.FromArgb(0xE8, 0x4C, 0x3B, 0x70),
        bottomHover: WpfColor.FromArgb(0xF0, 0x38, 0x2B, 0x56),
        topPressed: WpfColor.FromArgb(0xD4, 0x31, 0x25, 0x4A),
        bottomPressed: WpfColor.FromArgb(0xDC, 0x23, 0x1A, 0x36),
        defaultBorder: WpfColor.FromArgb(0x72, 0x8C, 0x72, 0xBF),
        hoverBorder: WpfColor.FromArgb(0xA4, 0xAE, 0x96, 0xDE),
        glowColor: WpfColor.FromRgb(0x8A, 0x70, 0xBE));

    private static readonly AppCardPalette SlateBluePalette = CreatePalette(
        topNormal: WpfColor.FromArgb(0xDC, 0x28, 0x35, 0x4E),
        bottomNormal: WpfColor.FromArgb(0xE4, 0x1D, 0x27, 0x3B),
        topHover: WpfColor.FromArgb(0xE8, 0x34, 0x44, 0x62),
        bottomHover: WpfColor.FromArgb(0xF0, 0x26, 0x33, 0x4C),
        topPressed: WpfColor.FromArgb(0xD4, 0x20, 0x2B, 0x40),
        bottomPressed: WpfColor.FromArgb(0xDC, 0x17, 0x1F, 0x2E),
        defaultBorder: WpfColor.FromArgb(0x72, 0x5C, 0x79, 0xA3),
        hoverBorder: WpfColor.FromArgb(0x9E, 0x7C, 0x9B, 0xC4),
        glowColor: WpfColor.FromRgb(0x5E, 0x7F, 0xA8));

    private static readonly AppCardPalette AmberBronzePalette = CreatePalette(
        topNormal: WpfColor.FromArgb(0xDC, 0x43, 0x34, 0x2C),
        bottomNormal: WpfColor.FromArgb(0xE4, 0x32, 0x25, 0x1F),
        topHover: WpfColor.FromArgb(0xE8, 0x54, 0x42, 0x38),
        bottomHover: WpfColor.FromArgb(0xF0, 0x3F, 0x30, 0x28),
        topPressed: WpfColor.FromArgb(0xD4, 0x36, 0x2A, 0x23),
        bottomPressed: WpfColor.FromArgb(0xDC, 0x28, 0x1E, 0x19),
        defaultBorder: WpfColor.FromArgb(0x72, 0x96, 0x74, 0x62),
        hoverBorder: WpfColor.FromArgb(0xA8, 0xB8, 0x94, 0x80),
        glowColor: WpfColor.FromRgb(0x9C, 0x78, 0x64));

    private static readonly AppCardPalette SageGreenPalette = CreatePalette(
        topNormal: WpfColor.FromArgb(0xDC, 0x24, 0x3B, 0x32),
        bottomNormal: WpfColor.FromArgb(0xE4, 0x1A, 0x2C, 0x25),
        topHover: WpfColor.FromArgb(0xE8, 0x2E, 0x4B, 0x40),
        bottomHover: WpfColor.FromArgb(0xF0, 0x22, 0x38, 0x2F),
        topPressed: WpfColor.FromArgb(0xD4, 0x1D, 0x30, 0x28),
        bottomPressed: WpfColor.FromArgb(0xDC, 0x14, 0x23, 0x1D),
        defaultBorder: WpfColor.FromArgb(0x72, 0x52, 0x87, 0x70),
        hoverBorder: WpfColor.FromArgb(0x9A, 0x72, 0xA8, 0x90),
        glowColor: WpfColor.FromRgb(0x54, 0x8C, 0x72));

    private static readonly AppCardPalette MutedRosePalette = CreatePalette(
        topNormal: WpfColor.FromArgb(0xDC, 0x42, 0x28, 0x34),
        bottomNormal: WpfColor.FromArgb(0xE4, 0x31, 0x1D, 0x26),
        topHover: WpfColor.FromArgb(0xE8, 0x52, 0x32, 0x42),
        bottomHover: WpfColor.FromArgb(0xF0, 0x3E, 0x25, 0x31),
        topPressed: WpfColor.FromArgb(0xD4, 0x35, 0x20, 0x2A),
        bottomPressed: WpfColor.FromArgb(0xDC, 0x27, 0x17, 0x1E),
        defaultBorder: WpfColor.FromArgb(0x72, 0x94, 0x5A, 0x6E),
        hoverBorder: WpfColor.FromArgb(0xA8, 0xB5, 0x76, 0x8C),
        glowColor: WpfColor.FromRgb(0x96, 0x5A, 0x70));

    private AppCardPalette _activePalette = LavenderPalette;

    public DevAppCard()
    {
        InitializeComponent();
        ApplyPaletteVisuals(isHovered: false);
    }

    private static AppCardPalette CreatePalette(
        WpfColor topNormal, WpfColor bottomNormal,
        WpfColor topHover, WpfColor bottomHover,
        WpfColor topPressed, WpfColor bottomPressed,
        WpfColor defaultBorder, WpfColor hoverBorder, WpfColor glowColor)
    {
        return new AppCardPalette(
            CreateGradient(topNormal, bottomNormal),
            CreateGradient(topHover, bottomHover),
            CreateGradient(topPressed, bottomPressed),
            CreateBrush(defaultBorder),
            CreateBrush(hoverBorder),
            glowColor);
    }

    private static LinearGradientBrush CreateGradient(WpfColor top, WpfColor bottom)
    {
        var brush = new LinearGradientBrush(top, bottom, new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static AppCardPalette SelectPalette(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return LavenderPalette;

        if (appName.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Code", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Cursor", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Docker", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Sublime", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Discord", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Telegram", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Teams", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Zoom", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Word", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Outlook", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("OneDrive", StringComparison.OrdinalIgnoreCase))
        {
            return SlateBluePalette;
        }

        if (appName.Contains("Chrome", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Brave", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Firefox", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Edge", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Postman", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Git", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("PowerPoint", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Notion", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("OneNote", StringComparison.OrdinalIgnoreCase))
        {
            return AmberBronzePalette;
        }

        if (appName.Contains("Node", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Mongo", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Terminal", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("PowerShell", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Excel", StringComparison.OrdinalIgnoreCase))
        {
            return SageGreenPalette;
        }

        if (appName.Contains("Instagram", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("YouTube", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Slack", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Acrobat", StringComparison.OrdinalIgnoreCase))
        {
            return MutedRosePalette;
        }

        if (appName.Contains("Studio", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Visual Studio", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Rider", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Eclipse", StringComparison.OrdinalIgnoreCase))
        {
            return LavenderPalette;
        }

        return (unchecked((uint)appName.GetHashCode(StringComparison.OrdinalIgnoreCase)) % 5) switch
        {
            0 => LavenderPalette,
            1 => SlateBluePalette,
            2 => AmberBronzePalette,
            3 => SageGreenPalette,
            _ => MutedRosePalette
        };
    }

    private void ApplyPaletteVisuals(bool isHovered)
    {
        CardBorder.Background = isHovered ? _activePalette.HoverBg : _activePalette.DefaultBg;
        CardBorder.BorderBrush = isHovered ? _activePalette.HoverBorder : _activePalette.DefaultBorder;
        CardGlow.Color = _activePalette.GlowColor;
    }

    private static void OnAppChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DevAppCard card)
        {
            card.UpdateCard();
        }
    }

    public void UpdateCard()
    {
        if (App == null)
        {
            _activePalette = LavenderPalette;
            ApplyPaletteVisuals(IsMouseOver);
            TxtAppName.Text = string.Empty;
            ImgAppIcon.Source = null;
            ImgAppIcon.Visibility = Visibility.Collapsed;
            FallbackIcon.Visibility = Visibility.Collapsed;
            return;
        }

        _activePalette = SelectPalette(App.Name);
        ApplyPaletteVisuals(IsMouseOver);

        TxtAppName.Text = App.Name;
        ToolTip = $"{App.Name} ({App.ExecutablePath})";

        if (App.Icon != null)
        {
            ImgAppIcon.Source = App.Icon;
            ImgAppIcon.Visibility = Visibility.Visible;
            FallbackIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            ImgAppIcon.Source = null;
            ImgAppIcon.Visibility = Visibility.Collapsed;
            FallbackIcon.Visibility = Visibility.Visible;

            // Generate monogram if short
            string glyph = App.Name.Length > 2 ? App.Name[..2].ToUpperInvariant() : "</>";
            TxtFallbackGlyph.Text = glyph;
        }
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        ApplyPaletteVisuals(isHovered: true);

        var glowAnim = new DoubleAnimation(0.26, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);

        var scaleAnim = new DoubleAnimation(1.025, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        ApplyPaletteVisuals(isHovered: false);

        var glowAnim = new DoubleAnimation(0.12, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);

        var scaleAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CardBorder.Background = _activePalette.PressedBg;

        var scaleAnim = new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(75))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ApplyPaletteVisuals(IsMouseOver);

        var scaleAnim = new DoubleAnimation(IsMouseOver ? 1.025 : 1.0, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnCardClicked(object sender, MouseButtonEventArgs e)
    {
        if (App == null) return;

        // Raise click event for parent container handling (e.g. window activation in hubs)
        var args = new RoutedEventArgs(ClickEvent, this);
        RaiseEvent(args);
        if (args.Handled) return;

        // Default direct launch fallback
        try
        {
            OrbitLogger.Info(LogCategory, $"Card clicked: Launching single app '{App.Name}'...");

            if (!string.IsNullOrWhiteSpace(App.ExecutablePath) &&
                App.ExecutablePath.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                var psiShell = new ProcessStartInfo("explorer.exe", App.ExecutablePath)
                {
                    UseShellExecute = true
                };
                Process.Start(psiShell);
                return;
            }

            var psi = new ProcessStartInfo
            {
                FileName = App.ExecutablePath,
                Arguments = App.Arguments ?? string.Empty,
                UseShellExecute = true
            };
            if (!string.IsNullOrWhiteSpace(App.WorkingDirectory) && Directory.Exists(App.WorkingDirectory))
            {
                psi.WorkingDirectory = App.WorkingDirectory;
            }
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to launch '{App.Name}'.", ex);
        }
    }
}

