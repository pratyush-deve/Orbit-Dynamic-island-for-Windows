using System;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IMobileDeviceInfoService
{
    MobileTelemetry CurrentTelemetry { get; }
    bool IsTelemetryStale { get; }
    event Action<MobileTelemetry>? TelemetryUpdated;
    void UpdateTelemetry(MobileTelemetry telemetry);
    void InvalidateTelemetry();

    /// <summary>
    /// Discards all cached telemetry (including historical values) when a device is forgotten.
    /// </summary>
    void ResetTelemetry();
}

public sealed class MobileDeviceInfoService : IMobileDeviceInfoService
{
    private const string LogCategory = "MOBILE_DEV_INFO";
    private readonly object _lock = new();

    private MobileTelemetry _currentTelemetry = new()
    {
        BatteryPercent = 0,
        IsCharging = false,
        BatteryStatusText = "Unavailable",
        WifiConnected = false,
        WifiSsid = null,
        WifiFrequency = null,
        BluetoothEnabled = false,
        BluetoothConnected = false,
        BluetoothStatusText = "Unavailable",
        UpdatedAt = DateTime.UtcNow,
        IsStale = true,
        LastReportedAt = null
    };

    public MobileTelemetry CurrentTelemetry
    {
        get
        {
            lock (_lock)
            {
                return _currentTelemetry;
            }
        }
    }

    public bool IsTelemetryStale
    {
        get
        {
            lock (_lock)
            {
                return _currentTelemetry.IsStale;
            }
        }
    }

    public event Action<MobileTelemetry>? TelemetryUpdated;

    public void UpdateTelemetry(MobileTelemetry telemetry)
    {
        if (telemetry == null) throw new ArgumentNullException(nameof(telemetry));

        lock (_lock)
        {
            telemetry.IsStale = false;
            telemetry.LastReportedAt = DateTime.UtcNow;
            telemetry.UpdatedAt = DateTime.UtcNow;
            _currentTelemetry = telemetry;
            OrbitLogger.Info(LogCategory, $"Fresh telemetry recorded: Batt={telemetry.BatteryPercent}%, Wi-Fi={(telemetry.WifiConnected ? (telemetry.WifiSsid ?? "Connected") : "Disconnected")}, BT={telemetry.BluetoothStatusText}");
        }

        TelemetryUpdated?.Invoke(_currentTelemetry);
    }

    public void ResetTelemetry()
    {
        lock (_lock)
        {
            _currentTelemetry = new MobileTelemetry
            {
                BatteryPercent = 0,
                IsCharging = false,
                BatteryStatusText = "Unavailable",
                WifiConnected = false,
                BluetoothEnabled = false,
                BluetoothConnected = false,
                BluetoothStatusText = "Unavailable",
                UpdatedAt = DateTime.UtcNow,
                IsStale = true,
                LastReportedAt = null
            };
            OrbitLogger.Info(LogCategory, "Cached mobile telemetry fully reset (device forgotten).");
        }

        TelemetryUpdated?.Invoke(_currentTelemetry);
    }

    public void InvalidateTelemetry()
    {
        lock (_lock)
        {
            _currentTelemetry.IsStale = true;
            _currentTelemetry.IsCharging = false;
            _currentTelemetry.WifiConnected = false;
            _currentTelemetry.BluetoothConnected = false;
            _currentTelemetry.BatteryStatusText = "Offline";
            _currentTelemetry.BluetoothStatusText = "Unavailable";
            _currentTelemetry.UpdatedAt = DateTime.UtcNow;
            OrbitLogger.Info(LogCategory, "Live mobile telemetry invalidated. Cached telemetry marked as stale/historical.");
        }

        TelemetryUpdated?.Invoke(_currentTelemetry);
    }
}
