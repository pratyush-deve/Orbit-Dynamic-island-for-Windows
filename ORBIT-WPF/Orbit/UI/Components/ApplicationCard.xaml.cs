using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Orbit.Models;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace Orbit.UI.Components;

/// <summary>
/// Interactive Material 3 application card representing an open desktop window.
/// Displays application icon, application name, window title, tonal surface tint, and close action.
/// </summary>
public partial class ApplicationCard : UserControl
{
    private sealed record CardPalette(
        LinearGradientBrush NormalBackground,
        LinearGradientBrush HoverBackground,
        LinearGradientBrush PressedBackground,
        WpfBrush NormalBorder,
        WpfBrush HoverBorder,
        WpfBrush PressedBorder,
        WpfBrush IconBadgeBackground,
        WpfBrush SubtitleForeground,
        WpfColor GlowColor);

    private static readonly CardPalette[] Palettes =
    [
        // 0: Soft Lavender (Browsers / Web)
        CreatePalette(
            "#DC3B2D5A", "#E4291E3F",
            "#E848376D", "#EE332650",
            "#D82F2348", "#E0201834",
            "#688A70BC", "#A6B59CE6", "#BA9E84D4",
            "#2A8D74C0", "#CEC4E8", "#8A70BE"),

        // 1: Muted Pixel Blue (Games / Media / Explorer)
        CreatePalette(
            "#DC26344E", "#E41A2438",
            "#E8304262", "#EE222E47",
            "#D81E2A3F", "#E0151E2E",
            "#685A78A3", "#A67EA3D4", "#BA6A8EC2",
            "#2A5D7EB0", "#BDCDE6", "#5A78A3"),

        // 2: Sage Green (IDEs / Developer Tools)
        CreatePalette(
            "#DC223836", "#E4172726",
            "#E82B4744", "#EE1F3432",
            "#D81B2D2B", "#E013201F",
            "#684E827A", "#A670B0A6", "#BA5E9990",
            "#2A4E857D", "#B8D6D1", "#4E827A"),

        // 3: Warm Amber-Bronze (Productivity / Documents)
        CreatePalette(
            "#DC423428", "#E42E241B",
            "#E8524132", "#EE3A2E23",
            "#D8352920", "#E0251C15",
            "#68997A5C", "#A6C49F7A", "#BAAD8A68",
            "#2A997A5C", "#DECBB8", "#997A5C"),

        // 4: Muted Rose (Communication / Chat)
        CreatePalette(
            "#DC422834", "#E42E1C24",
            "#E8523241", "#EE3A232E",
            "#D835202A", "#E025161D",
            "#6899607A", "#A6C482A0", "#BAB06F8D",
            "#2A99607A", "#E0C0CE", "#99607A")
    ];

    private CardPalette _activePalette = Palettes[0];

    public static readonly DependencyProperty WindowInfoProperty =
        DependencyProperty.Register(
            nameof(WindowInfo),
            typeof(WindowInfo),
            typeof(ApplicationCard),
            new PropertyMetadata(null, OnWindowInfoChanged));

    public WindowInfo? WindowInfo
    {
        get => (WindowInfo?)GetValue(WindowInfoProperty);
        set => SetValue(WindowInfoProperty, value);
    }

    public event Action<WindowInfo>? Activated;
    public event Action<WindowInfo>? CloseRequested;

    public ApplicationCard()
    {
        InitializeComponent();
        ApplyPaletteVisuals(_activePalette, isPressed: false);
    }

    private static CardPalette CreatePalette(
        string normalStart, string normalEnd,
        string hoverStart, string hoverEnd,
        string pressedStart, string pressedEnd,
        string normalBorder, string hoverBorder, string pressedBorder,
        string iconBadge, string subtitle, string glowHex)
    {
        return new CardPalette(
            NormalBackground: CreateGradient(normalStart, normalEnd),
            HoverBackground: CreateGradient(hoverStart, hoverEnd),
            PressedBackground: CreateGradient(pressedStart, pressedEnd),
            NormalBorder: CreateBrush(normalBorder),
            HoverBorder: CreateBrush(hoverBorder),
            PressedBorder: CreateBrush(pressedBorder),
            IconBadgeBackground: CreateBrush(iconBadge),
            SubtitleForeground: CreateBrush(subtitle),
            GlowColor: ParseColor(glowHex));
    }

    private static LinearGradientBrush CreateGradient(string startHex, string endHex)
    {
        var brush = new LinearGradientBrush(
            ParseColor(startHex),
            ParseColor(endHex),
            new WpfPoint(0, 0),
            new WpfPoint(1, 1));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = new SolidColorBrush(ParseColor(hex));
        brush.Freeze();
        return brush;
    }

    private static WpfColor ParseColor(string hex)
    {
        return (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);
    }

    private static CardPalette ResolvePalette(WindowInfo? info)
    {
        if (info == null) return Palettes[0];

        var key = $"{info.ProcessName} {info.AppName}".ToLowerInvariant();

        if (ContainsAny(key, "chrome", "msedge", "edge", "firefox", "brave", "opera", "vivaldi", "arc"))
            return Palettes[0];

        if (ContainsAny(key, "roblox", "steam", "epic", "minecraft", "valorant", "spotify", "vlc", "explorer", "discord"))
            return Palettes[1];

        if (ContainsAny(key, "antigravity", "code", "devenv", "studio", "android", "cursor", "rider", "idea", "pycharm", "webstorm", "terminal", "windowsterminal", "powershell", "pwsh", "cmd", "git"))
            return Palettes[2];

        if (ContainsAny(key, "winword", "excel", "powerpnt", "onenote", "notion", "obsidian", "acrobat", "foxit", "notepad"))
            return Palettes[3];

        if (ContainsAny(key, "slack", "teams", "zoom", "whatsapp", "telegram"))
            return Palettes[4];

        var stableKey = !string.IsNullOrWhiteSpace(info.ProcessName) ? info.ProcessName : info.AppName;
        if (string.IsNullOrWhiteSpace(stableKey)) return Palettes[0];

        unchecked
        {
            uint hash = 2166136261;
            foreach (char ch in stableKey.ToLowerInvariant())
            {
                hash ^= ch;
                hash *= 16777619;
            }
            return Palettes[(int)(hash % (uint)Palettes.Length)];
        }
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void ApplyPaletteVisuals(CardPalette palette, bool isPressed)
    {
        _activePalette = palette;

        if (isPressed)
        {
            CardBorder.Background = palette.PressedBackground;
            CardBorder.BorderBrush = palette.PressedBorder;
        }
        else if (CardBorder.IsMouseOver)
        {
            CardBorder.Background = palette.HoverBackground;
            CardBorder.BorderBrush = palette.HoverBorder;
        }
        else
        {
            CardBorder.Background = palette.NormalBackground;
            CardBorder.BorderBrush = palette.NormalBorder;
        }

        CardGlow.Color = palette.GlowColor;
        IconBadgeBorder.Background = palette.IconBadgeBackground;
        TxtTitle.Foreground = palette.SubtitleForeground;
    }

    private static void OnWindowInfoChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ApplicationCard card)
        {
            if (e.OldValue is WindowInfo oldInfo)
            {
                oldInfo.PropertyChanged -= card.OnWindowInfoPropertyChanged;
            }

            if (e.NewValue is WindowInfo newInfo)
            {
                newInfo.PropertyChanged += card.OnWindowInfoPropertyChanged;
                card.UpdateFromInfo(newInfo);
            }
            else
            {
                card.UpdateFromInfo(null);
            }
        }
    }

    private void OnWindowInfoPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (WindowInfo != null)
            {
                UpdateFromInfo(WindowInfo);
            }
        });
    }

    public void UpdateFromInfo(WindowInfo? info)
    {
        ApplyPaletteVisuals(ResolvePalette(info), isPressed: false);

        if (info == null)
        {
            TxtAppName.Text = string.Empty;
            TxtTitle.Text = string.Empty;
            ImgIcon.Source = null;
            ImgIcon.Visibility = Visibility.Collapsed;
            FallbackIcon.Visibility = Visibility.Visible;
            return;
        }

        TxtAppName.Text = string.IsNullOrWhiteSpace(info.AppName) ? info.ProcessName : info.AppName;
        TxtTitle.Text = info.Title;

        if (info.Icon != null)
        {
            ImgIcon.Source = info.Icon;
            ImgIcon.Visibility = Visibility.Visible;
            FallbackIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            ImgIcon.Source = null;
            ImgIcon.Visibility = Visibility.Collapsed;
            FallbackIcon.Visibility = Visibility.Visible;
        }
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        CardBorder.Background = _activePalette.HoverBackground;
        CardBorder.BorderBrush = _activePalette.HoverBorder;

        var glowAnim = new DoubleAnimation(0.26, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);

        var scaleAnim = new DoubleAnimation(1.018, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        CardBorder.Background = _activePalette.NormalBackground;
        CardBorder.BorderBrush = _activePalette.NormalBorder;

        var glowAnim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);

        var scaleAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnCardPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // If clicking close button, do not depress the card
        if (e.OriginalSource is DependencyObject dep && (dep == BtnClose || IsDescendantOf(dep, BtnClose)))
        {
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            CardBorder.Background = _activePalette.PressedBackground;
            CardBorder.BorderBrush = _activePalette.PressedBorder;

            var scaleAnim = new DoubleAnimation(0.97, TimeSpan.FromMilliseconds(90))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        }
    }

    private DateTime _lastActivateTime = DateTime.MinValue;

    private void TriggerActivate()
    {
        if (WindowInfo != null && DateTime.UtcNow - _lastActivateTime > TimeSpan.FromMilliseconds(200))
        {
            _lastActivateTime = DateTime.UtcNow;
            Orbit.Core.OrbitLogger.Info("APP_CARD", $"[CARD_ACTIVATED] Activating HWND 0x{WindowInfo.Handle:X} - '{WindowInfo.Title}'");
            Activated?.Invoke(WindowInfo);
        }
    }

    private void OnCardPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            if (CardBorder.IsMouseOver)
            {
                CardBorder.Background = _activePalette.HoverBackground;
                CardBorder.BorderBrush = _activePalette.HoverBorder;
            }
            else
            {
                CardBorder.Background = _activePalette.NormalBackground;
                CardBorder.BorderBrush = _activePalette.NormalBorder;
            }

            var targetScale = CardBorder.IsMouseOver ? 1.018 : 1.0;
            var scaleAnim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        }
    }

    private void OnCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;

        // If clicking close button, do not activate card
        if (e.OriginalSource is DependencyObject dep && (dep == BtnClose || IsDescendantOf(dep, BtnClose)))
        {
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            e.Handled = true;
            TriggerActivate();
        }
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject parent)
    {
        var current = node;
        while (current != null)
        {
            if (ReferenceEquals(current, parent)) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var info = WindowInfo;
        if (info != null)
        {
            bool isWin = Orbit.Platform.Windows.NativeMethods.IsWindow(info.Handle);
            Orbit.Core.OrbitLogger.Info("APP_CARD", $"[CLOSE_BUTTON_CLICKED] HWND=0x{info.Handle:X} | Title='{info.Title}' | IsWindow={isWin}");
            CloseRequested?.Invoke(info);
        }
    }
}
