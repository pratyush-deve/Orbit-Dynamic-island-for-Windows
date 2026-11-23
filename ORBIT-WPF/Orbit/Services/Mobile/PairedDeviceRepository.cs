using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IPairedDeviceRepository
{
    IReadOnlyList<MobileDevice> GetPairedDevices();
    MobileDevice? GetDevice(string deviceId);
    void SaveDevice(MobileDevice device);
    void RemoveDevice(string deviceId);
    void UpdateDeviceStatus(string deviceId, bool isOnline, string statusText);
}

public sealed class PairedDeviceRepository : IPairedDeviceRepository
{
    private const string LogCategory = "PAIRED_DEVICES";
    private readonly List<MobileDevice> _devices = new();
    private readonly object _lock = new();
    private readonly string _storagePath;

    public PairedDeviceRepository()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var orbitDir = Path.Combine(appData, "ORBIT");
        Directory.CreateDirectory(orbitDir);
        _storagePath = Path.Combine(orbitDir, "paired_devices.json");

        LoadFromDisk();
    }

    public IReadOnlyList<MobileDevice> GetPairedDevices()
    {
        lock (_lock)
        {
            return _devices.ToList();
        }
    }

    public MobileDevice? GetDevice(string deviceId)
    {
        lock (_lock)
        {
            return _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void SaveDevice(MobileDevice device)
    {
        lock (_lock)
        {
            var existing = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.DeviceName = device.DeviceName;
                existing.DeviceModel = device.DeviceModel;
                existing.OsVersion = device.OsVersion;
                existing.AppVersion = device.AppVersion;
                existing.IsOnline = device.IsOnline;
                existing.LastConnected = device.LastConnected;
                existing.LastKnownStatus = device.LastKnownStatus;
                existing.IpAddress = device.IpAddress;
            }
            else
            {
                _devices.Add(device);
            }
            PersistToDisk();
        }
    }

    public void RemoveDevice(string deviceId)
    {
        lock (_lock)
        {
            _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            PersistToDisk();
        }
    }

    public void UpdateDeviceStatus(string deviceId, bool isOnline, string statusText)
    {
        lock (_lock)
        {
            var device = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (device != null)
            {
                device.IsOnline = isOnline;
                device.LastKnownStatus = statusText;
                if (isOnline)
                {
                    device.LastConnected = DateTime.UtcNow;
                }
                PersistToDisk();
            }
        }
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_storagePath))
                {
                    var json = File.ReadAllText(_storagePath);
                    var loaded = JsonSerializer.Deserialize<List<MobileDevice>>(json);
                    if (loaded != null && loaded.Count > 0)
                    {
                        _devices.Clear();
                        // Filter out any legacy dummy mock device entries
                        var cleanList = loaded.Where(d => d.DeviceId != "pixel-8-pratyush").ToList();
                        _devices.AddRange(cleanList);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to load paired devices from disk: {ex.Message}");
            }

            _devices.Clear();
        }
    }

    private void PersistToDisk()
    {
        try
        {
            var json = JsonSerializer.Serialize(_devices, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_storagePath, json);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to persist paired devices to disk: {ex.Message}");
        }
    }
}
