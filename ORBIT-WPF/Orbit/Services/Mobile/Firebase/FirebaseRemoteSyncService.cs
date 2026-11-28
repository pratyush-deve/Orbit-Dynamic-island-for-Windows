using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.SystemControls;
using Orbit.Services.SystemMonitor;

namespace Orbit.Services.Mobile.Firebase;

public interface IFirebaseRemoteSyncService : IDisposable
{
    void Start(string linkId);
    void Stop();
    Task PublishControlsSnapshotNowAsync(CancellationToken ct = default);
    Task<bool> SendClipboardEnvelopeAsync(ClipboardEventEnvelope envelope, CancellationToken ct = default);
}

/// <summary>
/// Handles Phase 2 Firebase remote command execution (HMAC-SHA256 verified + replay protected),
/// command acknowledgements, controls state publishing, and adaptive low-frequency telemetry.
/// </summary>
public sealed class FirebaseRemoteSyncService : IFirebaseRemoteSyncService
{
    private const string LogCategory = "FIREBASE_REMOTE";
    private const int ActiveTelemetryIntervalMs = 4000;
    private const int IdleTelemetryIntervalMs = 20000;
    private const long MaxClockSkewMs = 30_000;

    private readonly IFirebaseAuthService _authService;
    private readonly IFirebasePresenceService _presenceService;
    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly IWindowsDeviceIdentityService? _deviceIdentity;
    private readonly ISystemMonitorService? _systemMonitorService;
    private readonly ISystemControlsService? _systemControlsService;
    private readonly IMobileClipboardService? _clipboardService;
    private readonly IFirebaseFileTransferSyncService? _fileTransferSyncService;
    private readonly IFirebaseAiSyncService? _aiSyncService;

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly HttpClient _sseClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly BoundedReplayCache _replayCache = new(512);
    private readonly PersistentClipboardReplayCache _clipboardReplayCache = new(PersistentClipboardReplayCache.GetDefaultPath(), 512);
    private readonly SemaphoreSlim _commandExecLock = new(1, 1);
    private readonly SemaphoreSlim _clipboardExecLock = new(1, 1);

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private string? _activeLinkId;
    private DateTime _lastControlPublishUtc = DateTime.MinValue;
    private bool _disposed;

    public FirebaseRemoteSyncService(
        IFirebaseAuthService authService,
        IFirebasePresenceService presenceService,
        IPairedDeviceRepository deviceRepository,
        IWindowsDeviceIdentityService? deviceIdentity = null,
        ISystemMonitorService? systemMonitorService = null,
        ISystemControlsService? systemControlsService = null,
        IMobileClipboardService? clipboardService = null,
        IFirebaseFileTransferSyncService? fileTransferSyncService = null,
        IFirebaseAiSyncService? aiSyncService = null)
    {
        _authService = authService;
        _presenceService = presenceService;
        _deviceRepository = deviceRepository;
        _deviceIdentity = deviceIdentity;
        _systemMonitorService = systemMonitorService;
        _systemControlsService = systemControlsService;
        _clipboardService = clipboardService;
        _fileTransferSyncService = fileTransferSyncService;
        _aiSyncService = aiSyncService;

        if (_systemControlsService != null)
        {
            _systemControlsService.StatusChanged += _ => ScheduleDebouncedControlsPublish();
            _systemControlsService.SystemVolumeChanged += (_, _) => ScheduleDebouncedControlsPublish();
            _systemControlsService.BrightnessChanged += _ => ScheduleDebouncedControlsPublish();
        }
    }

    public void Start(string linkId)
    {
        if (string.IsNullOrWhiteSpace(linkId)) return;

        lock (_lock)
        {
            if (_activeLinkId == linkId && _cts != null && !_cts.IsCancellationRequested)
                return;
        }

        Stop();

        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _activeLinkId = linkId;
            _cts = cts;
        }

        OrbitLogger.Info(LogCategory, $"Starting Firebase remote command & telemetry sync for linkId={linkId}.");
        _ = Task.Run(() => TelemetryLoopAsync(linkId, cts.Token), cts.Token);
        _ = Task.Run(() => CommandSseLoopAsync(linkId, cts.Token), cts.Token);
        _ = Task.Run(() => ClipboardSseLoopAsync(linkId, cts.Token), cts.Token);
        _ = Task.Run(() => PublishControlsSnapshotInternalAsync(linkId, cts.Token), cts.Token);
        _fileTransferSyncService?.Start(linkId);
        _aiSyncService?.Start(linkId);
    }

    public void Stop()
    {
        _aiSyncService?.Stop();
        _fileTransferSyncService?.Stop();
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            _activeLinkId = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public Task PublishControlsSnapshotNowAsync(CancellationToken ct = default)
    {
        string? linkId;
        lock (_lock) linkId = _activeLinkId;
        if (string.IsNullOrWhiteSpace(linkId)) return Task.CompletedTask;
        return PublishControlsSnapshotInternalAsync(linkId, ct);
    }

    private void ScheduleDebouncedControlsPublish()
    {
        string? linkId;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            linkId = _activeLinkId;
            cts = _cts;
        }
        if (string.IsNullOrWhiteSpace(linkId) || cts == null || cts.IsCancellationRequested) return;
        if ((DateTime.UtcNow - _lastControlPublishUtc).TotalMilliseconds < 400) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(400, cts.Token);
                await PublishControlsSnapshotInternalAsync(linkId, cts.Token);
            }
            catch { }
        }, cts.Token);
    }

    private async Task TelemetryLoopAsync(string linkId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool peerOnline = _presenceService.PeerPresence?.Online == true;
            try
            {
                if (_systemMonitorService != null)
                {
                    if (peerOnline)
                    {
                        _systemMonitorService.StartMonitoring();
                    }
                    await PublishTelemetrySnapshotAsync(linkId, peerOnline, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Remote telemetry publish error: {ex.Message}");
            }

            int delayMs = peerOnline ? ActiveTelemetryIntervalMs : IdleTelemetryIntervalMs;
            try { await Task.Delay(delayMs, ct); } catch { break; }
        }
    }

    private async Task PublishTelemetrySnapshotAsync(string linkId, bool isActivePeer, CancellationToken ct)
    {
        if (_systemMonitorService == null) return;
        string? uid = await _authService.EnsureAuthenticatedAsync(ct);
        string? idToken = await _authService.GetValidIdTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken)) return;

        var metrics = _systemMonitorService.GetCurrentMetrics();
        string winDeviceId = _deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName;

        var payload = new
        {
            ownerUid = uid,
            deviceStatus = isActivePeer ? "active" : "idle",
            cpu = new
            {
                name = metrics.CpuName,
                utilization = metrics.CpuUsagePercent,
                cores = metrics.CpuCores,
                threads = metrics.CpuThreads,
                temperature = metrics.CpuTemperature
            },
            ram = new
            {
                spec = metrics.RamSpec,
                utilization = metrics.RamUsagePercent,
                usedGb = metrics.RamUsedGb,
                totalGb = metrics.RamTotalGb,
                availableGb = metrics.RamAvailableGb
            },
            wifi = new
            {
                name = metrics.NetworkName,
                downloadSpeedBps = metrics.WifiDownloadSpeedBps,
                uploadSpeedBps = metrics.WifiUploadSpeedBps,
                signalDbm = metrics.WifiSignalDbm,
                latencyMs = metrics.WifiLatencyMs
            },
            gpu = new
            {
                name = metrics.GpuName,
                utilization = metrics.GpuUsagePercent,
                vramMb = metrics.GpuVramMb,
                temperature = metrics.GpuTemperature
            },
            battery = new
            {
                percent = metrics.BatteryPercent,
                isCharging = metrics.IsCharging,
                isOnBattery = metrics.IsOnBattery
            },
            timestampMs = new Dictionary<string, string> { [".sv"] = "timestamp" }
        };

        string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/devices/{winDeviceId}/telemetry.json?auth={Uri.EscapeDataString(idToken)}";
        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        var resp = await _httpClient.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to publish remote telemetry: HTTP {(int)resp.StatusCode}");
        }
    }

    private async Task PublishControlsSnapshotInternalAsync(string linkId, CancellationToken ct)
    {
        if (_systemControlsService == null) return;
        string? uid = await _authService.EnsureAuthenticatedAsync(ct);
        string? idToken = await _authService.GetValidIdTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken)) return;

        _lastControlPublishUtc = DateTime.UtcNow;

        var wifi = _systemControlsService.GetWifiDetails();
        var btStatus = _systemControlsService.GetStatus(SystemControlType.Bluetooth);
        var micStatus = _systemControlsService.GetMicrophoneStatus();
        var camStatus = _systemControlsService.GetCameraStatus();
        int volumePct = _systemControlsService.GetSystemVolumePercentage();
        var volStatus = _systemControlsService.GetStatus(SystemControlType.SystemVolume);
        var brightStatus = _systemControlsService.GetBrightnessStatus();

        var snapshot = new
        {
            ownerUid = uid,
            updatedAtMs = new Dictionary<string, string> { [".sv"] = "timestamp" },
            wifi = new { isAvailable = wifi.IsAvailable, isEnabled = wifi.IsEnabled, isConnected = wifi.IsConnected, ssid = wifi.Ssid, signal = wifi.SignalPercentage, detail = wifi.Detail },
            bluetooth = new { isAvailable = btStatus.IsAvailable, isEnabled = btStatus.IsEnabled, statusLabel = btStatus.StatusLabel, detail = btStatus.Detail },
            microphone = new { isAvailable = micStatus.IsAvailable, isEnabled = micStatus.IsEnabled, isMuted = !micStatus.IsEnabled, statusLabel = micStatus.StatusLabel },
            camera = new { isAvailable = camStatus.IsAvailable, isEnabled = camStatus.IsEnabled, statusLabel = camStatus.StatusLabel, detail = camStatus.Detail },
            volume = new { isAvailable = volStatus.IsAvailable, percentage = volumePct, isMuted = !volStatus.IsEnabled },
            brightness = new { isAvailable = brightStatus.IsAvailable, percentage = brightStatus.CurrentPercentage, statusLabel = brightStatus.StatusLabel, detail = brightStatus.Detail }
        };

        string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/controls.json?auth={Uri.EscapeDataString(idToken)}";
        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(snapshot), Encoding.UTF8, "application/json")
        };
        var resp = await _httpClient.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to publish remote controls snapshot: HTTP {(int)resp.StatusCode}");
        }
    }

    private async Task CommandSseLoopAsync(string linkId, CancellationToken ct)
    {
        int backoffMs = 3000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                string? idToken = await _authService.GetValidIdTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(idToken))
                {
                    await Task.Delay(backoffMs, ct);
                    continue;
                }

                string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/commands.json?auth={Uri.EscapeDataString(idToken)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

                using var resp = await _sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    OrbitLogger.Warn(LogCategory, $"Remote commands SSE rejected: HTTP {(int)resp.StatusCode}");
                    await Task.Delay(backoffMs, ct);
                    backoffMs = Math.Min(backoffMs * 2, 15000);
                    continue;
                }

                backoffMs = 3000;
                OrbitLogger.Info(LogCategory, $"Remote commands SSE listener connected for linkId={linkId}.");

                // Drain any pending commands queued while offline
                await ProcessPendingCommandsAsync(linkId, ct);

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                string? currentEvent = null;
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct);
                    if (line == null) break;

                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        currentEvent = line[6..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        string data = line[5..].Trim();
                        if ((currentEvent == "put" || currentEvent == "patch") && data != "null")
                        {
                            await ProcessPendingCommandsAsync(linkId, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Remote commands SSE interrupted: {ex.Message}. Reconnecting in {backoffMs}ms...");
                try { await Task.Delay(backoffMs, ct); } catch { break; }
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
        }
    }

    private async Task ProcessPendingCommandsAsync(string linkId, CancellationToken ct)
    {
        await _commandExecLock.WaitAsync(ct);
        try
        {
            string? idToken = await _authService.GetValidIdTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(idToken)) return;

            string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/commands.json?auth={Uri.EscapeDataString(idToken)}";
            string json = await _httpClient.GetStringAsync(url, ct);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var pairedDevice = _deviceRepository.GetPairedDevices().FirstOrDefault(d => string.Equals(d.RemoteLinkId, linkId, StringComparison.Ordinal));
            string winDeviceId = _deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string commandId = prop.Name;
                await HandleSingleCommandAsync(linkId, commandId, prop.Value, pairedDevice, winDeviceId, idToken, ct);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error processing pending remote commands: {ex.Message}");
        }
        finally
        {
            _commandExecLock.Release();
        }
    }

    private async Task HandleSingleCommandAsync(
        string linkId,
        string commandId,
        JsonElement cmd,
        MobileDevice? pairedDevice,
        string winDeviceId,
        string idToken,
        CancellationToken ct)
    {
        try
        {
            await UpdateCommandStatusAsync(linkId, commandId, "Delivered", idToken, ct);

            string senderId = cmd.TryGetProperty("senderDeviceId", out var sProp) ? sProp.GetString() ?? "" : "";
            string targetId = cmd.TryGetProperty("targetDeviceId", out var tProp) ? tProp.GetString() ?? "" : "";
            string commandType = cmd.TryGetProperty("commandType", out var ctProp) ? ctProp.GetString() ?? "" : "";
            string payloadJson = cmd.TryGetProperty("payload", out var pProp) ? pProp.GetString() ?? "{}" : "{}";
            long issuedAtMs = cmd.TryGetProperty("issuedAtMs", out var iProp) && iProp.TryGetInt64(out var iVal) ? iVal : 0L;
            long expiresAtMs = cmd.TryGetProperty("expiresAtMs", out var eProp) && eProp.TryGetInt64(out var eVal) ? eVal : 0L;
            string nonce = cmd.TryGetProperty("nonce", out var nProp) ? nProp.GetString() ?? "" : "";
            string signature = cmd.TryGetProperty("signature", out var sigProp) ? sigProp.GetString() ?? "" : "";

            if (pairedDevice == null || string.IsNullOrWhiteSpace(pairedDevice.RemoteSharedSecret))
            {
                await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "No trusted link secret configured.", idToken, ct);
                return;
            }

            if (!string.Equals(senderId, pairedDevice.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Warn(LogCategory, $"Rejected remote command {commandId}: sender mismatch.");
                await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "Unauthorized sender.", idToken, ct);
                return;
            }

            if (!string.Equals(targetId, winDeviceId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(targetId, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Warn(LogCategory, $"Rejected remote command {commandId}: target mismatch.");
                await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "Invalid target device.", idToken, ct);
                return;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (expiresAtMs <= 0 || nowMs > expiresAtMs || issuedAtMs > nowMs + MaxClockSkewMs)
            {
                OrbitLogger.Warn(LogCategory, $"Rejected remote command {commandId}: command expired or invalid timestamp.");
                await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "Command expired.", idToken, ct);
                return;
            }

            string canonical = RemoteCommandCrypto.BuildCanonicalMessage(
                commandId, linkId, senderId, targetId, commandType, issuedAtMs, expiresAtMs, nonce, payloadJson);

            if (!RemoteCommandCrypto.Verify(pairedDevice.RemoteSharedSecret, canonical, signature))
            {
                OrbitLogger.Warn(LogCategory, $"Rejected remote command {commandId}: invalid HMAC signature.");
                await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "Invalid command signature.", idToken, ct);
                return;
            }

            if (!_replayCache.TryRegister(commandId, nonce, expiresAtMs, nowMs))
            {
                OrbitLogger.Warn(LogCategory, $"Rejected remote command {commandId}: replay or duplicate detected.");
                await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "Duplicate or replayed command.", idToken, ct);
                return;
            }

            await UpdateCommandStatusAsync(linkId, commandId, "Validated", idToken, ct);
            await UpdateCommandStatusAsync(linkId, commandId, "Executing", idToken, ct);

            var (ok, err) = commandType.StartsWith("ai.", StringComparison.OrdinalIgnoreCase)
                ? (_aiSyncService != null
                    ? await _aiSyncService.HandleCommandAsync(linkId, commandId, commandType, payloadJson, ct)
                    : (false, "Firebase AI sync service unavailable."))
                : await ExecuteValidatedCommandAsync(commandType, payloadJson);
            string finalStatus = ok ? "Completed" : "Failed";
            OrbitLogger.Info(LogCategory, $"Remote command {commandId} ({commandType}) -> {finalStatus}");

            await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, finalStatus, err, idToken, ct);
            if (ok && !commandType.StartsWith("ai.", StringComparison.OrdinalIgnoreCase))
            {
                await PublishControlsSnapshotInternalAsync(linkId, ct);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Remote command execution error ({commandId}): {ex.Message}");
            await WriteAckAndCleanupAsync(linkId, commandId, winDeviceId, "Failed", "Execution error.", idToken, ct);
        }
    }

    private async Task<(bool Ok, string? Error)> ExecuteValidatedCommandAsync(string commandType, string payloadJson)
    {
        if (_systemControlsService == null)
            return (false, "System controls service unavailable.");

        using var payloadDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        var root = payloadDoc.RootElement;

        switch (commandType)
        {
            case "controls.refresh":
                await _systemControlsService.RefreshAllStatesAsync();
                return (true, null);

            case "controls.volume.set":
            {
                if (!root.TryGetProperty("percentage", out var pctProp) || !pctProp.TryGetInt32(out int pct) || pct < 0 || pct > 100)
                    return (false, "Invalid volume percentage.");
                bool ok = _systemControlsService.SetSystemVolumePercentage(pct);
                return ok ? (true, null) : (false, "Failed to set volume.");
            }

            case "controls.volume.mute":
            {
                bool mute = root.TryGetProperty("mute", out var mProp)
                    ? mProp.ValueKind == JsonValueKind.True
                    : _systemControlsService.GetStatus(SystemControlType.SystemVolume).IsEnabled;
                bool ok = _systemControlsService.SetSystemVolumeMute(mute);
                return ok ? (true, null) : (false, "Failed to toggle volume mute.");
            }

            case "controls.brightness.set":
            {
                if (!root.TryGetProperty("percentage", out var pctProp) || !pctProp.TryGetInt32(out int pct) || pct < 0 || pct > 100)
                    return (false, "Invalid brightness percentage.");
                bool ok = await _systemControlsService.SetBrightnessPercentageAsync(pct);
                return ok ? (true, null) : (false, "Failed to set brightness.");
            }

            case "controls.wifi.power":
            {
                bool enabled = root.TryGetProperty("enabled", out var eProp)
                    ? eProp.ValueKind == JsonValueKind.True
                    : !_systemControlsService.GetWifiDetails().IsEnabled;
                bool ok = await _systemControlsService.SetWifiEnabledAsync(enabled);
                return ok ? (true, null) : (false, "Failed to toggle Wi-Fi.");
            }

            case "controls.wifi.connect":
            {
                string ssid = root.TryGetProperty("ssid", out var sProp) ? sProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(ssid) || ssid.Length > 64)
                    return (false, "Invalid SSID.");
                bool ok = await _systemControlsService.ConnectWifiNetworkAsync(ssid);
                return ok ? (true, null) : (false, "Failed to connect Wi-Fi.");
            }

            case "controls.wifi.disconnect":
            {
                bool ok = await _systemControlsService.DisconnectWifiNetworkAsync();
                return ok ? (true, null) : (false, "Failed to disconnect Wi-Fi.");
            }

            case "controls.bluetooth.power":
            {
                bool enabled = root.TryGetProperty("enabled", out var eProp)
                    ? eProp.ValueKind == JsonValueKind.True
                    : !_systemControlsService.GetStatus(SystemControlType.Bluetooth).IsEnabled;
                bool ok = await _systemControlsService.SetBluetoothEnabledAsync(enabled);
                return ok ? (true, null) : (false, "Failed to toggle Bluetooth.");
            }

            case "controls.bluetooth.connect":
            {
                string deviceId = root.TryGetProperty("deviceId", out var dProp) ? dProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 128)
                    return (false, "Invalid Bluetooth device ID.");
                bool ok = await _systemControlsService.ConnectBluetoothDeviceAsync(deviceId);
                return ok ? (true, null) : (false, "Failed to connect Bluetooth device.");
            }

            case "controls.bluetooth.disconnect":
            {
                string? deviceId = root.TryGetProperty("deviceId", out var dProp) ? dProp.GetString() : null;
                bool ok = await _systemControlsService.DisconnectBluetoothDeviceAsync(deviceId);
                return ok ? (true, null) : (false, "Failed to disconnect Bluetooth device.");
            }

            case "controls.microphone.toggle":
            {
                bool mute = root.TryGetProperty("mute", out var mProp)
                    ? mProp.ValueKind == JsonValueKind.True
                    : _systemControlsService.GetMicrophoneStatus().IsEnabled;
                bool ok = _systemControlsService.SetMicrophoneMute(mute);
                return ok ? (true, null) : (false, "Failed to toggle microphone.");
            }

            case "controls.camera.toggle":
            {
                bool allow = root.TryGetProperty("enabled", out var eProp)
                    ? eProp.ValueKind == JsonValueKind.True
                    : !_systemControlsService.GetCameraStatus().IsEnabled;
                bool ok = _systemControlsService.SetCameraAccess(allow);
                return ok ? (true, null) : (false, "Failed to toggle camera.");
            }

            default:
                return (false, "Unsupported command type.");
        }
    }

    private async Task UpdateCommandStatusAsync(string linkId, string commandId, string status, string idToken, CancellationToken ct)
    {
        try
        {
            string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/commands/{commandId}/status.json?auth={Uri.EscapeDataString(idToken)}";
            using var req = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent($"\"{status}\"", Encoding.UTF8, "application/json")
            };
            await _httpClient.SendAsync(req, ct);
        }
        catch { }
    }

    private async Task WriteAckAndCleanupAsync(
        string linkId,
        string commandId,
        string targetDeviceId,
        string status,
        string? error,
        string idToken,
        CancellationToken ct)
    {
        try
        {
            var ack = new
            {
                commandId,
                targetDeviceId,
                status,
                timestampMs = new Dictionary<string, string> { [".sv"] = "timestamp" },
                error
            };
            string ackUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/acks/{commandId}.json?auth={Uri.EscapeDataString(idToken)}";
            using (var ackReq = new HttpRequestMessage(HttpMethod.Put, ackUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(ack), Encoding.UTF8, "application/json")
            })
            {
                await _httpClient.SendAsync(ackReq, ct);
            }

            string cmdUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/commands/{commandId}.json?auth={Uri.EscapeDataString(idToken)}";
            using var delReq = new HttpRequestMessage(HttpMethod.Delete, cmdUrl);
            await _httpClient.SendAsync(delReq, ct);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed writing ack/cleanup for {commandId}: {ex.Message}");
        }
    }

    public async Task<bool> SendClipboardEnvelopeAsync(ClipboardEventEnvelope envelope, CancellationToken ct = default)
    {
        if (envelope == null || string.IsNullOrWhiteSpace(envelope.LinkId) || string.IsNullOrWhiteSpace(envelope.EventId))
            return false;

        try
        {
            string? uid = await _authService.EnsureAuthenticatedAsync(ct);
            string? idToken = await _authService.GetValidIdTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken))
                return false;

            var payload = new
            {
                eventId = envelope.EventId,
                linkId = envelope.LinkId,
                senderUid = uid,
                targetUid = envelope.TargetUid,
                senderDeviceId = envelope.SenderDeviceId,
                targetDeviceId = envelope.TargetDeviceId,
                issuedAtMs = envelope.IssuedAtMs,
                expiresAtMs = envelope.ExpiresAtMs,
                contentType = envelope.ContentType,
                nonce = envelope.Nonce,
                encryptedPayload = envelope.EncryptedPayload,
                signature = envelope.Signature
            };

            string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{envelope.LinkId}/clipboard/events/{envelope.EventId}.json?auth={Uri.EscapeDataString(idToken)}";
            using var req = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            var resp = await _httpClient.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                OrbitLogger.Info(LogCategory, $"Sent encrypted clipboard event id={envelope.EventId}, transport=REMOTE");
                return true;
            }
            OrbitLogger.Warn(LogCategory, $"Failed sending remote clipboard event id={envelope.EventId}: HTTP {(int)resp.StatusCode}");
            return false;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Remote clipboard send error id={envelope.EventId}: {ex.Message}");
            return false;
        }
    }

    private async Task ClipboardSseLoopAsync(string linkId, CancellationToken ct)
    {
        int backoffMs = 1500;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                string? idToken = await _authService.GetValidIdTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(idToken))
                {
                    await Task.Delay(3000, ct);
                    continue;
                }

                await ProcessPendingClipboardEventsAsync(linkId, ct);

                string sseUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/clipboard/events.json?auth={Uri.EscapeDataString(idToken)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, sseUrl);
                req.Headers.Accept.ParseAdd("text/event-stream");

                using var resp = await _sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    await Task.Delay(backoffMs, ct);
                    backoffMs = Math.Min(backoffMs * 2, 15000);
                    continue;
                }

                backoffMs = 1500;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream);

                string? currentEvent = null;
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct);
                    if (line == null) break;

                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        currentEvent = line[6..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        string data = line[5..].Trim();
                        if ((currentEvent == "put" || currentEvent == "patch") && data != "null")
                        {
                            await ProcessPendingClipboardEventsAsync(linkId, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Remote clipboard SSE interrupted: {ex.Message}. Reconnecting in {backoffMs}ms...");
                try { await Task.Delay(backoffMs, ct); } catch { break; }
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
        }
    }

    private async Task ProcessPendingClipboardEventsAsync(string linkId, CancellationToken ct)
    {
        await _clipboardExecLock.WaitAsync(ct);
        try
        {
            string? uid = await _authService.EnsureAuthenticatedAsync(ct);
            string? idToken = await _authService.GetValidIdTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken)) return;

            string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/clipboard/events.json?auth={Uri.EscapeDataString(idToken)}";
            string json = await _httpClient.GetStringAsync(url, ct);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var pairedDevice = _deviceRepository.GetPairedDevices().FirstOrDefault(d => string.Equals(d.RemoteLinkId, linkId, StringComparison.Ordinal));
            string winDeviceId = _deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName;

            var events = new List<ClipboardEventEnvelope>();
            var expiredEventIds = new List<string>();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var env = JsonSerializer.Deserialize<ClipboardEventEnvelope>(prop.Value.GetRawText());
                if (env == null) continue;
                if (string.IsNullOrWhiteSpace(env.EventId)) env.EventId = prop.Name;

                if (nowMs > env.ExpiresAtMs + ClipboardCrypto.MaxClockSkewMs)
                {
                    expiredEventIds.Add(env.EventId);
                    continue;
                }

                string? senderUid = prop.Value.TryGetProperty("senderUid", out var su) ? su.GetString() : null;
                if (string.Equals(senderUid, uid, StringComparison.Ordinal) ||
                    string.Equals(env.SenderDeviceId, winDeviceId, StringComparison.Ordinal))
                {
                    continue;
                }

                events.Add(env);
            }

            foreach (var expiredId in expiredEventIds.Take(16))
            {
                await DeleteClipboardEventAsync(linkId, expiredId, idToken, ct);
            }

            foreach (var env in events.OrderBy(e => e.IssuedAtMs).Take(16))
            {
                await HandleSingleClipboardEventAsync(linkId, env, pairedDevice, winDeviceId, uid, idToken, ct);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error processing pending remote clipboard events: {ex.Message}");
        }
        finally
        {
            _clipboardExecLock.Release();
        }
    }

    private async Task HandleSingleClipboardEventAsync(
        string linkId,
        ClipboardEventEnvelope env,
        MobileDevice? pairedDevice,
        string winDeviceId,
        string windowsUid,
        string idToken,
        CancellationToken ct)
    {
        if (pairedDevice == null || string.IsNullOrWhiteSpace(pairedDevice.RemoteSharedSecret))
            return;

        if (_clipboardService == null || !_clipboardService.IsSyncEnabled)
        {
            OrbitLogger.Debug(LogCategory, $"Ignored remote clipboard event id={env.EventId}: clipboard sync is disabled.");
            return;
        }

        var result = ClipboardCrypto.VerifyAndDecrypt(
            env,
            pairedDevice.RemoteSharedSecret,
            linkId,
            winDeviceId,
            pairedDevice.DeviceId,
            _clipboardReplayCache);

        if (!result.Success || string.IsNullOrEmpty(result.Plaintext))
        {
            OrbitLogger.Warn(LogCategory, $"Rejected remote clipboard event id={env.EventId}: error={result.Error}");
            await WriteClipboardAckAndCleanupAsync(linkId, env.EventId, windowsUid, "Rejected", idToken, ct);
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(result.Plaintext);
        bool isUrl = result.Plaintext.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     result.Plaintext.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        var item = new MobileClipboardItem
        {
            Id = env.EventId,
            Type = isUrl ? MobileClipboardType.Url : MobileClipboardType.Text,
            TextContent = result.Plaintext,
            UrlContent = isUrl ? result.Plaintext : null,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(env.IssuedAtMs).UtcDateTime,
            DeviceOrigin = pairedDevice.DeviceName,
            ContentHash = MobileClipboardItem.ComputeHash(result.Plaintext),
            DeviceId = env.SenderDeviceId
        };

        // Register BEFORE updating the OS clipboard to prevent loopback echo.
        _clipboardService.RecordIncomingFromPhone(result.Plaintext, env.EventId);
        bool applied = _clipboardService.CopyToWindowsClipboard(item);
        if (!applied)
        {
            OrbitLogger.Warn(LogCategory, $"Failed applying remote clipboard event id={env.EventId} to Windows clipboard; leaving event unacknowledged for retry.");
            return;
        }

        _clipboardService.AddItem(item);
        OrbitLogger.Info(LogCategory, $"Applied remote clipboard event id={env.EventId}, bytes={byteCount}, transport=REMOTE");
        await WriteClipboardAckAndCleanupAsync(linkId, env.EventId, windowsUid, "Applied", idToken, ct);
    }

    private async Task WriteClipboardAckAndCleanupAsync(string linkId, string eventId, string ackedByUid, string status, string idToken, CancellationToken ct)
    {
        try
        {
            var ack = new
            {
                eventId,
                ackedByUid,
                status,
                ackedAtMs = new Dictionary<string, string> { [".sv"] = "timestamp" }
            };
            string ackUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/clipboard/acks/{eventId}.json?auth={Uri.EscapeDataString(idToken)}";
            using (var req = new HttpRequestMessage(HttpMethod.Put, ackUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(ack), Encoding.UTF8, "application/json")
            })
            {
                var ackResp = await _httpClient.SendAsync(req, ct);
                if (!ackResp.IsSuccessStatusCode)
                {
                    OrbitLogger.Warn(LogCategory, $"Failed writing clipboard ack for id={eventId}: HTTP {(int)ackResp.StatusCode}");
                    return;
                }
            }
            await DeleteClipboardEventAsync(linkId, eventId, idToken, ct);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed writing clipboard ack/cleanup for id={eventId}: {ex.Message}");
        }
    }

    private async Task DeleteClipboardEventAsync(string linkId, string eventId, string idToken, CancellationToken ct)
    {
        try
        {
            string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/clipboard/events/{eventId}.json?auth={Uri.EscapeDataString(idToken)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            await _httpClient.SendAsync(req, ct);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _commandExecLock.Dispose();
        _clipboardExecLock.Dispose();
        _httpClient.Dispose();
        _sseClient.Dispose();
    }
}
