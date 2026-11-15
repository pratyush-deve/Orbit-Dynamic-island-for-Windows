using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Orbit.Models;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace Orbit.UI.Components;

public partial class DevAppRow : UserControl
{
    public static readonly DependencyProperty AppProperty =
        DependencyProperty.Register(
            nameof(App),
            typeof(OrbitApp),
            typeof(DevAppRow),
            new PropertyMetadata(null, OnAppChanged));

    public OrbitApp? App
    {
        get => (OrbitApp?)GetValue(AppProperty);
        set => SetValue(AppProperty, value);
    }

    public event Action<OrbitApp, bool>? Toggled;

    private readonly WpfBrush _rowRestingSelected = CreateFrozenBrush(WpfColor.FromArgb(0xD0, 0x29, 0x22, 0x40));
    private readonly WpfBrush _rowRestingUnselected = CreateFrozenBrush(WpfColor.FromArgb(0xBC, 0x21, 0x1C, 0x32));
    private readonly WpfBrush _rowHover = CreateFrozenBrush(WpfColor.FromArgb(0xDC, 0x33, 0x2B, 0x4E));
    private readonly WpfBrush _borderRestingSelected = CreateFrozenBrush(WpfColor.FromArgb(0x62, 0x7E, 0x72, 0xA8));
    private readonly WpfBrush _borderRestingUnselected = CreateFrozenBrush(WpfColor.FromArgb(0x44, 0x5E, 0x55, 0x7E));
    private readonly WpfBrush _borderHover = CreateFrozenBrush(WpfColor.FromArgb(0x86, 0x9A, 0x8E, 0xC4));

    private readonly WpfBrush _trackEnabled = CreateFrozenBrush(WpfColor.FromRgb(0xB0, 0x90, 0xF7));
    private readonly WpfBrush _trackDisabled = CreateFrozenBrush(WpfColor.FromRgb(0x38, 0x34, 0x47));
    private readonly WpfBrush _trackBorderEnabled = CreateFrozenBrush(WpfColor.FromRgb(0xCB, 0xB6, 0xFF));
    private readonly WpfBrush _trackBorderDisabled = CreateFrozenBrush(WpfColor.FromRgb(0x5C, 0x56, 0x70));
    private readonly WpfBrush _thumbEnabled = CreateFrozenBrush(WpfColor.FromRgb(0xFF, 0xFF, 0xFF));
    private readonly WpfBrush _thumbDisabled = CreateFrozenBrush(WpfColor.FromRgb(0xEA, 0xE6, 0xF5));

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public DevAppRow()
    {
        InitializeComponent();
    }

    private static void OnAppChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DevAppRow row)
        {
            if (e.OldValue is OrbitApp oldApp)
            {
                oldApp.PropertyChanged -= row.OnAppPropertyChanged;
            }

            if (e.NewValue is OrbitApp newApp)
            {
                newApp.PropertyChanged += row.OnAppPropertyChanged;
                row.UpdateRow();
            }
            else
            {
                row.UpdateRow();
            }
        }
    }

    private void OnAppPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DevApp.IsSelected))
        {
            Dispatcher.BeginInvoke(UpdateToggleVisuals);
        }
    }

    public void UpdateRow()
    {
        if (App == null)
        {
            TxtAppName.Text = string.Empty;
            ImgIcon.Source = null;
            ImgIcon.Visibility = Visibility.Collapsed;
            FallbackIcon.Visibility = Visibility.Collapsed;
            return;
        }

        TxtAppName.Text = App.Name;

        if (App.Icon != null)
        {
            ImgIcon.Source = App.Icon;
            ImgIcon.Visibility = Visibility.Visible;
            FallbackIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            ImgIcon.Source = null;
            ImgIcon.Visibility = Visibility.Collapsed;
            FallbackIcon.Visibility = Visibility.Visible;
            string glyph = App.Name.Length > 2 ? App.Name[..2].ToUpperInvariant() : "</>";
            TxtFallbackGlyph.Text = glyph;
        }

        UpdateToggleVisuals();
    }

    private void UpdateToggleVisuals()
    {
        bool isEnabled = App?.IsSelected ?? false;

        if (!IsMouseOver)
        {
            RowBorder.Background = isEnabled ? _rowRestingSelected : _rowRestingUnselected;
            RowBorder.BorderBrush = isEnabled ? _borderRestingSelected : _borderRestingUnselected;
        }

        ToggleTrack.Background = isEnabled ? _trackEnabled : _trackDisabled;
        ToggleTrack.BorderBrush = isEnabled ? _trackBorderEnabled : _trackBorderDisabled;
        ToggleThumb.Fill = isEnabled ? _thumbEnabled : _thumbDisabled;
        ToggleThumb.Width = isEnabled ? 15 : 13;
        ToggleThumb.Height = isEnabled ? 15 : 13;

        ToggleGlow.Opacity = isEnabled ? 0.28 : 0.0;

        if (isEnabled)
        {
            ToggleThumb.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            ToggleThumb.Margin = new Thickness(0, 0, 2.5, 0);
        }
        else
        {
            ToggleThumb.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            ToggleThumb.Margin = new Thickness(3, 0, 0, 0);
        }
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        RowBorder.Background = _rowHover;
        RowBorder.BorderBrush = _borderHover;
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        bool isEnabled = App?.IsSelected ?? false;
        RowBorder.Background = isEnabled ? _rowRestingSelected : _rowRestingUnselected;
        RowBorder.BorderBrush = isEnabled ? _borderRestingSelected : _borderRestingUnselected;
    }

    private void OnRowClicked(object sender, MouseButtonEventArgs e)
    {
        ToggleState();
    }

    private void OnToggleClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ToggleState();
    }

    private void ToggleState()
    {
        if (App == null) return;

        bool newState = !App.IsSelected;
        App.IsSelected = newState;
        UpdateToggleVisuals();
        Toggled?.Invoke(App, newState);
    }
}
