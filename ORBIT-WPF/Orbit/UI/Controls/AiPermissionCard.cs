using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Orbit.Services.Ai.Acp.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using FontFamily = System.Windows.Media.FontFamily;
using Button = System.Windows.Controls.Button;
using Panel = System.Windows.Controls.Panel;
using Orientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;
using Cursors = System.Windows.Input.Cursors;

namespace Orbit.UI.Controls;

/// <summary>
/// Inline permission card displayed when Antigravity ACP tools request confirmation.
/// Dynamically renders advertised permission buttons with zero default WPF button chrome,
/// and collapses into an expandable single-row summary once resolved.
/// </summary>
public class AiPermissionCard : Border
{
    private static readonly SolidColorBrush BgBrush = new((Color)ColorConverter.ConvertFromString("#211A2B"));
    private static readonly SolidColorBrush BorderBrushColor = new((Color)ColorConverter.ConvertFromString("#4F3F66"));
    private static readonly SolidColorBrush PurpleAccent = new((Color)ColorConverter.ConvertFromString("#D0BCFF"));
    private static readonly SolidColorBrush TextPrimary = new((Color)ColorConverter.ConvertFromString("#FFFFFF"));
    private static readonly SolidColorBrush TextSecondary = new((Color)ColorConverter.ConvertFromString("#CAC4D0"));
    private static readonly SolidColorBrush TextMuted = new((Color)ColorConverter.ConvertFromString("#9E98A8"));
    private static readonly SolidColorBrush RedDanger = new((Color)ColorConverter.ConvertFromString("#F87171"));
    private static readonly SolidColorBrush GreenSuccess = new((Color)ColorConverter.ConvertFromString("#34D399"));
    private static readonly SolidColorBrush CodeBgBrush = new((Color)ColorConverter.ConvertFromString("#17131E"));
    private static readonly SolidColorBrush CodeBorderBrush = new((Color)ColorConverter.ConvertFromString("#342A45"));

    private static readonly Geometry ChevronDownGeometry = Geometry.Parse("M7.41,8.58 L12,13.17 L16.59,8.58 L18,10 L12,16 L6,10 Z");
    private static readonly Geometry ChevronRightGeometry = Geometry.Parse("M8.59,16.59 L13.17,12 L8.59,7.41 L10,6 L16,12 L10,18 Z");

    private readonly StackPanel _mainStack;
    private readonly StackPanel _detailsStack;
    private readonly StackPanel _buttonContainer;
    private readonly TextBlock _statusFeedback;
    private readonly TextBlock _txtCollapsedSummary;
    private readonly Path _chevronIcon;
    private readonly List<Button> _optionButtons = new();

    private bool _isResolved;
    private bool _isCollapsed;
    private string _decisionText = string.Empty;
    private SolidColorBrush _decisionBrush = TextPrimary;

    public AcpPermissionRequest Request { get; }
    public bool IsResolved => _isResolved;
    public bool IsCollapsed => _isCollapsed;

    public AiPermissionCard(AcpPermissionRequest request, Action<string> onOptionSelected)
    {
        Request = request;

        Background = BgBrush;
        BorderBrush = BorderBrushColor;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(14);
        Padding = new Thickness(14, 11, 14, 11);
        Margin = new Thickness(0, 5, 0, 5);
        HorizontalAlignment = HorizontalAlignment.Stretch;

        _mainStack = new StackPanel { Orientation = Orientation.Vertical };

        // 1. Header Grid: Shield icon + Title / Collapsed summary + Chevron
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var shieldIcon = new Path
        {
            Data = Geometry.Parse("M12,1 L3,5 V11 C3,16.55 6.84,21.74 12,23 C17.16,21.74 21,16.55 21,11 V5 L12,1 Z M12,11.99 H19 C18.47,16.11 15.72,19.78 12,20.93 V12 H5 V6.3 L12,3.19 V11.99 Z"),
            Fill = PurpleAccent,
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(shieldIcon, 0);
        headerGrid.Children.Add(shieldIcon);

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };

        var txtHeader = new TextBlock
        {
            Text = "Permission Required",
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        titleStack.Children.Add(txtHeader);

        _txtCollapsedSummary = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = PurpleAccent,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        titleStack.Children.Add(_txtCollapsedSummary);

        Grid.SetColumn(titleStack, 1);
        headerGrid.Children.Add(titleStack);

        _chevronIcon = new Path
        {
            Data = ChevronRightGeometry,
            Fill = TextMuted,
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(_chevronIcon, 2);
        headerGrid.Children.Add(_chevronIcon);

        _mainStack.Children.Add(headerGrid);

        // 2. Details Stack (Tool name, target code box)
        _detailsStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 8, 0, 0)
        };

        string targetDetail = ExtractTargetDetail(request);

        var txtTool = new TextBlock
        {
            Text = $"Tool: {request.ToolName}",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = PurpleAccent,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        _detailsStack.Children.Add(txtTool);

        string contentText = !string.IsNullOrWhiteSpace(targetDetail)
            ? targetDetail
            : (!string.IsNullOrWhiteSpace(request.Description) ? request.Description : string.Empty);

        if (!string.IsNullOrWhiteSpace(contentText))
        {
            var codeContainer = new Border
            {
                Background = CodeBgBrush,
                BorderBrush = CodeBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 2, 0, 8)
            };

            var txtContent = new TextBlock
            {
                Text = contentText,
                FontSize = 10.5,
                Foreground = TextSecondary,
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                TextWrapping = TextWrapping.Wrap
            };
            codeContainer.Child = txtContent;
            _detailsStack.Children.Add(codeContainer);
        }

        _mainStack.Children.Add(_detailsStack);

        // 3. Status feedback line (shown in expanded view once resolved)
        _statusFeedback = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 6)
        };
        _mainStack.Children.Add(_statusFeedback);

        // 4. Dynamic Action Buttons (direct child of _mainStack so LastOrDefault<StackPanel> matches)
        _buttonContainer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 2, 0, 0)
        };

        if (request.Options != null && request.Options.Count > 0)
        {
            foreach (var opt in request.Options)
            {
                var btn = CreateOptionButton(opt, onOptionSelected);
                _optionButtons.Add(btn);
                _buttonContainer.Children.Add(btn);
            }
        }
        else
        {
            var btnSafeReject = CreateRefusalButton("Unsupported / Deny", "deny", onOptionSelected);
            _buttonContainer.Children.Add(btnSafeReject);
        }

        _mainStack.Children.Add(_buttonContainer);
        Child = _mainStack;

        // Interactive toggle when resolved
        MouseLeftButtonUp += (s, e) =>
        {
            if (_isResolved)
            {
                ToggleCollapse();
                e.Handled = true;
            }
        };
    }

    private Button CreateOptionButton(AcpPermissionOption option, Action<string> onOptionSelected)
    {
        bool isDeny = option.Kind != null && (option.Kind.Contains("reject") || option.Kind.Contains("deny") || option.Kind.Contains("cancel"))
                      || option.OptionId.Equals("deny", StringComparison.OrdinalIgnoreCase);

        var btn = new Button
        {
            Height = 28,
            Cursor = Cursors.Hand,
            Margin = new Thickness(6, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            FocusVisualStyle = null
        };

        // ControlTemplate with ContentPresenter removes all default rectangular button chrome
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        template.VisualTree = presenter;
        btn.Template = template;

        var border = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 5, 14, 5),
            Background = isDeny
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#362029"))
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D0BCFF")),
            BorderBrush = isDeny
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#662D3E"))
                : Brushes.Transparent,
            BorderThickness = new Thickness(isDeny ? 1 : 0)
        };

        var tb = new TextBlock
        {
            Text = option.Name,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = isDeny
                ? RedDanger
                : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1D192B")),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        border.Child = tb;
        btn.Content = border;

        btn.Click += (s, e) =>
        {
            if (_isResolved) return;
            _isResolved = true;

            DisableAllButtons();
            _decisionText = isDeny ? $"✕ Denied: {option.Name}" : $"✓ Approved: {option.Name}";
            _decisionBrush = isDeny ? RedDanger : GreenSuccess;

            _statusFeedback.Text = _decisionText;
            _statusFeedback.Foreground = _decisionBrush;

            CollapseCard();
            onOptionSelected(option.OptionId);
        };

        return btn;
    }

    private Button CreateRefusalButton(string label, string optionId, Action<string> onOptionSelected)
    {
        var btn = new Button
        {
            Height = 28,
            Cursor = Cursors.Hand,
            Margin = new Thickness(6, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            FocusVisualStyle = null
        };

        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        template.VisualTree = presenter;
        btn.Template = template;

        var border = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 5, 14, 5),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#362029")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#662D3E")),
            BorderThickness = new Thickness(1)
        };

        var tb = new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = RedDanger,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        border.Child = tb;
        btn.Content = border;

        btn.Click += (s, e) =>
        {
            if (_isResolved) return;
            _isResolved = true;

            DisableAllButtons();
            _decisionText = $"✕ Denied: {label}";
            _decisionBrush = RedDanger;

            _statusFeedback.Text = _decisionText;
            _statusFeedback.Foreground = _decisionBrush;

            CollapseCard();
            onOptionSelected(optionId);
        };

        return btn;
    }

    public void MarkDenied(string reason = "Permission denied or cancelled.")
    {
        if (_isResolved) return;
        _isResolved = true;

        DisableAllButtons();
        _decisionText = $"✕ {reason}";
        _decisionBrush = RedDanger;

        _statusFeedback.Text = _decisionText;
        _statusFeedback.Foreground = _decisionBrush;

        CollapseCard();
    }

    private void DisableAllButtons()
    {
        _buttonContainer.Visibility = Visibility.Collapsed;
        foreach (var b in _optionButtons)
        {
            b.IsEnabled = false;
        }
    }

    private void CollapseCard()
    {
        _isCollapsed = true;
        _detailsStack.Visibility = Visibility.Collapsed;
        _statusFeedback.Visibility = Visibility.Collapsed;
        _buttonContainer.Visibility = Visibility.Collapsed;

        _txtCollapsedSummary.Text = $"• {Request.ToolName} {_decisionText}";
        _txtCollapsedSummary.Foreground = _decisionBrush;
        _txtCollapsedSummary.Visibility = Visibility.Visible;

        _chevronIcon.Data = ChevronRightGeometry;
        _chevronIcon.Visibility = Visibility.Visible;

        Padding = new Thickness(12, 7, 12, 7);
        Cursor = Cursors.Hand;
        ToolTip = "Click to view permission details";
    }

    private void ExpandCard()
    {
        _isCollapsed = false;
        _detailsStack.Visibility = Visibility.Visible;
        _statusFeedback.Visibility = Visibility.Visible;
        if (!_isResolved)
        {
            _buttonContainer.Visibility = Visibility.Visible;
        }

        _txtCollapsedSummary.Visibility = Visibility.Collapsed;

        _chevronIcon.Data = ChevronDownGeometry;
        _chevronIcon.Visibility = Visibility.Visible;

        Padding = new Thickness(14, 11, 14, 11);
        Cursor = Cursors.Hand;
        ToolTip = "Click to collapse permission card";
    }

    public void ToggleCollapse()
    {
        if (!_isResolved) return;
        if (_isCollapsed) ExpandCard();
        else CollapseCard();
    }

    private static string ExtractTargetDetail(AcpPermissionRequest req)
    {
        try
        {
            if (req.RawArguments.ValueKind == JsonValueKind.Object)
            {
                if (req.RawArguments.TryGetProperty("CommandLine", out var cmd))
                    return cmd.GetString() ?? "";
                if (req.RawArguments.TryGetProperty("command", out var cmd2))
                    return cmd2.GetString() ?? "";
                if (req.RawArguments.TryGetProperty("path", out var p))
                    return $"Path: {p.GetString()}";
                if (req.RawArguments.TryGetProperty("query", out var q))
                    return $"Query: {q.GetString()}";
            }
        }
        catch { }
        return string.Empty;
    }
}
