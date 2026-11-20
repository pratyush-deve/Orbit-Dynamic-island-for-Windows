using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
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
/// Inline visual activity card representing a tool execution event in Antigravity or local toolkits.
/// Renders a sleek, single-row card with status indicators and an expandable code details panel for multiline commands.
/// </summary>
public class AiToolActivityCard : Border
{
    private static readonly SolidColorBrush BgBrush = new((Color)ColorConverter.ConvertFromString("#1D1826"));
    private static readonly SolidColorBrush BorderBrushColor = new((Color)ColorConverter.ConvertFromString("#362F42"));
    private static readonly SolidColorBrush PurpleAccent = new((Color)ColorConverter.ConvertFromString("#D0BCFF"));
    private static readonly SolidColorBrush GreenSuccess = new((Color)ColorConverter.ConvertFromString("#10B981"));
    private static readonly SolidColorBrush RedDanger = new((Color)ColorConverter.ConvertFromString("#EF4444"));
    private static readonly SolidColorBrush AmberPending = new((Color)ColorConverter.ConvertFromString("#F59E0B"));
    private static readonly SolidColorBrush TextPrimary = new((Color)ColorConverter.ConvertFromString("#F3EFF9"));
    private static readonly SolidColorBrush TextSecondary = new((Color)ColorConverter.ConvertFromString("#CAC4D0"));
    private static readonly SolidColorBrush TextMuted = new((Color)ColorConverter.ConvertFromString("#9E98A8"));
    private static readonly SolidColorBrush CodeBgBrush = new((Color)ColorConverter.ConvertFromString("#130F1A"));
    private static readonly SolidColorBrush CodeBorderBrush = new((Color)ColorConverter.ConvertFromString("#2E273A"));

    private static readonly Geometry ChevronDownGeometry = Geometry.Parse("M7.41,8.58 L12,13.17 L16.59,8.58 L18,10 L12,16 L6,10 Z");
    private static readonly Geometry ChevronRightGeometry = Geometry.Parse("M8.59,16.59 L13.17,12 L8.59,7.41 L10,6 L16,12 L10,18 Z");

    private readonly Path _statusIcon;
    private readonly TextBlock _txtToolName;
    private readonly TextBlock _txtSummary;
    private readonly TextBlock _txtStatus;
    private readonly RotateTransform _spinnerTransform;
    private readonly Path _chevronIcon;
    private readonly Border _detailsContainer;
    private readonly TextBlock _txtFullDetails;

    private bool _isExpanded;
    private string _rawContent = string.Empty;

    public string ToolCallId { get; }
    public string CurrentStatus { get; private set; }
    public bool IsExpanded => _isExpanded;

    public AiToolActivityCard(string toolCallId, string toolName, string description, string initialStatus, string? argumentsSummary = null)
    {
        ToolCallId = toolCallId;
        CurrentStatus = initialStatus;

        Background = BgBrush;
        BorderBrush = BorderBrushColor;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(10, 7, 10, 7);
        Margin = new Thickness(0, 4, 0, 4);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Cursor = Cursors.Hand;
        ToolTip = "Click to toggle command details";

        var masterStack = new StackPanel { Orientation = Orientation.Vertical };

        // 1. Header Grid: [Status Icon] [Tool Name + 1-Line Truncated Summary] [Status Badge + Chevron]
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left Icon (Status indicator)
        _statusIcon = new Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        _spinnerTransform = new RotateTransform();
        _statusIcon.RenderTransform = _spinnerTransform;
        Grid.SetColumn(_statusIcon, 0);
        headerGrid.Children.Add(_statusIcon);

        // Center Content (Tool friendly name + sanitized single-line target/summary)
        var centerStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        _txtToolName = new TextBlock
        {
            Text = GetFriendlyToolName(toolName),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };

        _rawContent = !string.IsNullOrWhiteSpace(argumentsSummary)
            ? argumentsSummary
            : (!string.IsNullOrWhiteSpace(description) ? description : toolName);

        _txtSummary = new TextBlock
        {
            Text = SanitizeSingleLine(_rawContent),
            FontSize = 10,
            Foreground = TextMuted,
            FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0)
        };

        centerStack.Children.Add(_txtToolName);
        centerStack.Children.Add(_txtSummary);
        Grid.SetColumn(centerStack, 1);
        headerGrid.Children.Add(centerStack);

        // Right side: Status Badge + Chevron Icon
        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var statusBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#292333")),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center
        };

        _txtStatus = new TextBlock
        {
            FontSize = 9.5,
            FontWeight = FontWeights.Medium,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        statusBorder.Child = _txtStatus;
        rightStack.Children.Add(statusBorder);

        _chevronIcon = new Path
        {
            Data = ChevronRightGeometry,
            Fill = TextMuted,
            Width = 9,
            Height = 9,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        rightStack.Children.Add(_chevronIcon);

        Grid.SetColumn(rightStack, 2);
        headerGrid.Children.Add(rightStack);
        masterStack.Children.Add(headerGrid);

        // 2. Expandable Full Details Container (multiline script / arguments)
        _detailsContainer = new Border
        {
            Background = CodeBgBrush,
            BorderBrush = CodeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(24, 7, 0, 2),
            Visibility = Visibility.Collapsed
        };

        _txtFullDetails = new TextBlock
        {
            Text = _rawContent,
            FontSize = 10,
            Foreground = TextSecondary,
            FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
            TextWrapping = TextWrapping.Wrap
        };
        _detailsContainer.Child = _txtFullDetails;
        masterStack.Children.Add(_detailsContainer);

        Child = masterStack;

        // Toggle full view on click
        MouseLeftButtonUp += (s, e) =>
        {
            ToggleExpand();
            e.Handled = true;
        };

        UpdateStatus(initialStatus);
    }

    public void ToggleExpand()
    {
        _isExpanded = !_isExpanded;
        if (_isExpanded)
        {
            _detailsContainer.Visibility = Visibility.Visible;
            _chevronIcon.Data = ChevronDownGeometry;
            ToolTip = "Click to collapse command details";
        }
        else
        {
            _detailsContainer.Visibility = Visibility.Collapsed;
            _chevronIcon.Data = ChevronRightGeometry;
            ToolTip = "Click to view full command details";
        }
    }

    public void UpdateStatus(string status, string? updatedSummary = null)
    {
        CurrentStatus = status.ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(updatedSummary))
        {
            _rawContent = updatedSummary;
            _txtSummary.Text = SanitizeSingleLine(updatedSummary);
            _txtFullDetails.Text = updatedSummary;
        }

        _spinnerTransform.BeginAnimation(RotateTransform.AngleProperty, null);

        switch (CurrentStatus)
        {
            case "in_progress":
            case "running":
            case "executing":
                _statusIcon.Data = Geometry.Parse("M12,2 A10,10 0 0,1 22,12");
                _statusIcon.Stroke = PurpleAccent;
                _statusIcon.StrokeThickness = 2.2;
                _statusIcon.Fill = Brushes.Transparent;
                _txtStatus.Text = "Running";
                _txtStatus.Foreground = PurpleAccent;

                var anim = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                _spinnerTransform.BeginAnimation(RotateTransform.AngleProperty, anim);
                break;

            case "completed":
            case "success":
                _statusIcon.Data = Geometry.Parse("M9,16.17 L4.83,12 L3.41,13.41 L9,19 L21,7 L19.59,5.59 Z");
                _statusIcon.Fill = GreenSuccess;
                _statusIcon.Stroke = Brushes.Transparent;
                _statusIcon.StrokeThickness = 0;
                _txtStatus.Text = "Done";
                _txtStatus.Foreground = GreenSuccess;
                break;

            case "failed":
            case "error":
                _statusIcon.Data = Geometry.Parse("M19,6.41 L17.59,5 12,10.59 6.41,5 5,6.41 10.59,12 5,17.59 6.41,19 12,13.41 17.59,19 19,17.59 13.41,12 Z");
                _statusIcon.Fill = RedDanger;
                _statusIcon.Stroke = Brushes.Transparent;
                _statusIcon.StrokeThickness = 0;
                _txtStatus.Text = "Failed";
                _txtStatus.Foreground = RedDanger;
                break;

            case "pending":
            default:
                _statusIcon.Data = Geometry.Parse("M11.99,2 C6.47,2 2,6.48 2,12 C2,17.52 6.47,22 11.99,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 11.99,2 Z M12,20 C7.58,20 4,16.42 4,12 C4,7.58 7.58,4 12,4 C16.42,4 20,7.58 20,12 C20,16.42 16.42,20 12,20 Z M12.5,7 H11 V13 L16.25,16.15 L17,14.92 L12.5,12.25 Z");
                _statusIcon.Fill = AmberPending;
                _statusIcon.Stroke = Brushes.Transparent;
                _statusIcon.StrokeThickness = 0;
                _txtStatus.Text = "Pending";
                _txtStatus.Foreground = AmberPending;
                break;
        }
    }

    private static string SanitizeSingleLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var single = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (single.Contains("  "))
        {
            single = single.Replace("  ", " ");
        }
        return single;
    }

    private static string GetFriendlyToolName(string rawName)
    {
        return rawName.ToLowerInvariant() switch
        {
            "run_command" => "Terminal Command",
            "write_file" => "Write File",
            "read_file" => "Read File",
            "edit_file" => "Edit File",
            "list_directory" => "List Directory",
            "search_web" => "Web Search",
            "search_marketplace" => "Marketplace Search",
            _ => rawName
        };
    }
}
