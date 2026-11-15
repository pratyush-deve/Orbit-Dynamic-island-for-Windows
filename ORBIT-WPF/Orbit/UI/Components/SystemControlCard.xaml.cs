using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Orbit.Services.SystemControls;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace Orbit.UI.Components;

public partial class SystemControlCard : UserControl
{
    public static readonly DependencyProperty ControlTypeProperty =
        DependencyProperty.Register(
            nameof(ControlType),
            typeof(SystemControlType),
            typeof(SystemControlCard),
            new PropertyMetadata(SystemControlType.Microphone, OnControlTypeChanged));

    public static readonly RoutedEvent ClickEvent =
        EventManager.RegisterRoutedEvent(
            nameof(Click),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SystemControlCard));

    public event RoutedEventHandler Click
    {
        add => AddHandler(ClickEvent, value);
        remove => RemoveHandler(ClickEvent, value);
    }

    public SystemControlType ControlType
    {
        get => (SystemControlType)GetValue(ControlTypeProperty);
        set => SetValue(ControlTypeProperty, value);
    }

    private sealed record CardPalette(
        string BlobPathData,
        WpfColor GlowColor,
        WpfBrush EnabledBackground,
        WpfBrush EnabledHoverBackground,
        WpfBrush EnabledBorder,
        WpfBrush DisabledBackground,
        WpfBrush DisabledHoverBackground,
        WpfBrush DisabledBorder,
        WpfBrush PressedBackground,
        WpfBrush EnabledBlobBrush,
        WpfBrush EnabledIconBrush,
        WpfBrush DisabledBlobBrush,
        WpfBrush DisabledIconBrush,
        WpfBrush ConnectedTextBrush);

    private static readonly WpfBrush UnavailableBackground = CreateVerticalGradient("#D8282830", "#E0202027");
    private static readonly WpfBrush UnavailableBorder = CreateSolid("#5540404D");
    private static readonly WpfBrush UnavailableBlob = CreateSolid("#464852");
    private static readonly WpfBrush UnavailableIcon = CreateSolid("#8E929E");
    private static readonly WpfBrush MutedTextBrush = CreateSolid("#9CA2AF");
    private static readonly WpfBrush DimTextBrush = CreateSolid("#7E8391");

    // Material Symbols Rounded mini badges for the Volume status pill
    private const string MiniVolumeUpData =
        "M4,9 L7,9 L11.3,4.7 C11.93,4.07 13,4.52 13,5.4 L13,18.6 C13,19.48 11.93,19.93 11.3,19.3 L7,15 L4,15 C3.45,15 3,14.55 3,14 L3,10 C3,9.45 3.45,9 4,9 Z " +
        "M14.8,8.5 C16.15,9.35 17,10.58 17,12 C17,13.42 16.15,14.65 14.8,15.5 C14.3,15.8 14,15.4 14.25,14.95 C14.95,14.1 15.35,13.1 15.35,12 C15.35,10.9 14.95,9.9 14.25,9.05 C14,8.6 14.3,8.2 14.8,8.5 Z " +
        "M16.2,5.3 C18.85,6.65 20.5,9.15 20.5,12 C20.5,14.85 18.85,17.35 16.2,18.7 C15.65,18.95 15.35,18.45 15.65,17.95 C17.65,16.5 18.85,14.35 18.85,12 C18.85,9.65 17.65,7.5 15.65,6.05 C15.35,5.55 15.65,5.05 16.2,5.3 Z";

    private const string MiniVolumeOffData =
        "M10.1,5.9 L11.3,4.7 C11.93,4.07 13,4.52 13,5.4 L13,10.0 Z " +
        "M16.2,5.3 C18.85,6.65 20.5,9.15 20.5,12 C20.5,12.85 20.32,13.68 20.0,14.45 L18.5,12.95 C18.72,12.64 18.85,12.32 18.85,12 C18.85,9.65 17.65,7.5 15.65,6.05 C15.35,5.55 15.65,5.05 16.2,5.3 Z " +
        "M4,9 L6.4,9 L13,15.6 L13,18.6 C13,19.48 11.93,19.93 11.3,19.3 L7,15 L4,15 C3.45,15 3,14.55 3,14 L3,10 C3,9.45 3.45,9 4,9 Z " +
        "M3.1,4.5 C2.7,4.1 2.7,3.45 3.1,3.05 C3.5,2.65 4.15,2.65 4.55,3.05 L20.95,19.45 C21.35,19.85 21.35,20.5 20.95,20.9 C20.55,21.3 19.9,21.3 19.5,20.9 Z";

    private static readonly Geometry MiniVolumeUpGeometry = Geometry.Parse(MiniVolumeUpData);
    private static readonly Geometry MiniVolumeOffGeometry = Geometry.Parse(MiniVolumeOffData);

    // Microphone Switch Palettes (Material 3 Switch)
    private static readonly WpfBrush MicSwitchOnTrack = CreateSolid("#7550B3");
    private static readonly WpfBrush MicSwitchOnBorder = CreateSolid("#9B76D9");
    private static readonly WpfBrush MicSwitchOnThumb = CreateSolid("#F3E8FF");
    private static readonly WpfBrush MicSwitchOnText = CreateSolid("#F5EEFF");

    private static readonly WpfBrush MicSwitchOffTrack = CreateSolid("#363242");
    private static readonly WpfBrush MicSwitchOffBorder = CreateSolid("#5C566E");
    private static readonly WpfBrush MicSwitchOffThumb = CreateSolid("#9E97B0");
    private static readonly WpfBrush MicSwitchOffText = CreateSolid("#B8B2C8");

    // Volume Tonal Pill Palettes
    private static readonly WpfBrush VolumePillActiveBg = CreateSolid("#735E3A");
    private static readonly WpfBrush VolumePillActiveBorder = CreateSolid("#967B4D");
    private static readonly WpfBrush VolumePillActiveText = CreateSolid("#FFF0C2");

    private static readonly WpfBrush VolumePillMutedBg = CreateSolid("#665435");
    private static readonly WpfBrush VolumePillMutedBorder = CreateSolid("#856E47");
    private static readonly WpfBrush VolumePillMutedText = CreateSolid("#F5D896");

    private static readonly Dictionary<SystemControlType, CardPalette> Palettes = new()
    {
        [SystemControlType.Microphone] = new CardPalette(
            BlobPathData: "M19,1.5 C28.5,1.5 35,9.5 35,19 C35,27.5 28,33 18.5,33 C9,33 2,27 2,18.5 C2,9.5 10,1.5 19,1.5 Z",
            GlowColor: ParseColor("#9B76D9"),
            EnabledBackground: CreateVerticalGradient("#D8453261", "#E034254B"),
            EnabledHoverBackground: CreateVerticalGradient("#E6503A70", "#ED3E2C59"),
            EnabledBorder: CreateSolid("#887356A1"),
            DisabledBackground: CreateVerticalGradient("#D82C2936", "#E023202B"),
            DisabledHoverBackground: CreateVerticalGradient("#E6353242", "#ED2B2836"),
            DisabledBorder: CreateSolid("#664B4759"),
            PressedBackground: CreateVerticalGradient("#CC2A1F3D", "#D620182E"),
            EnabledBlobBrush: CreateSolid("#C48FFF"),
            EnabledIconBrush: CreateSolid("#230F3D"),
            DisabledBlobBrush: CreateSolid("#504B5E"),
            DisabledIconBrush: CreateSolid("#D4CEE3"),
            ConnectedTextBrush: CreateSolid("#DFCCFF")),

        [SystemControlType.WiFi] = new CardPalette(
            BlobPathData: "M20.5,1.5 C29.5,2 35.5,8.5 35,17.5 C34.5,27 27,33 17.5,33 C8.5,33 2,26.5 2.5,17.5 C3,8 11.5,1 20.5,1.5 Z",
            GlowColor: ParseColor("#5DA9EC"),
            EnabledBackground: CreateVerticalGradient("#D82E4259", "#E0233346"),
            EnabledHoverBackground: CreateVerticalGradient("#E6364E69", "#ED2A3D54"),
            EnabledBorder: CreateSolid("#884E6F94"),
            DisabledBackground: CreateVerticalGradient("#D82B2D34", "#E022242A"),
            DisabledHoverBackground: CreateVerticalGradient("#E6343740", "#ED292C33"),
            DisabledBorder: CreateSolid("#66484B57"),
            PressedBackground: CreateVerticalGradient("#CC202E40", "#D6182330"),
            EnabledBlobBrush: CreateSolid("#82C5FF"),
            EnabledIconBrush: CreateSolid("#072038"),
            DisabledBlobBrush: CreateSolid("#4E525E"),
            DisabledIconBrush: CreateSolid("#D0D6E2"),
            ConnectedTextBrush: CreateSolid("#8CC8FF")),

        [SystemControlType.Bluetooth] = new CardPalette(
            BlobPathData: "M19.5,2 C28.5,2.5 35,9 34.5,18 C34,27 27,33 17.5,32.5 C8,32 2,26 2.5,17 C3,8 10.5,1.5 19.5,2 Z",
            GlowColor: ParseColor("#64C98E"),
            EnabledBackground: CreateVerticalGradient("#D8284538", "#E01E352B"),
            EnabledHoverBackground: CreateVerticalGradient("#E6305243", "#ED254034"),
            EnabledBorder: CreateSolid("#88467560"),
            DisabledBackground: CreateVerticalGradient("#D82E3038", "#E024262D"),
            DisabledHoverBackground: CreateVerticalGradient("#E6383A44", "#ED2C2E36"),
            DisabledBorder: CreateSolid("#884D505C"),
            PressedBackground: CreateVerticalGradient("#CC20362C", "#D6172620"),
            EnabledBlobBrush: CreateSolid("#8CE0AD"),
            EnabledIconBrush: CreateSolid("#092917"),
            DisabledBlobBrush: CreateSolid("#565863"),
            DisabledIconBrush: CreateSolid("#E6E8F0"),
            ConnectedTextBrush: CreateSolid("#9AE6B8")),

        [SystemControlType.SystemVolume] = new CardPalette(
            BlobPathData: "M19.5,2 C29.5,1.5 36,8 36,17 C36,26 28.5,33 18.5,33 C8.5,33 1,26.5 1,17.5 C1,8.5 9.5,2.5 19.5,2 Z",
            GlowColor: ParseColor("#E5B44C"),
            EnabledBackground: CreateVerticalGradient("#D854442A", "#E040331F"),
            EnabledHoverBackground: CreateVerticalGradient("#E6614E31", "#ED4B3C25"),
            EnabledBorder: CreateSolid("#88876E44"),
            DisabledBackground: CreateVerticalGradient("#D84B3D26", "#E0392E1C"),
            DisabledHoverBackground: CreateVerticalGradient("#E657472C", "#ED433622"),
            DisabledBorder: CreateSolid("#8878623D"),
            PressedBackground: CreateVerticalGradient("#CC3B301D", "#D62C2416"),
            EnabledBlobBrush: CreateSolid("#F8CA67"),
            EnabledIconBrush: CreateSolid("#261A04"),
            DisabledBlobBrush: CreateSolid("#F8CA67"),
            DisabledIconBrush: CreateSolid("#261A04"),
            ConnectedTextBrush: CreateSolid("#FFF0C2")),

        [SystemControlType.Settings] = new CardPalette(
            BlobPathData: "M19.5,1.5 C29,2.5 35.5,10 35,19 C34.5,28 27,33 17.5,33 C8,33 2,26.5 2,17.5 C2,8.5 10,0.5 19.5,1.5 Z",
            GlowColor: ParseColor("#E885AA"),
            EnabledBackground: CreateVerticalGradient("#D8523140", "#E03E2530"),
            EnabledHoverBackground: CreateVerticalGradient("#E65E394A", "#ED482B38"),
            EnabledBorder: CreateSolid("#88824E65"),
            DisabledBackground: CreateVerticalGradient("#D8523140", "#E03E2530"),
            DisabledHoverBackground: CreateVerticalGradient("#E65E394A", "#ED482B38"),
            DisabledBorder: CreateSolid("#88824E65"),
            PressedBackground: CreateVerticalGradient("#CC3D2430", "#D62E1B24"),
            EnabledBlobBrush: CreateSolid("#FAA5C4"),
            EnabledIconBrush: CreateSolid("#2B0D18"),
            DisabledBlobBrush: CreateSolid("#FAA5C4"),
            DisabledIconBrush: CreateSolid("#2B0D18"),
            ConnectedTextBrush: CreateSolid("#FAA5C4"))
    };

    private bool _isEnabled;
    private bool _isAvailable = true;
    private DateTime _lastClickTime = DateTime.MinValue;

    public SystemControlCard()
    {
        InitializeComponent();
        UpdateIconForType(ControlType);
    }

    private static WpfColor ParseColor(string hex) =>
        (WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(hex);

    private static WpfBrush CreateSolid(string hex)
    {
        var brush = new SolidColorBrush(ParseColor(hex));
        brush.Freeze();
        return brush;
    }

    private static WpfBrush CreateVerticalGradient(string topHex, string bottomHex)
    {
        var brush = new LinearGradientBrush(ParseColor(topHex), ParseColor(bottomHex), new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
        brush.Freeze();
        return brush;
    }

    private CardPalette GetPalette() => Palettes[ControlType];

    private static void OnControlTypeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SystemControlCard card && e.NewValue is SystemControlType type)
        {
            card.UpdateIconForType(type);
        }
    }

    public void UpdateIconForType(SystemControlType type)
    {
        var palette = Palettes[type];

        IconBlobPath.Data = Geometry.Parse(palette.BlobPathData);
        CardGlow.Color = palette.GlowColor;

        IconMicrophone.Visibility = type == SystemControlType.Microphone ? Visibility.Visible : Visibility.Collapsed;
        IconWiFi.Visibility = type == SystemControlType.WiFi ? Visibility.Visible : Visibility.Collapsed;
        IconBluetooth.Visibility = type == SystemControlType.Bluetooth ? Visibility.Visible : Visibility.Collapsed;
        IconSystemVolume.Visibility = type == SystemControlType.SystemVolume ? Visibility.Visible : Visibility.Collapsed;
        IconSettings.Visibility = type == SystemControlType.Settings ? Visibility.Visible : Visibility.Collapsed;

        bool isDeviceControl = type == SystemControlType.WiFi || type == SystemControlType.Bluetooth;
        bool isSettings = type == SystemControlType.Settings;

        BadgeStatus.Visibility = type == SystemControlType.Microphone ? Visibility.Visible : Visibility.Collapsed;
        TxtDeviceInfo.Visibility = isDeviceControl ? Visibility.Visible : Visibility.Collapsed;
        TxtControlName.Margin = (isSettings || type == SystemControlType.SystemVolume)
            ? new Thickness(0, 3.5, 0, 0)
            : new Thickness(0, 3.5, 0, 3.5);

        TxtControlName.Text = type switch
        {
            SystemControlType.Microphone => "Microphone",
            SystemControlType.WiFi => "Wi-Fi",
            SystemControlType.Bluetooth => "Bluetooth",
            SystemControlType.SystemVolume => "Volume",
            SystemControlType.Settings => "Settings",
            _ => type.ToString()
        };

        if (isSettings)
        {
            ApplySettingsActionVisuals();
        }
        else
        {
            CardBorder.Background = palette.DisabledBackground;
            CardBorder.BorderBrush = palette.DisabledBorder;
            IconBlobPath.Fill = palette.DisabledBlobBrush;
            ApplyIconMuteVisuals(_isEnabled, isUnavailable: !_isAvailable);
        }
    }

    /// <summary>
    /// Applies Material 3 action-button visual styling to the Settings card.
    /// It is NOT a toggle and has no ON/OFF or enabled/disabled states or badges.
    /// </summary>
    public void ApplySettingsActionVisuals()
    {
        var palette = Palettes[SystemControlType.Settings];
        _isAvailable = true;
        _isEnabled = false;
        ToolTip = "Open Windows Settings";

        BadgeStatus.Visibility = Visibility.Collapsed;
        TxtDeviceInfo.Visibility = Visibility.Collapsed;
        TxtControlName.Margin = new Thickness(0, 3.5, 0, 0);

        CardBorder.Background = palette.EnabledBackground;
        CardBorder.BorderBrush = palette.EnabledBorder;
        IconBlobPath.Fill = palette.EnabledBlobBrush;
        SettingsGearGlyph.Fill = palette.EnabledIconBrush;

        AnimateCardGlow(0.0, 1.0, 150);
    }

    public void UpdateStatus(SystemControlStatus status)
    {
        if (ControlType == SystemControlType.Settings)
        {
            ApplySettingsActionVisuals();
            return;
        }

        var palette = GetPalette();
        _isAvailable = status.IsAvailable;
        _isEnabled = status.IsEnabled;
        ToolTip = !string.IsNullOrWhiteSpace(status.Detail) ? status.Detail : status.StatusLabel;

        bool isDeviceControl = ControlType == SystemControlType.WiFi || ControlType == SystemControlType.Bluetooth;

        if (!_isAvailable)
        {
            CardBorder.Background = UnavailableBackground;
            CardBorder.BorderBrush = UnavailableBorder;
            IconBlobPath.Fill = UnavailableBlob;

            CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
            CardGlow.Opacity = 0.0;

            if (isDeviceControl)
            {
                BadgeStatus.Visibility = Visibility.Collapsed;
                TxtDeviceInfo.Visibility = Visibility.Visible;
                TxtDeviceInfo.Text = "Unavailable";
                TxtDeviceInfo.Foreground = DimTextBrush;
                TxtDeviceInfo.FontWeight = FontWeights.Normal;
            }
            else if (ControlType == SystemControlType.SystemVolume)
            {
                BadgeStatus.Visibility = Visibility.Collapsed;
                TxtDeviceInfo.Visibility = Visibility.Collapsed;
                TxtStatus.Text = string.Empty;
            }
            else
            {
                BadgeStatus.Visibility = Visibility.Visible;
                TxtDeviceInfo.Visibility = Visibility.Collapsed;
                BadgeStatus.Background = MicSwitchOffTrack;
                BadgeStatus.BorderBrush = MicSwitchOffBorder;
                VolumeBadgeIcon.Visibility = Visibility.Collapsed;
                DotStatus.Visibility = Visibility.Collapsed;
                VolumeBadgePanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
                VolumeBadgePanel.Margin = new Thickness(0);
                TxtStatus.Foreground = DimTextBrush;
                TxtStatus.Text = "N/A";
            }

            ApplyIconMuteVisuals(false, isUnavailable: true);
            return;
        }

        if (_isEnabled)
        {
            CardBorder.Background = palette.EnabledBackground;
            CardBorder.BorderBrush = palette.EnabledBorder;
            IconBlobPath.Fill = palette.EnabledBlobBrush;
            AnimateGlowOpacity(0.14, 200);

            if (isDeviceControl)
            {
                BadgeStatus.Visibility = Visibility.Collapsed;
                TxtDeviceInfo.Visibility = Visibility.Visible;
                TxtDeviceInfo.Text = status.StatusLabel;

                bool isConnected = !status.StatusLabel.Equals("Not Connected", StringComparison.OrdinalIgnoreCase) &&
                                   !status.StatusLabel.Equals("No Devices", StringComparison.OrdinalIgnoreCase) &&
                                   !status.StatusLabel.Equals("Disabled", StringComparison.OrdinalIgnoreCase);

                TxtDeviceInfo.Foreground = isConnected ? palette.ConnectedTextBrush : MutedTextBrush;
                TxtDeviceInfo.FontWeight = isConnected ? FontWeights.SemiBold : FontWeights.Normal;
            }
            else
            {
                UpdateStatusPillOrSwitch(isEnabled: true);
            }

            ApplyIconMuteVisuals(true, isUnavailable: false);
        }
        else
        {
            CardBorder.Background = palette.DisabledBackground;
            CardBorder.BorderBrush = palette.DisabledBorder;
            IconBlobPath.Fill = palette.DisabledBlobBrush;
            AnimateGlowOpacity(0.0, 200);

            if (isDeviceControl)
            {
                BadgeStatus.Visibility = Visibility.Collapsed;
                TxtDeviceInfo.Visibility = Visibility.Visible;
                TxtDeviceInfo.Text = status.StatusLabel;
                TxtDeviceInfo.Foreground = MutedTextBrush;
                TxtDeviceInfo.FontWeight = FontWeights.Normal;
            }
            else
            {
                UpdateStatusPillOrSwitch(isEnabled: false);
            }

            ApplyIconMuteVisuals(false, isUnavailable: false);
        }
    }

    private void UpdateStatusPillOrSwitch(bool isEnabled)
    {
        if (ControlType == SystemControlType.SystemVolume)
        {
            BadgeStatus.Visibility = Visibility.Collapsed;
            TxtDeviceInfo.Visibility = Visibility.Collapsed;
            TxtStatus.Text = string.Empty;
            return;
        }

        BadgeStatus.Visibility = Visibility.Visible;
        TxtDeviceInfo.Visibility = Visibility.Collapsed;

        if (ControlType == SystemControlType.Microphone)
        {
            VolumeBadgeIcon.Visibility = Visibility.Collapsed;
            DotStatus.Visibility = Visibility.Visible;

            if (isEnabled)
            {
                BadgeStatus.Background = MicSwitchOnTrack;
                BadgeStatus.BorderBrush = MicSwitchOnBorder;
                DotStatus.Fill = MicSwitchOnThumb;
                DotStatus.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
                VolumeBadgePanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                VolumeBadgePanel.Margin = new Thickness(4, 0, 16, 0);
                TxtStatus.Foreground = MicSwitchOnText;
                TxtStatus.Text = "On";
            }
            else
            {
                BadgeStatus.Background = MicSwitchOffTrack;
                BadgeStatus.BorderBrush = MicSwitchOffBorder;
                DotStatus.Fill = MicSwitchOffThumb;
                DotStatus.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                VolumeBadgePanel.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
                VolumeBadgePanel.Margin = new Thickness(16, 0, 4, 0);
                TxtStatus.Foreground = MicSwitchOffText;
                TxtStatus.Text = "Off";
            }
            return;
        }
    }

    private void ApplyIconMuteVisuals(bool isEnabled, bool isUnavailable)
    {
        var palette = GetPalette();
        var glyphBrush = isUnavailable
            ? UnavailableIcon
            : (isEnabled ? palette.EnabledIconBrush : palette.DisabledIconBrush);

        switch (ControlType)
        {
            case SystemControlType.Microphone:
                MicGlyphPath.Fill = glyphBrush;
                MicSlash.Stroke = glyphBrush;
                MicSlash.Visibility = isEnabled ? Visibility.Collapsed : Visibility.Visible;
                break;

            case SystemControlType.WiFi:
                WiFiGlyphPath.Fill = glyphBrush;
                WiFiSlash.Stroke = glyphBrush;
                WiFiSlash.Visibility = isEnabled ? Visibility.Collapsed : Visibility.Visible;
                break;

            case SystemControlType.Bluetooth:
                BluetoothRune.Stroke = glyphBrush;
                BluetoothSlash.Visibility = Visibility.Collapsed;
                break;

            case SystemControlType.SystemVolume:
                VolumeCone.Fill = glyphBrush;
                VolumeCone.Stroke = glyphBrush;
                VolumeWave1.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
                VolumeWave2.Visibility = isEnabled ? Visibility.Visible : Visibility.Collapsed;
                VolumeWave1.Stroke = glyphBrush;
                VolumeWave2.Stroke = glyphBrush;
                VolumeMuteCross.Stroke = glyphBrush;
                VolumeMuteCross.Visibility = isEnabled ? Visibility.Collapsed : Visibility.Visible;
                break;

            case SystemControlType.Settings:
                SettingsGearGlyph.Fill = glyphBrush;
                break;
        }
    }

    private void AnimateGlowOpacity(double targetOpacity, int durationMs)
    {
        var glowAnim = new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);
    }

    private void AnimateCardGlow(double targetGlowOpacity, double targetScale, int durationMs)
    {
        AnimateGlowOpacity(targetGlowOpacity, durationMs);

        var scaleAnim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        var palette = GetPalette();

        if (ControlType == SystemControlType.Settings)
        {
            CardBorder.Background = palette.EnabledHoverBackground;
            CardBorder.BorderBrush = palette.EnabledBorder;
            AnimateCardGlow(0.22, 1.02, 150);
            return;
        }

        if (!_isAvailable) return;

        CardBorder.Background = _isEnabled ? palette.EnabledHoverBackground : palette.DisabledHoverBackground;
        CardBorder.BorderBrush = _isEnabled ? palette.EnabledBorder : palette.DisabledBorder;
        AnimateCardGlow(_isEnabled ? 0.25 : 0.12, 1.02, 150);
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        var palette = GetPalette();

        if (ControlType == SystemControlType.Settings)
        {
            CardBorder.Background = palette.EnabledBackground;
            CardBorder.BorderBrush = palette.EnabledBorder;
            AnimateCardGlow(0.0, 1.0, 150);
            return;
        }

        if (!_isAvailable)
        {
            CardBorder.Background = UnavailableBackground;
            CardBorder.BorderBrush = UnavailableBorder;
            AnimateCardGlow(0.0, 1.0, 150);
            return;
        }

        CardBorder.Background = _isEnabled ? palette.EnabledBackground : palette.DisabledBackground;
        CardBorder.BorderBrush = _isEnabled ? palette.EnabledBorder : palette.DisabledBorder;
        AnimateCardGlow(_isEnabled ? 0.14 : 0.0, 1.0, 150);
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CardBorder.Background = GetPalette().PressedBackground;

        var scaleAnim = new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(70))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        TriggerClick();
    }

    private void OnCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        TriggerClick();
    }

    private void TriggerClick()
    {
        var palette = GetPalette();

        if (ControlType == SystemControlType.Settings)
        {
            CardBorder.Background = IsMouseOver ? palette.EnabledHoverBackground : palette.EnabledBackground;
        }
        else if (!_isAvailable)
        {
            CardBorder.Background = UnavailableBackground;
        }
        else if (IsMouseOver)
        {
            CardBorder.Background = _isEnabled ? palette.EnabledHoverBackground : palette.DisabledHoverBackground;
        }
        else
        {
            CardBorder.Background = _isEnabled ? palette.EnabledBackground : palette.DisabledBackground;
        }

        var scaleAnimation = new DoubleAnimation(IsMouseOver ? 1.02 : 1.0, TimeSpan.FromMilliseconds(100))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimation);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimation);

        if (DateTime.UtcNow - _lastClickTime > TimeSpan.FromMilliseconds(200))
        {
            _lastClickTime = DateTime.UtcNow;
            RaiseEvent(new RoutedEventArgs(ClickEvent, this));
        }
    }
}
