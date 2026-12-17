using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace Orbit.UI.Components;

/// <summary>
/// Parallelogram-shaped (-26deg) interactive card for the New HUD carousel.
/// Smoothly expands from 136 DIPs to 216 DIPs on hover while keeping inner canvas and -64deg typography crisp.
/// </summary>
[ContentProperty(nameof(IconContent))]
public partial class SlantedCard : UserControl
{
    public const double NormalWidth = 94.0;
    public const double ExpandedWidth = 148.0;

    private static readonly SolidColorBrush NormalBorder = CreateFrozenBrush(WpfColor.FromArgb(0x29, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush HoverBorder = CreateFrozenBrush(WpfColor.FromArgb(0x73, 0xFF, 0xFF, 0xFF));

    public static readonly DependencyProperty CardTitleProperty =
        DependencyProperty.Register(nameof(CardTitle), typeof(string), typeof(SlantedCard),
            new PropertyMetadata("CARD", (d, e) => ((SlantedCard)d).TxtTitle.Text = e.NewValue?.ToString() ?? string.Empty));

    public static readonly DependencyProperty CardSubtitleProperty =
        DependencyProperty.Register(nameof(CardSubtitle), typeof(string), typeof(SlantedCard),
            new PropertyMetadata(string.Empty, (d, e) => ((SlantedCard)d).TxtSubtitle.Text = e.NewValue?.ToString() ?? string.Empty));

    public static readonly DependencyProperty StatusTextProperty =
        DependencyProperty.Register(nameof(StatusText), typeof(string), typeof(SlantedCard),
            new PropertyMetadata(string.Empty, (d, e) => ((SlantedCard)d).TxtStatus.Text = e.NewValue?.ToString() ?? string.Empty));

    public static readonly DependencyProperty CardBackgroundProperty =
        DependencyProperty.Register(nameof(CardBackground), typeof(WpfBrush), typeof(SlantedCard),
            new PropertyMetadata(null, (d, e) => ((SlantedCard)d).CardRoot.Background = e.NewValue as WpfBrush));

    public static readonly DependencyProperty IconContentProperty =
        DependencyProperty.Register(nameof(IconContent), typeof(object), typeof(SlantedCard),
            new PropertyMetadata(null, (d, e) => ((SlantedCard)d).IconHost.Content = e.NewValue));

    public string CardTitle
    {
        get => (string)GetValue(CardTitleProperty);
        set => SetValue(CardTitleProperty, value);
    }

    public string CardSubtitle
    {
        get => (string)GetValue(CardSubtitleProperty);
        set => SetValue(CardSubtitleProperty, value);
    }

    public string StatusText
    {
        get => (string)GetValue(StatusTextProperty);
        set => SetValue(StatusTextProperty, value);
    }

    public WpfBrush? CardBackground
    {
        get => (WpfBrush?)GetValue(CardBackgroundProperty);
        set => SetValue(CardBackgroundProperty, value);
    }

    public object? IconContent
    {
        get => GetValue(IconContentProperty);
        set => SetValue(IconContentProperty, value);
    }

    public string DetailText { get; set; } = string.Empty;
    public bool IsHovered { get; private set; }
    public Canvas AnimationCanvas => AnimCanvas;

    /// <summary>
    /// Optional predicate provided by the parent carousel to ignore clicks after a drag gesture.
    /// </summary>
    public Func<bool>? ShouldSuppressClick { get; set; }

    public event Action<SlantedCard>? CardClicked;
    public event Action<SlantedCard, bool>? CardHoverChanged;

    public SlantedCard()
    {
        InitializeComponent();
    }

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        IsHovered = true;
        System.Windows.Controls.Panel.SetZIndex(this, 15);
        CardRoot.BorderBrush = HoverBorder;
        AnimateHoverState(hovered: true);
        CardHoverChanged?.Invoke(this, true);
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        IsHovered = false;
        System.Windows.Controls.Panel.SetZIndex(this, 1);
        CardRoot.BorderBrush = NormalBorder;
        AnimateHoverState(hovered: false);
        CardHoverChanged?.Invoke(this, false);
    }

    private void OnCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ShouldSuppressClick?.Invoke() == true)
        {
            return;
        }
        e.Handled = true;
        CardClicked?.Invoke(this);
    }

    private void AnimateHoverState(bool hovered)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(320);

        var widthAnim = new DoubleAnimation(hovered ? ExpandedWidth : NormalWidth, duration) { EasingFunction = ease };
        BeginAnimation(WidthProperty, widthAnim);

        var canvasOpacityAnim = new DoubleAnimation(hovered ? 1.0 : 0.78, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        AnimCanvas.BeginAnimation(OpacityProperty, canvasOpacityAnim);

        var scaleTarget = hovered ? 1.05 : 1.0;
        var scaleAnimX = new DoubleAnimation(scaleTarget, duration) { EasingFunction = ease };
        var scaleAnimY = new DoubleAnimation(scaleTarget, duration) { EasingFunction = ease };
        LabelScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnimX);
        LabelScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnimY);

        var pillOpacityAnim = new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        var pillHeightAnim = new DoubleAnimation(hovered ? 24.0 : 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        StatusPill.BeginAnimation(OpacityProperty, pillOpacityAnim);
        StatusPill.BeginAnimation(MaxHeightProperty, pillHeightAnim);
    }

    public void ResetHoverImmediate()
    {
        IsHovered = false;
        System.Windows.Controls.Panel.SetZIndex(this, 1);
        CardRoot.BorderBrush = NormalBorder;
        BeginAnimation(WidthProperty, null);
        Width = NormalWidth;
        AnimCanvas.BeginAnimation(OpacityProperty, null);
        AnimCanvas.Opacity = 0.78;
        LabelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        LabelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LabelScale.ScaleX = 1.0;
        LabelScale.ScaleY = 1.0;
        StatusPill.BeginAnimation(OpacityProperty, null);
        StatusPill.BeginAnimation(MaxHeightProperty, null);
        StatusPill.Opacity = 0.0;
        StatusPill.MaxHeight = 0.0;
    }

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
