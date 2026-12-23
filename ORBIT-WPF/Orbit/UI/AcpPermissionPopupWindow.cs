using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Orbit.Services.Ai.Acp.Models;
using Orbit.UI.Controls;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace Orbit.UI;

/// <summary>
/// Topmost bottom-right approval popup shown when an Antigravity ACP tool (such as run_command)
/// requests permission while the AI Monitor chat panel is hidden or collapsed (e.g. voice mode).
/// Reuses <see cref="AiPermissionCard"/> for dynamic option buttons and auto-denies on timeout/close
/// so voice sessions can never deadlock silently on a hidden card.
/// </summary>
public sealed class AcpPermissionPopupWindow : Window
{
    private const int DefaultTimeoutSeconds = 60;

    private static readonly SolidColorBrush BgBrush = new((Color)ColorConverter.ConvertFromString("#101014"));
    private static readonly SolidColorBrush AccentPurple = new((Color)ColorConverter.ConvertFromString("#A855F7"));
    private static readonly SolidColorBrush BadgeBg = new((Color)ColorConverter.ConvertFromString("#2E1065"));
    private static readonly SolidColorBrush BadgeText = new((Color)ColorConverter.ConvertFromString("#C084FC"));
    private static readonly SolidColorBrush TextPrimary = new((Color)ColorConverter.ConvertFromString("#F8FAFC"));
    private static readonly SolidColorBrush TextMuted = new((Color)ColorConverter.ConvertFromString("#94A3B8"));

    private readonly AcpPermissionRequest _request;
    private readonly Action<string> _onResolved;
    private readonly TextBlock _countdownText;
    private readonly DispatcherTimer _countdownTimer;
    private int _remainingSeconds;
    private bool _resolved;

    public AcpPermissionPopupWindow(
        AcpPermissionRequest request,
        Action<string> onResolved,
        int timeoutSeconds = DefaultTimeoutSeconds)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _onResolved = onResolved ?? throw new ArgumentNullException(nameof(onResolved));
        _remainingSeconds = Math.Max(5, timeoutSeconds);

        Title = "ORBIT Tool Approval";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ResizeMode = ResizeMode.NoResize;

        var outerBorder = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = BgBrush,
            BorderBrush = AccentPurple,
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(16),
            Margin = new Thickness(12)
        };

        var rootStack = new StackPanel { Orientation = Orientation.Vertical };

        // Header row: title + countdown badge + close button
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = "ORBIT Tool Approval",
            Foreground = TextPrimary,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        Grid.SetColumn(titleText, 0);
        headerGrid.Children.Add(titleText);

        var countdownBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = BadgeBg,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(8, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _countdownText = new TextBlock
        {
            Text = $"{_remainingSeconds}s",
            Foreground = BadgeText,
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        countdownBadge.Child = _countdownText;
        Grid.SetColumn(countdownBadge, 1);
        headerGrid.Children.Add(countdownBadge);

        var closeBtn = new Button
        {
            Content = "✕",
            Foreground = TextMuted,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 13,
            Cursor = Cursors.Hand,
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null,
            ToolTip = "Deny and close"
        };
        closeBtn.Click += (_, _) => ResolveAndClose(FindSafeDenyOptionId(_request));
        Grid.SetColumn(closeBtn, 2);
        headerGrid.Children.Add(closeBtn);

        rootStack.Children.Add(headerGrid);

        // Allow dragging popup by header
        headerGrid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };

        // Scrollable card area so very long commands never push buttons off-screen
        var scrollViewer = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var card = new AiPermissionCard(request, ResolveAndClose)
        {
            Margin = new Thickness(0)
        };
        scrollViewer.Content = card;
        rootStack.Children.Add(scrollViewer);

        var hintText = new TextBlock
        {
            Text = "Voice mode request — auto-denies when timer expires.",
            Foreground = TextMuted,
            FontSize = 10.5,
            Margin = new Thickness(2, 8, 0, 0),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        rootStack.Children.Add(hintText);

        outerBorder.Child = rootStack;
        Content = outerBorder;

        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _countdownTimer.Tick += OnCountdownTick;

        Loaded += (_, _) =>
        {
            PositionBottomRight();
            _countdownTimer.Start();
            try
            {
                Activate();
                Focus();
            }
            catch { }
        };

        SizeChanged += (_, _) => PositionBottomRight();

        Closing += (_, _) =>
        {
            _countdownTimer.Stop();
            if (!_resolved)
            {
                _resolved = true;
                _onResolved(FindSafeDenyOptionId(_request));
            }
        };
    }

    public void DismissWithoutDecision()
    {
        _countdownTimer.Stop();
        _resolved = true;
        try { Close(); } catch { }
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (_resolved)
        {
            _countdownTimer.Stop();
            return;
        }

        _remainingSeconds--;
        if (_remainingSeconds <= 0)
        {
            _countdownTimer.Stop();
            ResolveAndClose(FindSafeDenyOptionId(_request));
            return;
        }

        _countdownText.Text = $"{_remainingSeconds}s";
    }

    private void ResolveAndClose(string optionId)
    {
        if (_resolved) return;
        _resolved = true;
        _countdownTimer.Stop();
        _onResolved(optionId);
        try { Close(); } catch { }
    }

    private void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        double h = ActualHeight > 0 ? ActualHeight : 220;
        Left = Math.Max(area.Left + 8, area.Right - Width - 16);
        Top = Math.Max(area.Top + 8, area.Bottom - h - 16);
    }

    /// <summary>
    /// Selects an explicitly advertised rejection/deny option ID when auto-denying on close/timeout.
    /// Returns an empty string if no explicit rejection option exists (never selects an allow option).
    /// </summary>
    public static string FindSafeDenyOptionId(AcpPermissionRequest request)
    {
        if (request.Options == null || request.Options.Count == 0)
            return string.Empty;

        foreach (var opt in request.Options)
        {
            if (IsExplicitRejectionOption(opt))
                return opt.OptionId;
        }

        return string.Empty;
    }

    private static bool IsExplicitRejectionOption(AcpPermissionOption opt)
    {
        if (!string.IsNullOrEmpty(opt.Kind))
        {
            string kind = opt.Kind.ToLowerInvariant();
            if (kind.Contains("reject") || kind.Contains("deny") || kind.Contains("cancel") || kind.Contains("disallow"))
                return true;
        }

        if (!string.IsNullOrEmpty(opt.OptionId))
        {
            string id = opt.OptionId.ToLowerInvariant();
            if (id.Contains("reject") || id.Contains("deny") || id.Contains("cancel") || id.Contains("disallow"))
                return true;
        }

        if (!string.IsNullOrEmpty(opt.Name))
        {
            string name = opt.Name.ToLowerInvariant();
            if (name.Contains("deny") || name.Contains("reject") || name.Contains("cancel") || name.Contains("disallow"))
                return true;
        }

        return false;
    }
}
