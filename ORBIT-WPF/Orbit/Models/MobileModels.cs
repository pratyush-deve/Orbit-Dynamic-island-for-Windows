using System;
using System.Text.Json.Serialization;

namespace Orbit.Models;

/// <summary>
/// Status of the QR pairing workflow between Windows and ORBIT Mobile.
/// </summary>
public enum PairingState
{
    WaitingForScan,
    PhoneDetected,
    ApprovalRequired,
    PairingInProgress,
    PairingSuccessful,
    PairingFailed,
    QrExpired
}

/// <summary>
/// Authoritative connection state between Windows and ORBIT Mobile.
/// </summary>
public enum MobileConnectionState
{
    Paired,
    LanReachable,
    Connecting,
    Connected,
    ConnectedRemote,
    Reconnecting,
    TemporarilyUnavailable,
    Disconnected,
    ConnectionError
}

/// <summary>
/// Categories of clipboard items transmitted from ORBIT Mobile.
/// </summary>
public enum MobileClipboardType
{
    Text,
    Url,
    Image
}

/// <summary>
/// Ephemeral QR pairing session payload definition (versioned, temporary only).
/// Uses compact JSON keys to reduce QR module density while preserving all security fields.
/// Does not contain permanent secrets or private keys.
/// </summary>
public sealed class MobilePairingQrPayload
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("s")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("ep")]
    public string Endpoint { get; set; } = string.Empty;

    [JsonPropertyName("n")]
    public string Nonce { get; set; } = string.Empty;

    [JsonPropertyName("fp")]
    public string Fingerprint { get; set; } = string.Empty;

    [JsonPropertyName("exp")]
    public long ExpiresAtUnix { get; set; }
}

/// <summary>
/// Represents an active or pending QR pairing session on the Windows side.
/// </summary>
public sealed class MobilePairingSession
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
    public string Nonce { get; set; } = Guid.NewGuid().ToString("N")[..16];
    public string EndpointUrl { get; set; } = "http://127.0.0.1:8765/api/mobile/pair";
    public string Fingerprint { get; set; } = Guid.NewGuid().ToString("N")[..24];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(2);
    public PairingState State { get; set; } = PairingState.WaitingForScan;

    public bool IsExpired => DateTime.UtcNow >= ExpiresAt;
    public TimeSpan RemainingTime => ExpiresAt > DateTime.UtcNow ? ExpiresAt - DateTime.UtcNow : TimeSpan.Zero;
}

/// <summary>
/// Incoming connection approval request from an Android device after scanning QR.
/// </summary>
public sealed class IncomingPairingRequest
{
    public string RequestId { get; set; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = "Android Phone";
    public string DeviceModel { get; set; } = "Android Device";
    public string IpAddress { get; set; } = "192.168.1.100";
    public string Fingerprint { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Represents a paired Android device.
/// </summary>
public sealed class MobileDevice
{
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = "Android Device";
    public string DeviceModel { get; set; } = "Android";
    public string? Manufacturer { get; set; }
    public string OsVersion { get; set; } = "Android";
    public string AppVersion { get; set; } = "ORBIT Mobile";
    public bool IsOnline { get; set; }
    public DateTime LastConnected { get; set; } = DateTime.UtcNow;
    public string LastKnownStatus { get; set; } = "Disconnected";
    public string? IpAddress { get; set; }
    public int ReceiverPort { get; set; } = 8768;
    public string? AuthToken { get; set; }
    public string? RemoteLinkId { get; set; }
    public string? RemoteFirebaseUid { get; set; }
    public string? RemoteSharedSecret { get; set; }

    public string FriendlySubtitle => $"{OsVersion} \u2022 {AppVersion}";
}

/// <summary>
/// Read-only live telemetry reported by ORBIT Mobile.
/// </summary>
public sealed class MobileTelemetry
{
    public int BatteryPercent { get; set; } = 0;
    public bool IsCharging { get; set; }
    public string BatteryStatusText { get; set; } = "Unavailable";
    public string? BatteryHealth { get; set; }
    public string? BatteryTemperature { get; set; }
    public string? ChargeSource { get; set; }
    public bool WifiConnected { get; set; } = false;
    public string? WifiSsid { get; set; }
    public string? WifiFrequency { get; set; }
    public bool BluetoothEnabled { get; set; } = false;
    public bool BluetoothConnected { get; set; } = false;
    public string? BluetoothStatusText { get; set; } = "Unavailable";
    public double UsedStorageGb { get; set; } = 0;
    public double TotalStorageGb { get; set; } = 0;
    public string? WifiLinkSpeed { get; set; }
    public string? Manufacturer { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Freshness & Session tracking
    public bool IsStale { get; set; } = false;
    public DateTime? LastReportedAt { get; set; }
    public string? SessionId { get; set; }
    public long Epoch { get; set; }

    public MobileTelemetry Clone()
    {
        return new MobileTelemetry
        {
            BatteryPercent = BatteryPercent,
            IsCharging = IsCharging,
            BatteryStatusText = BatteryStatusText,
            BatteryHealth = BatteryHealth,
            BatteryTemperature = BatteryTemperature,
            ChargeSource = ChargeSource,
            WifiConnected = WifiConnected,
            WifiSsid = WifiSsid,
            WifiFrequency = WifiFrequency,
            BluetoothEnabled = BluetoothEnabled,
            BluetoothConnected = BluetoothConnected,
            BluetoothStatusText = BluetoothStatusText,
            UsedStorageGb = UsedStorageGb,
            TotalStorageGb = TotalStorageGb,
            WifiLinkSpeed = WifiLinkSpeed,
            Manufacturer = Manufacturer,
            UpdatedAt = UpdatedAt,
            IsStale = IsStale,
            LastReportedAt = LastReportedAt,
            SessionId = SessionId,
            Epoch = Epoch
        };
    }
}

/// <summary>
/// Represents a clipboard item explicitly transmitted between ORBIT Windows and ORBIT Mobile with stable identity.
/// </summary>
public sealed class MobileClipboardItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public MobileClipboardType Type { get; set; } = MobileClipboardType.Text;
    public string? TextContent { get; set; }
    public string? UrlContent { get; set; }
    public byte[]? ImageData { get; set; }
    public string? ImageFileName { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string DeviceOrigin { get; set; } = "ORBIT Mobile";
    public string ContentHash { get; set; } = string.Empty;
    public string? DeviceId { get; set; }

    public static string ComputeHash(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = System.Text.Encoding.UTF8.GetBytes(text.Trim());
        var hash = sha.ComputeHash(bytes);
        return Convert.ToHexStringLower(hash);
    }

    public string FormattedTime
    {
        get
        {
            var elapsed = DateTime.UtcNow - Timestamp;
            if (elapsed.TotalMinutes < 1) return "Just now";
            if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes} min ago";
            if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours} h ago";
            return Timestamp.ToString("MMM d, HH:mm");
        }
    }

    public string PreviewText => Type switch
    {
        MobileClipboardType.Url => UrlContent ?? TextContent ?? string.Empty,
        MobileClipboardType.Image => ImageFileName ?? "Image item",
        _ => TextContent ?? string.Empty
    };
}
