using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace Orbit.UI.Components;

/// <summary>
/// Reusable interactive navigation card component for ORBIT 2.0.
/// Implements tactile micro-scale on press and neon-glow on hover inspired by Android Jetpack Compose.
/// </summary>
[ContentProperty(nameof(IconContent))]
public partial class NavigationCard : UserControl
{
    public static readonly DependencyProperty IconContentProperty =
        DependencyProperty.Register(
            nameof(IconContent),
            typeof(object),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnIconContentChanged));

    public static readonly DependencyProperty CardBadgeProperty =
        DependencyProperty.Register(
            nameof(CardBadge),
            typeof(string),
            typeof(NavigationCard),
            new PropertyMetadata(string.Empty, OnCardBadgeChanged));

    public static readonly DependencyProperty CardLabelProperty =
        DependencyProperty.Register(
            nameof(CardLabel),
            typeof(string),
            typeof(NavigationCard),
            new PropertyMetadata(string.Empty, OnCardLabelChanged));

    public static readonly DependencyProperty NormalBackgroundProperty =
        DependencyProperty.Register(
            nameof(NormalBackground),
            typeof(WpfBrush),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnThemePropertyChanged));

    public static readonly DependencyProperty HoverBackgroundProperty =
        DependencyProperty.Register(
            nameof(HoverBackground),
            typeof(WpfBrush),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnThemePropertyChanged));

    public static readonly DependencyProperty PressedBackgroundProperty =
        DependencyProperty.Register(
            nameof(PressedBackground),
            typeof(WpfBrush),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnThemePropertyChanged));

    public static readonly DependencyProperty NormalBorderBrushProperty =
        DependencyProperty.Register(
            nameof(NormalBorderBrush),
            typeof(WpfBrush),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnThemePropertyChanged));

    public static readonly DependencyProperty HoverBorderBrushProperty =
        DependencyProperty.Register(
            nameof(HoverBorderBrush),
            typeof(WpfBrush),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnThemePropertyChanged));

    public static readonly DependencyProperty PressedBorderBrushProperty =
        DependencyProperty.Register(
            nameof(PressedBorderBrush),
            typeof(WpfBrush),
            typeof(NavigationCard),
            new PropertyMetadata(null, OnThemePropertyChanged));

    public static readonly DependencyProperty GlowColorProperty =
        DependencyProperty.Register(
            nameof(GlowColor),
            typeof(WpfColor),
            typeof(NavigationCard),
            new PropertyMetadata(WpfColor.FromRgb(0xC0, 0x84, 0xFC), OnThemePropertyChanged));

    public static readonly RoutedEvent ClickEvent =
        EventManager.RegisterRoutedEvent(
            nameof(Click),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(NavigationCard));

    public event RoutedEventHandler Click
    {
        add => AddHandler(ClickEvent, value);
        remove => RemoveHandler(ClickEvent, value);
    }

    public object? IconContent
    {
        get => GetValue(IconContentProperty);
        set => SetValue(IconContentProperty, value);
    }

    public string CardBadge
    {
        get => (string)GetValue(CardBadgeProperty);
        set => SetValue(CardBadgeProperty, value);
    }

    public string CardLabel
    {
        get => (string)GetValue(CardLabelProperty);
        set => SetValue(CardLabelProperty, value);
    }

    public WpfBrush? NormalBackground
    {
        get => (WpfBrush?)GetValue(NormalBackgroundProperty);
        set => SetValue(NormalBackgroundProperty, value);
    }

    public WpfBrush? HoverBackground
    {
        get => (WpfBrush?)GetValue(HoverBackgroundProperty);
        set => SetValue(HoverBackgroundProperty, value);
    }

    public WpfBrush? PressedBackground
    {
        get => (WpfBrush?)GetValue(PressedBackgroundProperty);
        set => SetValue(PressedBackgroundProperty, value);
    }

    public WpfBrush? NormalBorderBrush
    {
        get => (WpfBrush?)GetValue(NormalBorderBrushProperty);
        set => SetValue(NormalBorderBrushProperty, value);
    }

    public WpfBrush? HoverBorderBrush
    {
        get => (WpfBrush?)GetValue(HoverBorderBrushProperty);
        set => SetValue(HoverBorderBrushProperty, value);
    }

    public WpfBrush? PressedBorderBrush
    {
        get => (WpfBrush?)GetValue(PressedBorderBrushProperty);
        set => SetValue(PressedBorderBrushProperty, value);
    }

    public WpfColor GlowColor
    {
        get => (WpfColor)GetValue(GlowColorProperty);
        set => SetValue(GlowColorProperty, value);
    }

    private const double RestingGlowOpacity = 0.08;
    private const double HoverGlowOpacity = 0.22;

    private readonly WpfBrush _normalBackground;
    private readonly WpfBrush _hoverBackground;
    private readonly WpfBrush _pressedBackground;
    private readonly WpfBrush _normalBorder = new SolidColorBrush(WpfColor.FromArgb(0x66, 0x85, 0x6B, 0xB8));
    private readonly WpfBrush _hoverBorder = new SolidColorBrush(WpfColor.FromArgb(0x99, 0xA6, 0x8C, 0xD9));
    private readonly WpfBrush _pressedBorder = new SolidColorBrush(WpfColor.FromArgb(0xB8, 0xB8, 0x9F, 0xE8));

    public NavigationCard()
    {
        InitializeComponent();

        _normalBackground = (WpfBrush)Resources["CardBrush.Normal"];
        _hoverBackground = (WpfBrush)Resources["CardBrush.Hover"];
        _pressedBackground = (WpfBrush)Resources["CardBrush.Pressed"];

        Loaded += (_, _) => ApplyThemeVisuals();
    }

    private static void OnIconContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavigationCard card)
        {
            card.IconPresenter.Content = e.NewValue;
        }
    }

    private static void OnCardBadgeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavigationCard card)
        {
            var text = e.NewValue as string;
            card.TxtBadge.Text = text ?? string.Empty;
            card.TxtBadge.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private static void OnCardLabelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavigationCard card)
        {
            card.TxtLabel.Text = (e.NewValue as string) ?? string.Empty;
        }
    }

    private static void OnThemePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NavigationCard card)
        {
            card.ApplyThemeVisuals();
        }
    }

    private void ApplyThemeVisuals()
    {
        if (CardBorder == null || CardGlow == null)
        {
            return;
        }

        CardBorder.Background = IsMouseOver
            ? (HoverBackground ?? _hoverBackground)
            : (NormalBackground ?? _normalBackground);
        CardBorder.BorderBrush = IsMouseOver
            ? (HoverBorderBrush ?? _hoverBorder)
            : (NormalBorderBrush ?? _normalBorder);
        CardGlow.Color = GlowColor;
    }

    private void AnimateGlowOpacity(double targetOpacity, int durationMs)
    {
        var glowAnim = new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardGlow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);
    }

    private void AnimateScale(double targetScale, int durationMs)
    {
        var scaleAnim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        CardBorder.Background = HoverBackground ?? _hoverBackground;
        CardBorder.BorderBrush = HoverBorderBrush ?? _hoverBorder;

        AnimateScale(1.025, 160);
        AnimateGlowOpacity(HoverGlowOpacity, 180);
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        CardBorder.Background = NormalBackground ?? _normalBackground;
        CardBorder.BorderBrush = NormalBorderBrush ?? _normalBorder;

        AnimateScale(1.0, 160);
        AnimateGlowOpacity(RestingGlowOpacity, 220);
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        CardBorder.Background = PressedBackground ?? _pressedBackground;
        CardBorder.BorderBrush = PressedBorderBrush ?? _pressedBorder;

        // Subtle tactile press scale
        AnimateScale(0.96, 75);
    }

    private DateTime _lastClickTime = DateTime.MinValue;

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
        if (IsMouseOver)
        {
            CardBorder.Background = HoverBackground ?? _hoverBackground;
            CardBorder.BorderBrush = HoverBorderBrush ?? _hoverBorder;
        }
        else
        {
            CardBorder.Background = NormalBackground ?? _normalBackground;
            CardBorder.BorderBrush = NormalBorderBrush ?? _normalBorder;
        }

        AnimateScale(IsMouseOver ? 1.025 : 1.0, 120);

        // Debounce double-trigger from preview and standard event
        if (DateTime.UtcNow - _lastClickTime > TimeSpan.FromMilliseconds(150))
        {
            _lastClickTime = DateTime.UtcNow;
            RaiseEvent(new RoutedEventArgs(ClickEvent, this));
        }
    }
}
