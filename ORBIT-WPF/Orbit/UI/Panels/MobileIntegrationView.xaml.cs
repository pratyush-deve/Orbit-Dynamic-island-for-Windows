using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.Mobile;
using SystemIo = System.IO;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using Cursors = System.Windows.Input.Cursors;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;
using MessageBoxImage = System.Windows.MessageBoxImage;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Orbit.UI.Panels;

public partial class MobileIntegrationView : UserControl
{
    private const string LogCategory = "MOBILE_VIEW";
    private MobileDeviceViewModel? _viewModel;

    public event Action? BackRequested;

    public MobileIntegrationView()
    {
        InitializeComponent();
    }

    public void Initialize(MobileDeviceViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.PairedDevices.CollectionChanged += (s, e) =>
        {
            if (Dispatcher.CheckAccess())
            {
                UpdatePairedDevicesUI();
            }
            else
            {
                Dispatcher.Invoke(UpdatePairedDevicesUI);
            }
        };
        _viewModel.ClipboardItems.CollectionChanged += (s, e) =>
        {
            if (Dispatcher.CheckAccess())
            {
                UpdateClipboardUI();
            }
            else
            {
                Dispatcher.Invoke(UpdateClipboardUI);
            }
        };
        _viewModel.ReceivedFiles.CollectionChanged += (s, e) =>
        {
            if (Dispatcher.CheckAccess())
            {
                UpdateFileSystemUI();
            }
            else
            {
                Dispatcher.Invoke(UpdateFileSystemUI);
            }
        };

        ApplyViewModelState();
    }

    private void ApplyViewModelState()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(ApplyViewModelState);
            return;
        }

        if (_viewModel == null) return;

        bool showDeviceDashboard = _viewModel.HasActiveDevice && !_viewModel.IsShowingPairNewDeviceView;

        if (showDeviceDashboard)
        {
            HeaderStateA.Visibility = Visibility.Collapsed;
            HeaderStateB.Visibility = Visibility.Visible;
            UnpairedLayoutGrid.Visibility = Visibility.Collapsed;
            ConnectedLayoutGrid.Visibility = Visibility.Visible;
            BtnDisconnectPhone.Visibility = Visibility.Visible;
            BtnOverflowMenu.Visibility = Visibility.Visible;

            var dev = _viewModel.ActiveDevice;
            TxtHeaderDeviceName.Text = dev?.DeviceName ?? "Android Device";
            TxtHeaderAndroidVersion.Text = dev?.OsVersion ?? "Android";
            TxtHeaderAppVersion.Text = dev?.AppVersion ?? "ORBIT Mobile";
            TxtPhoneScreenDeviceName.Text = (dev?.DeviceName ?? "Android\nDevice").Replace(" ", "\n");

            var connState = _viewModel.ConnectionState;
            var t = _viewModel.Telemetry;
            bool isLive = (connState == MobileConnectionState.Connected || connState == MobileConnectionState.ConnectedRemote) && !t.IsStale;

            // Connection state styling
            switch (connState)
            {
                case MobileConnectionState.Connected:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
                    GlowHeaderStatus.Color = Color.FromRgb(0x22, 0xC5, 0x5E);
                    GlowHeaderStatus.Opacity = 0.8;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x2B, 0x1C));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
                    TxtHeaderStatusBadge.Text = "Connected (LAN)";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
                    TxtHeaderLastSeen.Text = "Live";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x2B, 0x1C));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
                    TxtPhoneScreenBadge.Text = "Connected";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));

                    PhoneFrameBorder.Opacity = 1.0;
                    CardFiles.Opacity = 1.0;
                    CardBattery.Opacity = 1.0;
                    CardWifi.Opacity = 1.0;
                    CardBluetooth.Opacity = 1.0;
                    CardStorage.Opacity = 1.0;

                    UpdateDisconnectButtonUI(isConnectAction: false);
                    break;

                case MobileConnectionState.ConnectedRemote:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                    GlowHeaderStatus.Color = Color.FromRgb(0x10, 0xB9, 0x81);
                    GlowHeaderStatus.Opacity = 0.8;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x2B, 0x1C));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
                    TxtHeaderStatusBadge.Text = "Connected (Remote)";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                    TxtHeaderLastSeen.Text = "Firebase Remote";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x2B, 0x1C));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                    TxtPhoneScreenBadge.Text = "Remote";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));

                    PhoneFrameBorder.Opacity = 1.0;
                    CardFiles.Opacity = 1.0;
                    CardBattery.Opacity = 1.0;
                    CardWifi.Opacity = 1.0;
                    CardBluetooth.Opacity = 1.0;
                    CardStorage.Opacity = 1.0;

                    UpdateDisconnectButtonUI(isConnectAction: false);
                    break;

                case MobileConnectionState.Connecting:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    GlowHeaderStatus.Color = Color.FromRgb(0xF5, 0x9E, 0x0B);
                    GlowHeaderStatus.Opacity = 0.6;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x20, 0x0A));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                    TxtHeaderStatusBadge.Text = "Connecting...";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    TxtHeaderLastSeen.Text = "Handshake in progress...";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x20, 0x0A));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    TxtPhoneScreenBadge.Text = "Connecting";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

                    PhoneFrameBorder.Opacity = 0.85;
                    CardFiles.Opacity = 0.65;
                    CardBattery.Opacity = 0.65;
                    CardWifi.Opacity = 0.65;
                    CardBluetooth.Opacity = 0.65;
                    CardStorage.Opacity = 0.65;

                    UpdateDisconnectButtonUI(isConnectAction: true, isPending: true);
                    break;

                case MobileConnectionState.Reconnecting:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    GlowHeaderStatus.Color = Color.FromRgb(0xF5, 0x9E, 0x0B);
                    GlowHeaderStatus.Opacity = 0.6;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x20, 0x0A));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                    TxtHeaderStatusBadge.Text = "Reconnecting...";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    TxtHeaderLastSeen.Text = "Attempting reconnection...";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x20, 0x0A));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    TxtPhoneScreenBadge.Text = "Reconnecting";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

                    PhoneFrameBorder.Opacity = 0.85;
                    CardFiles.Opacity = 0.65;
                    CardBattery.Opacity = 0.65;
                    CardWifi.Opacity = 0.65;
                    CardBluetooth.Opacity = 0.65;
                    CardStorage.Opacity = 0.65;

                    UpdateDisconnectButtonUI(isConnectAction: true, isPending: true);
                    break;

                case MobileConnectionState.LanReachable:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
                    GlowHeaderStatus.Color = Color.FromRgb(0x3B, 0x82, 0xF6);
                    GlowHeaderStatus.Opacity = 0.6;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x21, 0x36));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
                    TxtHeaderStatusBadge.Text = "LAN Reachable";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
                    TxtHeaderLastSeen.Text = "LAN Reachable";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x21, 0x36));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
                    TxtPhoneScreenBadge.Text = "Reachable";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));

                    PhoneFrameBorder.Opacity = 0.9;
                    CardFiles.Opacity = 0.75;
                    CardBattery.Opacity = 0.75;
                    CardWifi.Opacity = 0.75;
                    CardBluetooth.Opacity = 0.75;
                    CardStorage.Opacity = 0.75;

                    UpdateDisconnectButtonUI(isConnectAction: true);
                    break;

                case MobileConnectionState.TemporarilyUnavailable:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    GlowHeaderStatus.Color = Color.FromRgb(0xF5, 0x9E, 0x0B);
                    GlowHeaderStatus.Opacity = 0.6;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x20, 0x0A));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                    TxtHeaderStatusBadge.Text = "Temporarily Unavailable";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    TxtHeaderLastSeen.Text = dev != null ? $"Last seen {GetTimeAgo(dev.LastConnected)}" : "Waiting for heartbeat...";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x20, 0x0A));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    TxtPhoneScreenBadge.Text = "Unavailable";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

                    PhoneFrameBorder.Opacity = 0.85;
                    CardFiles.Opacity = 0.65;
                    CardBattery.Opacity = 0.65;
                    CardWifi.Opacity = 0.65;
                    CardBluetooth.Opacity = 0.65;
                    CardStorage.Opacity = 0.65;

                    UpdateDisconnectButtonUI(isConnectAction: true);
                    break;

                case MobileConnectionState.ConnectionError:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                    GlowHeaderStatus.Color = Color.FromRgb(0xEF, 0x44, 0x44);
                    GlowHeaderStatus.Opacity = 0.6;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x15, 0x18));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x7F, 0x1D, 0x1D));
                    TxtHeaderStatusBadge.Text = "Connection error";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                    TxtHeaderLastSeen.Text = "Device unreachable";
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x15, 0x18));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x7F, 0x1D, 0x1D));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                    TxtPhoneScreenBadge.Text = "Offline";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));

                    PhoneFrameBorder.Opacity = 0.85;
                    CardFiles.Opacity = 0.65;
                    CardBattery.Opacity = 0.65;
                    CardWifi.Opacity = 0.65;
                    CardBluetooth.Opacity = 0.65;
                    CardStorage.Opacity = 0.65;

                    UpdateDisconnectButtonUI(isConnectAction: true);
                    break;

                case MobileConnectionState.Disconnected:
                case MobileConnectionState.Paired:
                default:
                    DotHeaderStatus.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                    GlowHeaderStatus.Opacity = 0.0;
                    BdrHeaderStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x18, 0x1B, 0x21));
                    BdrHeaderStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x32, 0x3F));
                    TxtHeaderStatusBadge.Text = "Offline";
                    TxtHeaderStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

                    string lastSeen = dev != null ? $"Last seen {GetTimeAgo(dev.LastConnected)}" : "Offline";
                    TxtHeaderLastSeen.Text = lastSeen;
                    TxtHeaderLastSeen.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));

                    BdrPhoneScreenBadge.Background = new SolidColorBrush(Color.FromRgb(0x18, 0x1B, 0x21));
                    BdrPhoneScreenBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x35, 0x42));
                    DotPhoneScreenBadge.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                    TxtPhoneScreenBadge.Text = "Offline";
                    TxtPhoneScreenBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

                    PhoneFrameBorder.Opacity = 0.85;
                    CardFiles.Opacity = 0.65;
                    CardBattery.Opacity = 0.65;
                    CardWifi.Opacity = 0.65;
                    CardBluetooth.Opacity = 0.65;
                    CardStorage.Opacity = 0.65;

                    UpdateDisconnectButtonUI(isConnectAction: true);
                    break;
            }

            // ==========================================
            // TELEMETRY CARDS DISPLAY
            // ==========================================
            string chargingLabel = t.IsCharging
                ? (!string.IsNullOrWhiteSpace(t.ChargeSource) && t.ChargeSource != "None" ? $"Charging ({t.ChargeSource})" : "Charging")
                : (t.BatteryStatusText.Contains("Full", StringComparison.OrdinalIgnoreCase) ? "Full" : "Not charging");

            if (isLive)
            {
                // Live Battery
                TxtBatteryPercent.Text = t.BatteryPercent > 0 ? $"{t.BatteryPercent}%" : "0%";
                TxtBatteryPercent.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
                TxtBatteryChargingState.Text = t.IsCharging ? $"⚡ {chargingLabel}" : "⚡ Not charging";
                TxtBatteryChargingState.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
                IconBatteryPath.Fill = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
                AnimateBatteryBar(t.BatteryPercent, t.IsCharging);

                // Battery detail rows
                TxtBatteryStatusValue.Text = !string.IsNullOrWhiteSpace(t.BatteryStatusText) && t.BatteryStatusText != "Unavailable"
                    ? t.BatteryStatusText
                    : (t.IsCharging ? "Charging" : "Discharging");
                TxtBatteryHealthValue.Text = !string.IsNullOrWhiteSpace(t.BatteryHealth) ? t.BatteryHealth : "Good";
                TxtBatteryTempValue.Text = !string.IsNullOrWhiteSpace(t.BatteryTemperature) ? t.BatteryTemperature : (t.BatteryPercent > 0 ? "32 °C" : "--");

                // Live Wi-Fi
                TxtWifiStatus.Text = t.WifiConnected ? "Connected" : "Disconnected";
                DotWifi.Fill = t.WifiConnected
                    ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
                    : new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                TxtWifiStatus.Foreground = t.WifiConnected
                    ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
                    : new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                IconWifiPath.Fill = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));

                if (t.WifiConnected)
                {
                    TxtWifiSsid.Text = !string.IsNullOrWhiteSpace(t.WifiSsid) ? t.WifiSsid : "Wi-Fi Connected";
                    string freq = !string.IsNullOrWhiteSpace(t.WifiFrequency) ? t.WifiFrequency : "2.4 GHz";
                    string speed = !string.IsNullOrWhiteSpace(t.WifiLinkSpeed) ? $" • {t.WifiLinkSpeed}" : "";
                    TxtWifiFrequency.Text = $"{freq}{speed}";
                }
                else
                {
                    TxtWifiSsid.Text = "Not connected";
                    TxtWifiFrequency.Text = "No network";
                }

                // Live Bluetooth
                TxtBluetoothStatus.Text = t.BluetoothConnected ? "Connected" : (t.BluetoothEnabled ? "Enabled" : "Disabled");
                TxtBluetoothStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
                TxtBluetoothSubtitle.Text = "Local state";
                IconBluetoothPath.Fill = new SolidColorBrush(Color.FromRgb(0xC0, 0x84, 0xFC));

                // Live Storage
                if (t.TotalStorageGb > 0)
                {
                    TxtStorageValues.Text = $"{t.UsedStorageGb:F1} GB / {t.TotalStorageGb:F1} GB";
                    TxtStorageValues.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
                    PbStorage.Value = Math.Clamp((t.UsedStorageGb / t.TotalStorageGb) * 100.0, 0, 100);
                    PbStorage.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                }
                else
                {
                    TxtStorageValues.Text = "Unavailable";
                    TxtStorageValues.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                    PbStorage.Value = 0;
                }
                IconStoragePath.Fill = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            }
            else
            {
                // Stale / Offline Battery Card: explicitly labelled as historical
                TxtBatteryPercent.Text = "Offline";
                TxtBatteryPercent.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                TxtBatteryChargingState.Text = t.BatteryPercent > 0 ? $"· Last: {t.BatteryPercent}%" : "· Unavailable";
                TxtBatteryChargingState.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                IconBatteryPath.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                PbBattery.Value = 0;
                PbBattery.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));

                TxtBatteryStatusValue.Text = "Offline";
                TxtBatteryHealthValue.Text = "--";
                TxtBatteryTempValue.Text = "--";

                // Stale / Offline Wi-Fi Card: explicitly labelled
                TxtWifiSsid.Text = "Offline / Unavailable";
                TxtWifiFrequency.Text = !string.IsNullOrWhiteSpace(t.WifiSsid) ? $"Last network: {t.WifiSsid}" : "No network";
                TxtWifiStatus.Text = "Offline";
                TxtWifiStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                DotWifi.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                IconWifiPath.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));

                // Stale / Offline Bluetooth Card
                TxtBluetoothStatus.Text = "Offline / Unavailable";
                TxtBluetoothStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                TxtBluetoothSubtitle.Text = !string.IsNullOrWhiteSpace(t.BluetoothStatusText) && t.BluetoothStatusText != "Unavailable"
                    ? $"Last state: {t.BluetoothStatusText}"
                    : "Unavailable";
                IconBluetoothPath.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));

                // Stale / Offline Storage Card
                TxtStorageValues.Text = "Offline / Unavailable";
                TxtStorageValues.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                PbStorage.Value = 0;
                PbStorage.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
                IconStoragePath.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            }
        }
        else
        {
            // Unpaired / Pair a New Device Screen
            HeaderStateA.Visibility = Visibility.Visible;
            HeaderStateB.Visibility = Visibility.Collapsed;
            UnpairedLayoutGrid.Visibility = Visibility.Visible;
            ConnectedLayoutGrid.Visibility = Visibility.Collapsed;
            BtnDisconnectPhone.Visibility = Visibility.Collapsed;
            BtnOverflowMenu.Visibility = Visibility.Collapsed;

            // QR Code image
            if (_viewModel.QrCodeImage != null)
            {
                ImgQrCode.Source = _viewModel.QrCodeImage;
            }

            // Expired overlay
            OverlayQrExpired.Visibility = _viewModel.PairingState == PairingState.QrExpired ? Visibility.Visible : Visibility.Collapsed;

            // Countdown
            TxtExpirationCountdown.Text = _viewModel.QrExpirationString;
            PbExpiration.Value = _viewModel.QrExpirationProgress * 100.0;

            // Incoming approval prompt
            if (_viewModel.PendingRequest != null)
            {
                PopupPairingApproval.Visibility = Visibility.Visible;
                TxtIncomingDevicePrompt.Text = $"A phone identified as '{_viewModel.PendingRequest.DeviceName}' ({_viewModel.PendingRequest.IpAddress}) wants to pair with ORBIT.";
            }
            else
            {
                PopupPairingApproval.Visibility = Visibility.Collapsed;
            }
        }

        UpdateSyncToggleUI();
        UpdatePairedDevicesUI();
        UpdateClipboardUI();
        UpdatePanelModeUI();
        UpdateFileSystemUI();
        UpdateFilesSummaryFooter();
    }

    private void UpdateDisconnectButtonUI(bool isConnectAction, bool isPending = false)
    {
        if (BtnDisconnectPhone.Template?.FindName("TxtDisconnectButton", BtnDisconnectPhone) is TextBlock txtBtn)
        {
            txtBtn.Text = isPending ? "Connecting..." : (isConnectAction ? "Reconnect" : "Disconnect");
        }
        BtnDisconnectPhone.IsEnabled = !isPending;
        BtnDisconnectPhone.ToolTip = isConnectAction ? "Reconnect to this phone" : "Disconnect current phone";
    }

    private void UpdateSyncToggleUI()
    {
        if (_viewModel == null) return;
        bool isLive = _viewModel.ConnectionState == MobileConnectionState.Connected ||
                      _viewModel.ConnectionState == MobileConnectionState.ConnectedRemote;
        bool enabled = _viewModel.IsClipboardSyncEnabled;

        if (isLive)
        {
            TxtSyncState.Text = enabled ? "Sync on" : "Sync off";
            TxtSyncState.Foreground = enabled
                ? new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

            BtnSyncToggle.Background = enabled
                ? new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34))
                : new SolidColorBrush(Color.FromRgb(0x1E, 0x23, 0x2B));
            BtnSyncToggle.BorderBrush = enabled
                ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
                : new SolidColorBrush(Color.FromRgb(0x2E, 0x35, 0x42));
            ToggleKnob.Margin = enabled ? new Thickness(0, 0, 6, 0) : new Thickness(6, 0, 0, 0);

            if (TxtClipboardSubtitle != null)
            {
                TxtClipboardSubtitle.Text = enabled
                    ? "Synced between your phone and PC"
                    : "Sync paused (Local clipboard isolated)";
                TxtClipboardSubtitle.Foreground = enabled
                    ? new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
                    : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            }
        }
        else
        {
            TxtSyncState.Text = "Offline";
            TxtSyncState.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            BtnSyncToggle.Background = new SolidColorBrush(Color.FromRgb(0x18, 0x1B, 0x21));
            BtnSyncToggle.BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2C, 0x36));
            ToggleKnob.Margin = new Thickness(6, 0, 0, 0);

            if (TxtClipboardSubtitle != null)
            {
                TxtClipboardSubtitle.Text = "Offline \u2022 Clipboard history preserved";
                TxtClipboardSubtitle.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            }
        }
    }

    private double _lastBatteryPercent = -1;
    private void AnimateBatteryBar(int targetPercent, bool isCharging)
    {
        if (targetPercent < 0 || targetPercent > 100) return;

        if (Math.Abs(_lastBatteryPercent - targetPercent) > 0.01)
        {
            double from = _lastBatteryPercent >= 0 ? _lastBatteryPercent : PbBattery.Value;
            _lastBatteryPercent = targetPercent;
            var anim = new System.Windows.Media.Animation.DoubleAnimation(from, targetPercent, TimeSpan.FromMilliseconds(450))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            PbBattery.BeginAnimation(System.Windows.Controls.ProgressBar.ValueProperty, anim);
        }

        if (isCharging)
        {
            PbBattery.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)); // Glowing emerald
        }
        else
        {
            PbBattery.Foreground = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)); // Normal green
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(MobileDeviceViewModel.ConnectionState):
                case nameof(MobileDeviceViewModel.IsConnected):
                case nameof(MobileDeviceViewModel.ActiveDevice):
                case nameof(MobileDeviceViewModel.Telemetry):
                case nameof(MobileDeviceViewModel.IsShowingPairNewDeviceView):
                case nameof(MobileDeviceViewModel.PairingState):
                case nameof(MobileDeviceViewModel.PendingRequest):
                case nameof(MobileDeviceViewModel.IsClipboardExpanded):
                case nameof(MobileDeviceViewModel.IsClipboardSyncEnabled):
                case nameof(MobileDeviceViewModel.IsFileSystemActive):
                    ApplyViewModelState();
                    break;
                case nameof(MobileDeviceViewModel.FilesCount):
                case nameof(MobileDeviceViewModel.FilesTotalSizeFormatted):
                    UpdateFilesSummaryFooter();
                    break;
                case nameof(MobileDeviceViewModel.QrCodeImage):
                    if (_viewModel?.QrCodeImage != null)
                    {
                        ImgQrCode.Source = _viewModel.QrCodeImage;
                    }
                    break;
                case nameof(MobileDeviceViewModel.QrExpirationString):
                    if (_viewModel != null)
                    {
                        TxtExpirationCountdown.Text = _viewModel.QrExpirationString;
                        PbExpiration.Value = _viewModel.QrExpirationProgress * 100.0;
                    }
                    break;
                case nameof(MobileDeviceViewModel.CopyFeedbackMessage):
                    if (_viewModel != null)
                    {
                        TxtClipboardToast.Text = _viewModel.CopyFeedbackMessage;
                    }
                    break;
            }
        });
    }

    private void UpdatePairedDevicesUI()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(UpdatePairedDevicesUI);
            return;
        }

        PairedDevicesListPanel.Children.Clear();
        if (_viewModel == null) return;

        if (_viewModel.PairedDevices.Count == 0)
        {
            var emptyBorder = new Border
            {
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#13161A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1F242C")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 28, 12, 28),
                Margin = new Thickness(0, 8, 0, 0)
            };

            var emptyStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var titleText = new TextBlock
            {
                Text = "No previously paired devices",
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFFFF")),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            emptyStack.Children.Add(titleText);

            var descText = new TextBlock
            {
                Text = "Scan the QR code to pair your phone.",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 9,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            };
            emptyStack.Children.Add(descText);

            emptyBorder.Child = emptyStack;
            PairedDevicesListPanel.Children.Add(emptyBorder);
            return;
        }

        foreach (var device in _viewModel.PairedDevices)
        {
            var card = CreateDeviceCard(device);
            PairedDevicesListPanel.Children.Add(card);
        }
    }

    private Border CreateDeviceCard(MobileDevice device)
    {
        var card = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#16191E")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#222730")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var mainGrid = new Grid();
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topGrid = new Grid();
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Squircle Device Icon
        var iconBorder = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1F242C")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B323F")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var phoneVb = new Viewbox { Width = 15, Height = 15 };
        var phoneCanvas = new Canvas { Width = 24, Height = 24 };
        var phonePath = new Path
        {
            Data = Geometry.Parse("M17,1.01 L7,1 C5.9,1 5,1.9 5,3 L5,21 C5,22.1 5.9,23 7,23 L17,23 C18.1,23 19,22.1 19,21 L19,3 C19,1.9 18.1,1.01 17,1.01 Z M17,19 L7,19 L7,5 L17,5 L17,19 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E"))
        };
        phoneCanvas.Children.Add(phonePath);
        phoneVb.Child = phoneCanvas;
        iconBorder.Child = phoneVb;
        Grid.SetColumn(iconBorder, 0);
        topGrid.Children.Add(iconBorder);

        // Name & Status
        var textStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center
        };

        var nameBlock = new TextBlock
        {
            Text = device.DeviceName,
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFFFF"))
        };
        textStack.Children.Add(nameBlock);

        var statusStack = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var statusDot = new Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = device.IsOnline ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E")) : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#64748B")),
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        statusStack.Children.Add(statusDot);

        var statusText = new TextBlock
        {
            Text = $"{device.LastKnownStatus} \u2022 Last connected {GetTimeAgo(device.LastConnected)}",
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 9,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
            VerticalAlignment = VerticalAlignment.Center
        };
        statusStack.Children.Add(statusText);
        textStack.Children.Add(statusStack);

        Grid.SetColumn(textStack, 1);
        topGrid.Children.Add(textStack);

        // Three-dot menu button
        var btnMenu = new Button
        {
            Width = 24,
            Height = 24,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        var menuText = new TextBlock
        {
            Text = "⋮",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        btnMenu.Content = menuText;
        btnMenu.Click += (s, e) =>
        {
            ShowConfirmDialog(
                "Forget Device",
                $"Are you sure you want to forget \"{device.DeviceName}\"? This pairing record and authentication key will be deleted from your PC.",
                "Forget",
                icon: "🗑",
                isDestructive: true,
                onConfirm: () => _viewModel?.ForgetDevice(device.DeviceId));
        };

        Grid.SetColumn(btnMenu, 2);
        topGrid.Children.Add(btnMenu);

        Grid.SetRow(topGrid, 0);
        mainGrid.Children.Add(topGrid);

        // Row 1: Actions (Connect / Reconnect)
        var actionGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var btnConnect = new Button
        {
            Height = 26,
            Padding = new Thickness(12, 0, 12, 0),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var connectBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22C55E")),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 3, 12, 3)
        };
        var connectText = new TextBlock
        {
            Text = "Connect",
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White
        };
        connectBorder.Child = connectText;
        btnConnect.Content = connectBorder;
        btnConnect.Template = new ControlTemplate(typeof(Button))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
        };
        btnConnect.Click += async (s, e) =>
        {
            if (_viewModel != null)
            {
                _viewModel.SelectDevice(device.DeviceId);
                await _viewModel.ReconnectDeviceAsync(device.DeviceId);
            }
        };

        Grid.SetColumn(btnConnect, 1);
        actionGrid.Children.Add(btnConnect);

        Grid.SetRow(actionGrid, 1);
        mainGrid.Children.Add(actionGrid);

        card.Child = mainGrid;
        card.Cursor = Cursors.Hand;
        card.MouseLeftButtonUp += (s, e) =>
        {
            if (e.OriginalSource is not Button && _viewModel != null)
            {
                _viewModel.SelectDevice(device.DeviceId);
            }
        };
        return card;
    }

    private static string GetTimeAgo(DateTime dt)
    {
        var span = DateTime.UtcNow - dt;
        if (span.TotalMinutes < 1) return "Just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        return $"{(int)span.TotalDays}d ago";
    }

    private void UpdateClipboardUI()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(UpdateClipboardUI);
            return;
        }

        ClipboardPreviewStack.Children.Clear();
        if (_viewModel == null) return;

        if (_viewModel.ClipboardItems.Count == 0)
        {
            var emptyRow = new Border
            {
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#270F24")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4A153D")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 20, 12, 20),
                Margin = new Thickness(0, 4, 0, 4)
            };
            var emptyText = new TextBlock
            {
                Text = "No clipboard items yet.\nCopy text on your phone or PC to synchronize automatically.",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 10,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = System.Windows.TextAlignment.Center
            };
            emptyRow.Child = emptyText;
            ClipboardPreviewStack.Children.Add(emptyRow);
            return;
        }

        foreach (var item in _viewModel.ClipboardItems)
        {
            ClipboardPreviewStack.Children.Add(CreateClipboardItemRow(item, isCompact: true));
        }
    }

    private static string DetectContentType(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "text";
        string trimmed = text.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            return "url";
        }
        if (trimmed.Contains("import ") || trimmed.Contains("class ") || trimmed.Contains("function ") ||
            trimmed.Contains("public ") || trimmed.Contains("private ") || trimmed.Contains("const ") ||
            trimmed.Contains("let ") || trimmed.Contains("var ") || trimmed.Contains("def ") ||
            trimmed.Contains("val ") || (trimmed.Contains("{") && trimmed.Contains("}")) ||
            trimmed.Contains("<?php") || trimmed.Contains("<html") || trimmed.Contains("/>"))
        {
            return "code";
        }
        return "text";
    }

    private void OnFilesCardClicked(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel == null) return;
        _viewModel.IsFileSystemActive = !_viewModel.IsFileSystemActive;
        UpdatePanelModeUI();
    }

    private void UpdatePanelModeUI()
    {
        if (_viewModel == null) return;

        bool isFs = _viewModel.IsFileSystemActive;
        if (isFs)
        {
            CardFiles.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8"));
            CardFiles.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0F2247"));
            CardClipboard.Visibility = Visibility.Collapsed;
            CardFileSystem.Visibility = Visibility.Visible;
            UpdateFileSystemUI();
            UpdateFilesSummaryFooter();
        }
        else
        {
            CardFiles.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1D4ED8"));
            CardFiles.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0B1526"));
            CardFileSystem.Visibility = Visibility.Collapsed;
            CardClipboard.Visibility = Visibility.Visible;
        }
    }

    private void UpdateFileSystemUI()
    {
        if (FileSystemPreviewStack == null || _viewModel == null) return;

        FileSystemPreviewStack.Children.Clear();

        var files = _viewModel.ReceivedFiles.ToList();
        if (files.Count == 0)
        {
            var emptyPanel = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 30, 0, 0)
            };

            var cloudIcon = new Viewbox { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
            var canvas = new Canvas { Width = 24, Height = 24 };
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M19.35,10.04 C18.67,6.59 15.64,4 12,4 C9.11,4 6.6,5.64 5.35,8.04 C2.34,8.36 0,10.91 0,14 C0,17.31 2.69,20 6,20 H19 C21.76,20 24,17.76 24,15 C24,12.36 21.95,10.22 19.35,10.04 Z"),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8")),
                Opacity = 0.5
            };
            canvas.Children.Add(path);
            cloudIcon.Child = canvas;

            var emptyTitle = new TextBlock
            {
                Text = "No files received yet",
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var emptySub = new TextBlock
            {
                Text = "Files sent from ORBIT Mobile will appear here automatically.",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 10,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };

            emptyPanel.Children.Add(cloudIcon);
            emptyPanel.Children.Add(emptyTitle);
            emptyPanel.Children.Add(emptySub);
            FileSystemPreviewStack.Children.Add(emptyPanel);
            return;
        }

        foreach (var file in files)
        {
            var row = CreateFileSystemItemRow(file);
            FileSystemPreviewStack.Children.Add(row);
        }
    }

    private Border CreateFileSystemItemRow(ReceivedFileItem file)
    {
        var rowBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#101827")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };

        if (file.IsImage)
        {
            rowBorder.Cursor = Cursors.Hand;
            rowBorder.ToolTip = "Click to preview image";
            rowBorder.MouseLeftButtonUp += (s, e) =>
            {
                OpenImagePreview(file);
            };
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Column 0: Icon Badge
        var iconBorder = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true
        };

        switch (file.FileCategory)
        {
            case "pdf":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DC2626"));
                iconBorder.Child = new TextBlock
                {
                    Text = "PDF",
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                break;

            case "video":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7C3AED"));
                var playVb = new Viewbox { Width = 14, Height = 14 };
                var playCanvas = new Canvas { Width = 24, Height = 24 };
                playCanvas.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M8,5.14 V19.14 L19,12.14 L8,5.14 Z"),
                    Fill = Brushes.White
                });
                playVb.Child = playCanvas;
                iconBorder.Child = playVb;
                break;

            case "audio":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D97706"));
                var audVb = new Viewbox { Width = 14, Height = 14 };
                var audCanvas = new Canvas { Width = 24, Height = 24 };
                audCanvas.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M12,3 V13.55 C11.41,13.21 10.73,13 10,13 C7.79,13 6,14.79 6,17 C6,19.21 7.79,21 10,21 C12.21,21 14,19.21 14,17 V7 H18 V3 H12 Z"),
                    Fill = Brushes.White
                });
                audVb.Child = audCanvas;
                iconBorder.Child = audVb;
                break;

            case "archive":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#059669"));
                var zipVb = new Viewbox { Width = 14, Height = 14 };
                var zipCanvas = new Canvas { Width = 24, Height = 24 };
                zipCanvas.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M14,17 H12 V15 H10 V13 H12 V11 H10 V9 H12 V7 H10 V5 H12 V3 H4 C2.89,3 2,3.89 2,5 V19 C2,20.1 2.89,21 4,21 H14 C15.1,21 16,20.1 16,19 V17 H14 Z M20,3 H16 V5 H18 V7 H16 V9 H18 V11 H16 V13 H18 V15 H16 V17 H18 V19 C18,20.1 18.9,21 20,21 C21.1,21 22,20.1 22,19 V5 C22,3.9 21.1,3 20,3 Z"),
                    Fill = Brushes.White
                });
                zipVb.Child = zipCanvas;
                iconBorder.Child = zipVb;
                break;

            case "image":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B"));
                var thumb = LoadImageThumbnail(file.StoredFilePath, 68, 68);
                if (thumb != null)
                {
                    iconBorder.Child = new Image
                    {
                        Source = thumb,
                        Stretch = Stretch.UniformToFill,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
                else
                {
                    var imgVb = new Viewbox { Width = 16, Height = 16 };
                    var imgCanvas = new Canvas { Width = 24, Height = 24 };
                    imgCanvas.Children.Add(new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse("M21,19 V5 C21,3.9 20.1,3 19,3 H5 C3.9,3 3,3.9 3,5 V19 C3,20.1 3.9,21 5,21 H19 C20.1,21 21,20.1 21,19 Z M8.5,13.5 L11,16.51 L14.5,12 L19,18 H5 L8.5,13.5 Z"),
                        Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8"))
                    });
                    imgVb.Child = imgCanvas;
                    iconBorder.Child = imgVb;
                }
                break;

            case "spreadsheet":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#059669"));
                iconBorder.Child = new TextBlock
                {
                    Text = "XLS",
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                break;

            case "presentation":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EA580C"));
                iconBorder.Child = new TextBlock
                {
                    Text = "PPT",
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                break;

            case "document":
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2563EB"));
                iconBorder.Child = new TextBlock
                {
                    Text = "DOC",
                    FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                break;

            default:
                iconBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E3A8A"));
                var docVb = new Viewbox { Width = 14, Height = 14 };
                var docCanvas = new Canvas { Width = 24, Height = 24 };
                docCanvas.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M14,2 H6 C4.9,2 4.01,2.9 4.01,4 L4,20 C4,21.1 4.89,22 5.99,22 H18 C19.1,22 20,21.1 20,20 V8 L14,2 Z M16,18 H8 V16 H16 V18 Z M16,14 H8 V12 H16 V14 Z M13,9 V3.5 L18.5,9 H13 Z"),
                    Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#93C5FD"))
                });
                docVb.Child = docCanvas;
                iconBorder.Child = docVb;
                break;
        }

        Grid.SetColumn(iconBorder, 0);
        grid.Children.Add(iconBorder);

        // Column 1: Filename & Details
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var txtName = new TextBlock
        {
            Text = file.FileName,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = file.FileName
        };
        var txtSub = new TextBlock
        {
            Text = $"{file.FormattedSize} • {file.ReceivedTimeAgo}",
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 9.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
            Margin = new Thickness(0, 2, 0, 0)
        };
        textStack.Children.Add(txtName);
        textStack.Children.Add(txtSub);

        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // Column 2: Action buttons (Download + Delete)
        var actionStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // Download button
        var btnDownload = new Button
        {
            Width = 28,
            Height = 28,
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand,
            ToolTip = "Save file to disk..."
        };
        var btnDlTemplate = new ControlTemplate(typeof(Button));
        var dlBorderFactory = new FrameworkElementFactory(typeof(Border));
        dlBorderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#181B21")));
        dlBorderFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2A303A")));
        dlBorderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        dlBorderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));

        var dlVbFactory = new FrameworkElementFactory(typeof(Viewbox));
        dlVbFactory.SetValue(Viewbox.WidthProperty, 12.0);
        dlVbFactory.SetValue(Viewbox.HeightProperty, 12.0);

        var dlCanvasFactory = new FrameworkElementFactory(typeof(Canvas));
        dlCanvasFactory.SetValue(Canvas.WidthProperty, 24.0);
        dlCanvasFactory.SetValue(Canvas.HeightProperty, 24.0);

        var dlPathFactory = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        dlPathFactory.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M19,9 H15 V3 H9 V9 H5 L12,16 L19,9 Z M5,18 V20 H19 V18 H5 Z"));
        dlPathFactory.SetValue(System.Windows.Shapes.Path.FillProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#60A5FA")));

        dlCanvasFactory.AppendChild(dlPathFactory);
        dlVbFactory.AppendChild(dlCanvasFactory);
        dlBorderFactory.AppendChild(dlVbFactory);
        btnDlTemplate.VisualTree = dlBorderFactory;
        btnDownload.Template = btnDlTemplate;

        btnDownload.Click += (s, e) =>
        {
            e.Handled = true;
            try
            {
                var saveDlg = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = file.FileName,
                    Filter = "All files (*.*)|*.*",
                    Title = "Save Transferred File"
                };
                if (saveDlg.ShowDialog() == true)
                {
                    SystemIo.File.Copy(file.StoredFilePath, saveDlg.FileName, overwrite: true);
                    ShowFileSystemToast($"Saved {SystemIo.Path.GetFileName(saveDlg.FileName)}");
                }
            }
            catch (Exception ex)
            {
                ShowFileSystemToast($"Save failed: {ex.Message}");
            }
        };

        // Delete button
        var btnDelete = new Button
        {
            Width = 28,
            Height = 28,
            Cursor = Cursors.Hand,
            ToolTip = "Delete from temporary storage"
        };
        var btnDelTemplate = new ControlTemplate(typeof(Button));
        var delBorderFactory = new FrameworkElementFactory(typeof(Border));
        delBorderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#181B21")));
        delBorderFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2A303A")));
        delBorderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        delBorderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));

        var delVbFactory = new FrameworkElementFactory(typeof(Viewbox));
        delVbFactory.SetValue(Viewbox.WidthProperty, 12.0);
        delVbFactory.SetValue(Viewbox.HeightProperty, 12.0);

        var delCanvasFactory = new FrameworkElementFactory(typeof(Canvas));
        delCanvasFactory.SetValue(Canvas.WidthProperty, 24.0);
        delCanvasFactory.SetValue(Canvas.HeightProperty, 24.0);

        var delPathFactory = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        delPathFactory.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M6,19 C6,20.1 6.9,21 8,21 H16 C17.1,21 18,20.1 18,19 V7 H6 V19 Z M19,4 H15.5 L14.5,3 H9.5 L8.5,4 H5 V6 H19 V4 Z"));
        delPathFactory.SetValue(System.Windows.Shapes.Path.FillProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171")));

        delCanvasFactory.AppendChild(delPathFactory);
        delVbFactory.AppendChild(delCanvasFactory);
        delBorderFactory.AppendChild(delVbFactory);
        btnDelTemplate.VisualTree = delBorderFactory;
        btnDelete.Template = btnDelTemplate;

        btnDelete.Click += async (s, e) =>
        {
            e.Handled = true;
            if (_viewModel != null)
            {
                await _viewModel.DeleteReceivedFileAsync(file.Id);
                UpdateFileSystemUI();
                UpdateFilesSummaryFooter();
                ShowFileSystemToast($"Deleted {file.FileName}");
            }
        };

        actionStack.Children.Add(btnDownload);
        actionStack.Children.Add(btnDelete);

        Grid.SetColumn(actionStack, 2);
        grid.Children.Add(actionStack);

        rowBorder.Child = grid;
        return rowBorder;
    }

    private void UpdateFilesSummaryFooter()
    {
        if (TxtFilesSummaryFooter == null || _viewModel == null) return;
        int count = _viewModel.FilesCount;
        string size = _viewModel.FilesTotalSizeFormatted;
        TxtFilesSummaryFooter.Text = $"{count} {(count == 1 ? "file" : "files")} • {size} (Temporary storage)";
    }

    private async void OnClearAllFilesClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        int cleared = await _viewModel.ClearAllReceivedFilesAsync();
        UpdateFileSystemUI();
        UpdateFilesSummaryFooter();
        ShowFileSystemToast($"Cleared {cleared} files");
    }

    private void OnOpenTransfersFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel != null)
            {
                string dir = _viewModel.GetTransfersDirectoryPath();
                if (SystemIo.Directory.Exists(dir))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = dir,
                        UseShellExecute = true
                    });
                }
            }
        }
        catch { }
    }

    private void ShowFileSystemToast(string message)
    {
        if (TxtFileSystemToast == null) return;
        TxtFileSystemToast.Text = message;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (s, e) =>
        {
            timer.Stop();
            if (TxtFileSystemToast != null && TxtFileSystemToast.Text == message)
            {
                TxtFileSystemToast.Text = string.Empty;
            }
        };
        timer.Start();
    }

    #region Image Thumbnail & Dedicated Preview Overlay

    private int _currentPreviewIndex = 0;

    private static BitmapImage? LoadImageThumbnail(string filePath, int decodePixelWidth, int decodePixelHeight)
    {
        try
        {
            if (!SystemIo.File.Exists(filePath)) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.DecodePixelWidth = decodePixelWidth;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void OpenImagePreview(ReceivedFileItem file)
    {
        if (ImagePreviewOverlay == null || !file.IsImage || !SystemIo.File.Exists(file.StoredFilePath)) return;

        var imageFiles = _viewModel?.ReceivedFiles.Where(f => f.IsImage && SystemIo.File.Exists(f.StoredFilePath)).ToList() ?? new List<ReceivedFileItem>();
        _currentPreviewIndex = imageFiles.FindIndex(f => f.Id == file.Id);
        if (_currentPreviewIndex < 0) _currentPreviewIndex = 0;

        DisplayPreviewImage(imageFiles, _currentPreviewIndex);
        ImagePreviewOverlay.Visibility = Visibility.Visible;
    }

    private void DisplayPreviewImage(List<ReceivedFileItem> imageFiles, int index)
    {
        if (imageFiles.Count == 0 || index < 0 || index >= imageFiles.Count)
        {
            if (ImagePreviewOverlay != null) ImagePreviewOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        _currentPreviewIndex = index;
        var file = imageFiles[index];

        if (TxtPreviewFileName != null) TxtPreviewFileName.Text = file.FileName;
        if (TxtPreviewFileSize != null) TxtPreviewFileSize.Text = file.FormattedSize;
        if (TxtPreviewCounter != null) TxtPreviewCounter.Text = $"{index + 1} / {imageFiles.Count}";
        if (BtnPreviewPrevious != null) BtnPreviewPrevious.IsEnabled = index > 0;
        if (BtnPreviewNext != null) BtnPreviewNext.IsEnabled = index < imageFiles.Count - 1;

        try
        {
            // Decode scaled preview image (max 1200px to avoid memory exhaustion)
            var previewBmp = new BitmapImage();
            previewBmp.BeginInit();
            previewBmp.UriSource = new Uri(file.StoredFilePath, UriKind.Absolute);
            previewBmp.DecodePixelWidth = 1200;
            previewBmp.CacheOption = BitmapCacheOption.OnLoad;
            previewBmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            previewBmp.EndInit();
            previewBmp.Freeze();

            if (ImgPreviewViewport != null)
            {
                ImgPreviewViewport.Source = previewBmp;
                ImgPreviewViewport.Visibility = Visibility.Visible;
            }
            if (TxtPreviewDimensions != null) TxtPreviewDimensions.Text = $"{previewBmp.PixelWidth} × {previewBmp.PixelHeight}";
            if (TxtPreviewStatus != null) TxtPreviewStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (ImgPreviewViewport != null)
            {
                ImgPreviewViewport.Source = null;
                ImgPreviewViewport.Visibility = Visibility.Collapsed;
            }
            if (TxtPreviewDimensions != null) TxtPreviewDimensions.Text = "-- × --";
            if (TxtPreviewStatus != null)
            {
                TxtPreviewStatus.Text = $"Preview unavailable: {ex.Message}";
                TxtPreviewStatus.Visibility = Visibility.Visible;
            }
        }
    }

    private void OnCloseImagePreviewClicked(object sender, RoutedEventArgs e)
    {
        if (ImagePreviewOverlay != null) ImagePreviewOverlay.Visibility = Visibility.Collapsed;
        if (ImgPreviewViewport != null) ImgPreviewViewport.Source = null;
    }

    private void OnPreviewPreviousClicked(object sender, RoutedEventArgs e)
    {
        var imageFiles = _viewModel?.ReceivedFiles.Where(f => f.IsImage && SystemIo.File.Exists(f.StoredFilePath)).ToList();
        if (imageFiles != null && _currentPreviewIndex > 0)
        {
            DisplayPreviewImage(imageFiles, _currentPreviewIndex - 1);
        }
    }

    private void OnPreviewNextClicked(object sender, RoutedEventArgs e)
    {
        var imageFiles = _viewModel?.ReceivedFiles.Where(f => f.IsImage && SystemIo.File.Exists(f.StoredFilePath)).ToList();
        if (imageFiles != null && _currentPreviewIndex < imageFiles.Count - 1)
        {
            DisplayPreviewImage(imageFiles, _currentPreviewIndex + 1);
        }
    }

    private void OnPreviewDownloadClicked(object sender, RoutedEventArgs e)
    {
        var imageFiles = _viewModel?.ReceivedFiles.Where(f => f.IsImage && SystemIo.File.Exists(f.StoredFilePath)).ToList();
        if (imageFiles == null || _currentPreviewIndex < 0 || _currentPreviewIndex >= imageFiles.Count) return;

        var file = imageFiles[_currentPreviewIndex];
        try
        {
            var saveDlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = file.FileName,
                Filter = "All files (*.*)|*.*",
                Title = "Save Transferred Image"
            };
            if (saveDlg.ShowDialog() == true)
            {
                SystemIo.File.Copy(file.StoredFilePath, saveDlg.FileName, overwrite: true);
                ShowFileSystemToast($"Saved {SystemIo.Path.GetFileName(saveDlg.FileName)}");
            }
        }
        catch (Exception ex)
        {
            ShowFileSystemToast($"Save failed: {ex.Message}");
        }
    }

    #endregion

    private Border CreateClipboardItemRow(MobileClipboardItem item, bool isCompact)
    {
        var rowBorder = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#270F24")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4A153D")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left Icon Circle (28x28)
        var iconBorder = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3D1639")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#5B1B4E")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        string text = item.PreviewText ?? string.Empty;
        string cType = item.Type == MobileClipboardType.Url ? "url" : DetectContentType(text);

        if (cType == "url")
        {
            var vb = new Viewbox { Width = 12, Height = 12 };
            var canvas = new Canvas { Width = 24, Height = 24 };
            var path = new Path
            {
                Data = Geometry.Parse("M3.9,12 C3.9,10.29 5.29,8.9 7,8.9 L11,8.9 C11.55,8.9 12,8.45 12,7.9 C12,7.35 11.55,6.9 11,6.9 L7,6.9 C4.18,6.9 1.9,9.18 1.9,12 C1.9,14.82 4.18,17.1 7,17.1 L11,17.1 C11.55,17.1 12,16.65 12,16.1 C12,15.55 11.55,15.1 11,15.1 L7,15.1 C5.29,15.1 3.9,13.71 3.9,12 Z M8,13 L16,13 C16.55,13 17,12.55 17,12 C17,11.45 16.55,11 16,11 L8,11 C7.45,11 7,11.45 7,12 C7,12.55 7.45,13 8,13 Z M17,6.9 L13,6.9 C12.45,6.9 12,7.35 12,7.9 C12,8.45 12.45,8.9 13,8.9 L17,8.9 C18.71,8.9 20.1,10.29 20.1,12 C20.1,13.71 18.71,15.1 17,15.1 L13,15.1 C12.45,15.1 12,15.55 12,16.1 C12,16.65 12.45,17.1 13,17.1 L17,17.1 C19.82,17.1 22.1,14.82 22.1,12 C22.1,9.18 19.82,6.9 17,6.9 Z"),
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F472B6"))
            };
            canvas.Children.Add(path);
            vb.Child = canvas;
            iconBorder.Child = vb;
        }
        else if (cType == "code")
        {
            var codeText = new TextBlock
            {
                Text = "</>",
                FontFamily = new FontFamily("Consolas, Segoe UI"),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F472B6")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            iconBorder.Child = codeText;
        }
        else
        {
            var glyphText = new TextBlock
            {
                Text = "T",
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFFFF")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            iconBorder.Child = glyphText;
        }

        Grid.SetColumn(iconBorder, 0);
        grid.Children.Add(iconBorder);

        // Center Content & Origin Meta
        var contentStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleBlock = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F8FAFC")),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        contentStack.Children.Add(titleBlock);

        bool fromPhone = item.DeviceOrigin.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ||
                         item.DeviceOrigin.Contains("Phone", StringComparison.OrdinalIgnoreCase);
        string originIcon = fromPhone ? "📱 " : "💻 ";
        string originLabel = fromPhone ? "From Phone" : "From Windows";

        var metaBlock = new TextBlock
        {
            Text = $"{originIcon}{originLabel} • {item.FormattedTime}",
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 9.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
            Margin = new Thickness(0, 2, 0, 0)
        };
        contentStack.Children.Add(metaBlock);

        Grid.SetColumn(contentStack, 1);
        grid.Children.Add(contentStack);

        // Right Copy Button
        var btnCopy = new Button
        {
            Width = 26,
            Height = 26,
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#270F24")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4A153D")),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = "Copy to clipboard"
        };
        var copyVb = new Viewbox { Width = 11, Height = 11 };
        var copyCanvas = new Canvas { Width = 24, Height = 24 };
        var copyPath = new Path
        {
            Data = Geometry.Parse("M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z"),
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F472B6"))
        };
        copyCanvas.Children.Add(copyPath);
        copyVb.Child = copyCanvas;
        btnCopy.Content = copyVb;

        btnCopy.Click += (s, e) =>
        {
            e.Handled = true;
            _viewModel?.CopyItem(item);
        };

        Grid.SetColumn(btnCopy, 2);
        grid.Children.Add(btnCopy);

        rowBorder.Child = grid;

        // Hover effect
        rowBorder.MouseEnter += (s, e) =>
        {
            rowBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#381534"));
            rowBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6B2058"));
        };
        rowBorder.MouseLeave += (s, e) =>
        {
            rowBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#270F24"));
            rowBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4A153D"));
        };

        // Click row opens full detail view
        rowBorder.MouseLeftButtonUp += (s, e) =>
        {
            ShowClipboardDetail(item);
        };

        return rowBorder;
    }

    private MobileClipboardItem? _currentDetailItem;
    private void ShowClipboardDetail(MobileClipboardItem item)
    {
        _currentDetailItem = item;
        TxtDetailContent.Text = item.PreviewText ?? string.Empty;
        bool fromPhone = item.DeviceOrigin.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ||
                         item.DeviceOrigin.Contains("Phone", StringComparison.OrdinalIgnoreCase);
        TxtDetailMeta.Text = $"{(fromPhone ? "📱 From Phone" : "💻 From Windows")} • {item.FormattedTime}";
        PopupClipboardDetail.Visibility = Visibility.Visible;
    }

    private void OnCloseClipboardDetailClicked(object sender, RoutedEventArgs e)
    {
        PopupClipboardDetail.Visibility = Visibility.Collapsed;
        _currentDetailItem = null;
    }

    private void OnCopyDetailClicked(object sender, RoutedEventArgs e)
    {
        if (_currentDetailItem != null)
        {
            _viewModel?.CopyItem(_currentDetailItem);
            PopupClipboardDetail.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSyncToggleClicked(object sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleClipboardSync();
        UpdateSyncToggleUI();
    }

    // ==========================================
    // MATERIAL 3 DIALOG & OVERFLOW MENU LOGIC
    // ==========================================

    private Action? _pendingConfirmAction;

    private void ShowConfirmDialog(
        string headline,
        string message,
        string confirmButtonLabel,
        string icon = "⚠️",
        bool isDestructive = true,
        Action? onConfirm = null)
    {
        _pendingConfirmAction = onConfirm;
        TxtConfirmHeadline.Text = headline;
        TxtConfirmMessage.Text = message;
        TxtConfirmButtonLabel.Text = confirmButtonLabel;
        TxtConfirmIcon.Text = icon;

        if (isDestructive)
        {
            BdrConfirmIcon.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x15, 0x18));
            BdrConfirmAction.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
        }
        else
        {
            BdrConfirmIcon.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x2E, 0x1E));
            BdrConfirmAction.Background = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
        }

        PopupConfirmDialog.Visibility = Visibility.Visible;
    }

    private void OnCancelConfirmDialogClicked(object sender, MouseButtonEventArgs e)
    {
        PopupConfirmDialog.Visibility = Visibility.Collapsed;
        _pendingConfirmAction = null;
    }

    private void OnExecuteConfirmActionClicked(object sender, MouseButtonEventArgs e)
    {
        PopupConfirmDialog.Visibility = Visibility.Collapsed;
        var action = _pendingConfirmAction;
        _pendingConfirmAction = null;
        action?.Invoke();
    }

    private void OnOverflowMenuClicked(object sender, RoutedEventArgs e)
    {
        if (PopupOverflowMenu.Visibility == Visibility.Visible)
        {
            PopupOverflowMenu.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (_viewModel != null)
            {
                TxtMenuToggleSync.Text = _viewModel.IsClipboardSyncEnabled
                    ? "Pause Clipboard Sync"
                    : "Enable Clipboard Sync";
            }
            PopupOverflowMenu.Visibility = Visibility.Visible;
        }
    }

    private void OnCloseOverflowMenuClicked(object sender, MouseButtonEventArgs e)
    {
        PopupOverflowMenu.Visibility = Visibility.Collapsed;
    }

    private async void OnMenuRefreshConnectionClicked(object sender, MouseButtonEventArgs e)
    {
        PopupOverflowMenu.Visibility = Visibility.Collapsed;
        if (_viewModel?.ActiveDevice != null)
        {
            await _viewModel.ReconnectDeviceAsync(_viewModel.ActiveDevice.DeviceId);
        }
    }

    private void OnMenuDeviceInfoClicked(object sender, MouseButtonEventArgs e)
    {
        PopupOverflowMenu.Visibility = Visibility.Collapsed;
        OnDeviceInfoClicked(sender, e);
    }

    private void OnMenuToggleSyncClicked(object sender, MouseButtonEventArgs e)
    {
        PopupOverflowMenu.Visibility = Visibility.Collapsed;
        OnSyncToggleClicked(sender, e);
    }

    private void OnMenuClearHistoryClicked(object sender, MouseButtonEventArgs e)
    {
        PopupOverflowMenu.Visibility = Visibility.Collapsed;
        OnClearClipboardHistoryClicked(sender, e);
    }

    private void OnMenuForgetDeviceClicked(object sender, MouseButtonEventArgs e)
    {
        PopupOverflowMenu.Visibility = Visibility.Collapsed;
        if (_viewModel?.ActiveDevice != null)
        {
            string devName = _viewModel.ActiveDevice.DeviceName;
            string devId = _viewModel.ActiveDevice.DeviceId;
            ShowConfirmDialog(
                "Forget Device",
                $"Are you sure you want to forget \"{devName}\"? This pairing record and authentication key will be deleted from your PC.",
                "Forget",
                icon: "🗑",
                isDestructive: true,
                onConfirm: () => _viewModel.ForgetDevice(devId));
        }
    }

    private void OnDeviceInfoClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        var dev = _viewModel.ActiveDevice;
        var t = _viewModel.Telemetry;

        string manufacturer = dev?.Manufacturer ?? t.Manufacturer ?? (dev?.DeviceName.Contains("OPPO", StringComparison.OrdinalIgnoreCase) == true ? "OPPO" : "Android");
        string model = dev?.DeviceModel ?? "Android";
        string osVer = dev?.OsVersion ?? "Android";
        string appVer = dev?.AppVersion ?? "ORBIT Mobile v1.0";
        string storageInfo = t.TotalStorageGb > 0
            ? $"{t.UsedStorageGb:F1} GB / {t.TotalStorageGb:F1} GB"
            : "Unavailable";
        string chargingLabel = t.IsCharging
            ? (!string.IsNullOrWhiteSpace(t.ChargeSource) && t.ChargeSource != "None" ? $"Charging ({t.ChargeSource})" : "Charging")
            : (t.BatteryStatusText.Contains("Full", StringComparison.OrdinalIgnoreCase) ? "Full" : "Not charging");
        string batteryInfo = t.BatteryPercent > 0 ? $"{t.BatteryPercent}% · {chargingLabel}" : "Unavailable";
        string wifiInfo = t.WifiConnected
            ? $"{t.WifiSsid ?? "Connected"} ({t.WifiFrequency ?? "2.4 GHz"}{(!string.IsNullOrWhiteSpace(t.WifiLinkSpeed) ? " • " + t.WifiLinkSpeed : "")})"
            : "Disconnected";

        TxtModalManufacturer.Text = manufacturer;
        TxtModalModel.Text = model;
        TxtModalOsVersion.Text = osVer;
        TxtModalAppVersion.Text = appVer;
        TxtModalStorage.Text = storageInfo;
        TxtModalBattery.Text = batteryInfo;
        TxtModalWifi.Text = wifiInfo;
        TxtModalBluetooth.Text = t.BluetoothConnected ? "Connected" : (t.BluetoothEnabled ? "Enabled" : "Disabled");
        TxtModalIp.Text = dev?.IpAddress ?? "127.0.0.1";

        PopupDeviceInfo.Visibility = Visibility.Visible;
    }

    private void OnCloseDeviceInfoClicked(object sender, RoutedEventArgs e)
    {
        PopupDeviceInfo.Visibility = Visibility.Collapsed;
    }

    private void OnMinimizeClicked(object sender, RoutedEventArgs e)
    {
        var win = Window.GetWindow(this);
        if (win != null) win.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClicked(object sender, RoutedEventArgs e)
    {
        var win = Window.GetWindow(this);
        if (win != null)
        {
            win.WindowState = win.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        BackRequested?.Invoke();
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        if (ImagePreviewOverlay != null && ImagePreviewOverlay.Visibility == Visibility.Visible)
        {
            ImagePreviewOverlay.Visibility = Visibility.Collapsed;
            if (ImgPreviewViewport != null) ImgPreviewViewport.Source = null;
            return;
        }

        if (_viewModel != null && _viewModel.IsFileSystemActive)
        {
            _viewModel.IsFileSystemActive = false;
            UpdatePanelModeUI();
            return;
        }

        if (_viewModel != null && _viewModel.IsShowingPairNewDeviceView && _viewModel.HasActiveDevice)
        {
            _viewModel.ReturnToDeviceDashboard();
            return;
        }
        BackRequested?.Invoke();
    }

    private void OnRegenerateQrClicked(object sender, RoutedEventArgs e)
    {
        _viewModel?.RefreshQr();
    }

    private void OnCancelPairingClicked(object sender, RoutedEventArgs e)
    {
        _viewModel?.CancelPairing();
    }

    private async void OnApprovePairingRequestClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null)
        {
            await _viewModel.ApproveRequestAsync();
            PopupPairingApproval.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnRejectPairingRequestClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null)
        {
            await _viewModel.RejectRequestAsync();
            PopupPairingApproval.Visibility = Visibility.Collapsed;
        }
    }

    private void OnDisconnectPhoneClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.ActiveDevice == null) return;
        string devName = _viewModel.ActiveDevice.DeviceName;

        if (_viewModel.ConnectionState == MobileConnectionState.Connected ||
            _viewModel.ConnectionState == MobileConnectionState.ConnectedRemote)
        {
            ShowConfirmDialog(
                "Disconnect Phone",
                $"Are you sure you want to disconnect from \"{devName}\"?",
                "Disconnect",
                icon: "⚡",
                isDestructive: true,
                onConfirm: () => _ = _viewModel.DisconnectAsync());
        }
        else
        {
            _ = _viewModel.ReconnectDeviceAsync(_viewModel.ActiveDevice.DeviceId);
        }
    }

    private void OnClipboardCardHeaderClicked(object sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleClipboardExpanded();
    }

    private void OnClearClipboardHistoryClicked(object sender, RoutedEventArgs e)
    {
        ShowConfirmDialog(
            "Clear Clipboard History",
            "Clear all synchronized clipboard entries? Both phone and PC local histories will remain isolated.",
            "Clear All",
            icon: "🗑",
            isDestructive: true,
            onConfirm: () => _viewModel?.ClearClipboardHistory());
    }
}
