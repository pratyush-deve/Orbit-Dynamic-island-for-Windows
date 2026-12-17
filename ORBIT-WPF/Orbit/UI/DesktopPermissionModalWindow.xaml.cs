using System.Linq;
using System.Windows;
using System.Windows.Media;
using Orbit.Services.DesktopInteraction;

namespace Orbit.UI;

public partial class DesktopPermissionModalWindow : Window
{
    private readonly DesktopPermissionRequest _request;

    public DesktopPermissionDecision? Decision { get; private set; }

    public DesktopPermissionModalWindow(DesktopPermissionRequest request)
    {
        InitializeComponent();
        _request = request;

        // Position in bottom-right corner so it does not obscure the center target window
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 20;
        Top = area.Bottom - 260;

        TargetWindowText.Text = $"Target: {request.TargetWindowTitle}";
        ActionSummaryText.Text = request.SummaryText;
        ReasonText.Text = string.IsNullOrWhiteSpace(request.Sequence.Reason)
            ? "Reason: Requested by Antigravity."
            : $"Reason: {request.Sequence.Reason}";

        var textAction = request.Sequence.Actions.FirstOrDefault(a => !string.IsNullOrEmpty(a.Text));
        if (textAction != null)
        {
            string safePreview = textAction.Text!.Length > 120
                ? textAction.Text[..120] + "..."
                : textAction.Text;
            PreviewText.Text = $"Text preview: \"{safePreview}\"";
            PreviewText.Visibility = Visibility.Visible;
        }

        switch (request.RiskLevel)
        {
            case DesktopActionRiskLevel.High:
                RiskLabel.Text = "HIGH RISK";
                RiskLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
                RiskBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3B, 0x12, 0x16));
                break;
            case DesktopActionRiskLevel.Moderate:
                RiskLabel.Text = "MODERATE";
                RiskLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x84, 0xFC));
                RiskBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x10, 0x65));
                break;
            default:
                RiskLabel.Text = "LOW RISK";
                RiskLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
                RiskBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0D, 0x2E, 0x22));
                break;
        }
    }

    private void OnApproveClick(object sender, RoutedEventArgs e)
    {
        Decision = new DesktopPermissionDecision(_request.RequestId, _request.Sequence.SequenceId, Approved: true);
        Close();
    }

    private void OnRejectClick(object sender, RoutedEventArgs e)
    {
        Decision = new DesktopPermissionDecision(_request.RequestId, _request.Sequence.SequenceId, Approved: false, Reason: "Rejected by user.");
        Close();
    }

    private void OnEmergencyStopClick(object sender, RoutedEventArgs e)
    {
        Decision = new DesktopPermissionDecision(_request.RequestId, _request.Sequence.SequenceId, Approved: false, EmergencyStopRequested: true, Reason: "Emergency stop triggered.");
        Close();
    }
}
