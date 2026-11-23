namespace Orbit.Services.SystemControls;

public enum SystemControlType
{
    Microphone,
    WiFi,
    Bluetooth,
    SystemVolume,
    Brightness,
    Settings
}

public record SystemControlStatus(
    SystemControlType ControlType,
    bool IsAvailable,
    bool IsEnabled,
    string StatusLabel,
    string? Detail = null);

public record WifiControlDetails(
    bool IsAvailable,
    bool IsEnabled,
    bool IsConnected,
    string? Ssid,
    int? SignalPercentage,
    string? Detail);

public record WifiNetworkItem(
    string Ssid,
    int SignalPercentage,
    string Authentication,
    bool IsConnected);

public record BluetoothDeviceItem(
    string Id,
    string Name,
    bool IsPaired,
    bool IsConnected,
    string? DeviceType);

public record CameraControlStatus(
    bool IsAvailable,
    bool IsEnabled,
    string StatusLabel,
    string? Detail = null);

public record BrightnessControlStatus(
    bool IsAvailable,
    int CurrentPercentage,
    string StatusLabel,
    string? Detail = null);

public interface ISystemControlsService : IDisposable
{
    event Action<SystemControlStatus>? StatusChanged;
    event Action<int, bool>? SystemVolumeChanged; // (percentage, isMuted)
    event Action<int>? BrightnessChanged;        // (percentage)

    Task InitializeAsync();
    SystemControlStatus GetStatus(SystemControlType type);
    Task<bool> ToggleControlAsync(SystemControlType type);
    Task RefreshAllStatesAsync();

    // Dedicated remote control query and mutation operations
    WifiControlDetails GetWifiDetails();
    Task<IReadOnlyList<WifiNetworkItem>> ScanWifiNetworksAsync();
    Task<bool> ConnectWifiNetworkAsync(string ssid);
    Task<bool> DisconnectWifiNetworkAsync();
    Task<bool> SetWifiEnabledAsync(bool enabled);

    Task<IReadOnlyList<BluetoothDeviceItem>> GetBluetoothDevicesAsync();
    Task<bool> ConnectBluetoothDeviceAsync(string deviceId);
    Task<bool> DisconnectBluetoothDeviceAsync(string? deviceId = null);
    Task<bool> SetBluetoothEnabledAsync(bool enabled);

    SystemControlStatus GetMicrophoneStatus();
    bool SetMicrophoneMute(bool mute);

    CameraControlStatus GetCameraStatus();
    bool SetCameraAccess(bool allow);

    int GetSystemVolumePercentage();
    bool SetSystemVolumePercentage(int percentage);
    bool SetSystemVolumeMute(bool mute);

    BrightnessControlStatus GetBrightnessStatus();
    Task<bool> SetBrightnessPercentageAsync(int percentage);
}
