using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IMobileConnectionManager : IDisposable
{
    bool IsConnected { get; }
    MobileConnectionState ConnectionState { get; }
    MobileDevice? ActiveDevice { get; }
    DateTime? LastSuccessfulCommunication { get; }
    string? CurrentSessionId { get; }
    long CurrentSessionEpoch { get; }
    int MissedHeartbeatThreshold { get; set; }
    TimeSpan HeartbeatInterval { get; set; }

    event Action<MobileConnectionState, MobileDevice?>? ConnectionStateChanged;
    event Action<bool, MobileDevice?>? SimpleConnectionStateChanged;

    Task ConnectAsync(string deviceId);
    Task DisconnectAsync();
    Task ReconnectAsync(string deviceId);
    void ForgetDevice(string deviceId);
    void SetConnectedDevice(MobileDevice device);
    void RecordCommunicationSuccess(string deviceId);
    bool ValidateSession(string? sessionId, long epoch);
    void InvalidateActiveSession();
}

public sealed class MobileConnectionManager : IMobileConnectionManager
{
    private const string LogCategory = "MOBILE_CONN";
    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly IMobileDeviceInfoService _deviceInfoService;
    private readonly IMobilePairingService _pairingService;
    private readonly Orbit.Services.Mobile.Firebase.IFirebasePresenceService? _firebasePresenceService;
    private readonly Orbit.Services.Mobile.Firebase.IFirebaseRemoteSyncService? _firebaseRemoteSyncService;
    private readonly HttpClient _httpClient;

    private readonly object _stateLock = new();
    private MobileDevice? _activeDevice;
    private MobileConnectionState _connectionState = MobileConnectionState.Disconnected;
    private DateTime? _lastSuccessfulCommunication;
    private string? _currentSessionId;
    private long _currentSessionEpoch = 0;
    private int _missedHeartbeats = 0;

    private readonly CancellationTokenSource _heartbeatCts = new();
    private Task? _heartbeatTask;

    public bool IsConnected
    {
        get
        {
            lock (_stateLock)
            {
                return _connectionState == MobileConnectionState.Connected ||
                       _connectionState == MobileConnectionState.ConnectedRemote;
            }
        }
    }

    public MobileConnectionState ConnectionState
    {
        get
        {
            lock (_stateLock)
            {
                return _connectionState;
            }
        }
    }

    public MobileDevice? ActiveDevice
    {
        get
        {
            lock (_stateLock)
            {
                return _activeDevice;
            }
        }
    }

    public DateTime? LastSuccessfulCommunication
    {
        get
        {
            lock (_stateLock)
            {
                return _lastSuccessfulCommunication;
            }
        }
    }

    public string? CurrentSessionId
    {
        get
        {
            lock (_stateLock)
            {
                return _currentSessionId;
            }
        }
    }

    public long CurrentSessionEpoch
    {
        get
        {
            lock (_stateLock)
            {
                return _currentSessionEpoch;
            }
        }
    }

    public int MissedHeartbeatThreshold { get; set; } = 2;
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(4);
    public TimeSpan InactivityPingThreshold { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(2.5);

    public event Action<MobileConnectionState, MobileDevice?>? ConnectionStateChanged;
    public event Action<bool, MobileDevice?>? SimpleConnectionStateChanged;

    public MobileConnectionManager(
        IPairedDeviceRepository deviceRepository,
        IMobileDeviceInfoService deviceInfoService,
        IMobilePairingService pairingService,
        HttpClient? httpClient = null,
        Orbit.Services.Mobile.Firebase.IFirebasePresenceService? firebasePresenceService = null,
        Orbit.Services.Mobile.Firebase.IFirebaseRemoteSyncService? firebaseRemoteSyncService = null)
    {
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _deviceInfoService = deviceInfoService ?? throw new ArgumentNullException(nameof(deviceInfoService));
        _pairingService = pairingService ?? throw new ArgumentNullException(nameof(pairingService));
        _firebasePresenceService = firebasePresenceService;
        _firebaseRemoteSyncService = firebaseRemoteSyncService;
        _httpClient = httpClient ?? new HttpClient { Timeout = HeartbeatTimeout };

        // When a new device is paired via QR, immediately connect it
        _pairingService.DevicePairedSuccessfully += SetConnectedDevice;

        // Core Rule: A saved device is not an active online device.
        // Paired devices loaded on startup start in Disconnected state with stale telemetry.
        var paired = _deviceRepository.GetPairedDevices();
        var initialDevice = paired.FirstOrDefault();
        if (initialDevice != null)
        {
            initialDevice.IsOnline = false;
            initialDevice.LastKnownStatus = "Offline";
            _activeDevice = initialDevice;
            _connectionState = MobileConnectionState.Disconnected;
            _deviceInfoService.InvalidateTelemetry();
            OrbitLogger.Info(LogCategory, $"Startup: Saved paired device loaded: {initialDevice.DeviceName} ({initialDevice.DeviceId}). Initial state: Disconnected.");
        }
        else
        {
            _activeDevice = null;
            _connectionState = MobileConnectionState.Disconnected;
            _deviceInfoService.InvalidateTelemetry();
            OrbitLogger.Info(LogCategory, "Startup: No paired devices found. Initial state: Disconnected.");
        }

        // Start background heartbeat monitor loop
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_heartbeatCts.Token));

        if (_firebasePresenceService != null)
        {
            _firebasePresenceService.PeerPresenceChanged += OnFirebasePeerPresenceChanged;
        }

        // Start remote Firebase presence & Phase 2 command/telemetry sync if a paired device already has a remote link
        if (!string.IsNullOrWhiteSpace(initialDevice?.RemoteLinkId))
        {
            _firebasePresenceService?.Start(initialDevice.RemoteLinkId);
            _firebaseRemoteSyncService?.Start(initialDevice.RemoteLinkId);
            if (_firebasePresenceService?.PeerPresence != null)
            {
                OnFirebasePeerPresenceChanged(_firebasePresenceService.PeerPresence);
            }
        }
    }

    public void SetConnectedDevice(MobileDevice device)
    {
        if (device == null) throw new ArgumentNullException(nameof(device));

        lock (_stateLock)
        {
            _activeDevice = device;
            _activeDevice.IsOnline = true;
            _activeDevice.LastKnownStatus = "Online";
            _activeDevice.LastConnected = DateTime.UtcNow;

            _currentSessionId = Guid.NewGuid().ToString("N");
            _currentSessionEpoch++;
            _connectionState = MobileConnectionState.Connected;
            _lastSuccessfulCommunication = DateTime.UtcNow;
            _missedHeartbeats = 0;

            _deviceRepository.SaveDevice(device);
            _deviceRepository.UpdateDeviceStatus(device.DeviceId, true, "Online");

            OrbitLogger.Info(LogCategory, $"Connection state transition: Connected. Device={device.DeviceName} ({device.DeviceId}), SessionId={_currentSessionId}, Epoch={_currentSessionEpoch}");
        }

        RaiseConnectionStateChanged(MobileConnectionState.Connected, device);
    }

    public async Task ConnectAsync(string deviceId)
    {
        var device = _deviceRepository.GetDevice(deviceId);
        if (device == null)
        {
            OrbitLogger.Warn(LogCategory, $"Cannot connect to unknown device {deviceId}");
            return;
        }

        SetState(MobileConnectionState.Connecting, device, "Connecting to device...");
        OrbitLogger.Info(LogCategory, $"Attempting connection to {device.DeviceName} ({device.IpAddress}:{device.ReceiverPort})...");

        bool reachable = await PingDeviceAsync(device, HeartbeatTimeout);

        // The device may have been forgotten while the ping was in flight: never resurrect it.
        if (!IsStillPaired(deviceId))
        {
            OrbitLogger.Info(LogCategory, $"Connect to {deviceId} abandoned: device was forgotten while connecting.");
            return;
        }

        if (reachable)
        {
            SetConnectedDevice(device);
        }
        else
        {
            OrbitLogger.Warn(LogCategory, $"Connection failed: {device.DeviceName} did not respond to ping handshake.");
            SetState(MobileConnectionState.ConnectionError, device, "Connection error: unreachable");
            _deviceInfoService.InvalidateTelemetry();
        }
    }

    public async Task DisconnectAsync()
    {
        MobileDevice? dev;
        lock (_stateLock)
        {
            dev = _activeDevice;
            if (dev != null)
            {
                OrbitLogger.Info(LogCategory, $"Explicit disconnect for {dev.DeviceName}. Preserving pairing registration.");
                _deviceRepository.UpdateDeviceStatus(dev.DeviceId, false, "Offline");
                dev.IsOnline = false;
                dev.LastKnownStatus = "Offline";
            }

            InvalidateActiveSessionInternal();
            _connectionState = MobileConnectionState.Disconnected;
            _missedHeartbeats = 0;
        }

        _deviceInfoService.InvalidateTelemetry();
        OrbitLogger.Info(LogCategory, "Connection state transition: Disconnected. Telemetry invalidated.");
        RaiseConnectionStateChanged(MobileConnectionState.Disconnected, dev);

        // Notify phone via LAN receiver so mobile UI transitions to Disconnected immediately
        if (dev != null && !string.IsNullOrWhiteSpace(dev.IpAddress))
        {
            try
            {
                string url = $"http://{dev.IpAddress}:{dev.ReceiverPort}/api/mobile/disconnect";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrWhiteSpace(dev.AuthToken))
                {
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {dev.AuthToken}");
                }
                await _httpClient.SendAsync(req, cts.Token);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Could not deliver disconnect notification to phone: {ex.Message}");
            }
        }
    }

    public async Task ReconnectAsync(string deviceId)
    {
        var device = _deviceRepository.GetDevice(deviceId);
        if (device == null)
        {
            OrbitLogger.Warn(LogCategory, $"Cannot reconnect to unknown device {deviceId}");
            return;
        }

        OrbitLogger.Info(LogCategory, $"Reconnection initiated for device: {device.DeviceName} ({deviceId})");
        SetState(MobileConnectionState.Reconnecting, device, "Reconnecting...");
        _deviceRepository.UpdateDeviceStatus(deviceId, false, "Reconnecting...");

        // Try pinging the phone with up to 2 attempts
        bool success = false;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            OrbitLogger.Info(LogCategory, $"Reconnection ping attempt {attempt}/2 for {device.DeviceName}...");
            success = await PingDeviceAsync(device, HeartbeatTimeout);
            if (success) break;
            await Task.Delay(400);
        }

        // The device may have been forgotten while pings were in flight: never resurrect it
        // (SetConnectedDevice would otherwise re-add it to the repository).
        if (!IsStillPaired(deviceId))
        {
            OrbitLogger.Info(LogCategory, $"Reconnection to {deviceId} abandoned: device was forgotten while reconnecting.");
            return;
        }

        if (success)
        {
            OrbitLogger.Info(LogCategory, $"Successful reconnection confirmed with {device.DeviceName}.");
            SetConnectedDevice(device);

            // Notify phone to clear explicitly disconnected and transition to Connected
            if (!string.IsNullOrWhiteSpace(device.IpAddress))
            {
                try
                {
                    string url = $"http://{device.IpAddress}:{device.ReceiverPort}/api/mobile/reconnect";
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var req = new HttpRequestMessage(HttpMethod.Post, url);
                    if (!string.IsNullOrWhiteSpace(device.AuthToken))
                    {
                        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {device.AuthToken}");
                    }
                    _ = _httpClient.SendAsync(req, cts.Token);
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Could not deliver reconnect notification to phone: {ex.Message}");
                }
            }
        }
        else
        {
            var remotePresence = _firebasePresenceService?.PeerPresence;
            if (IsRemotePeerActive(device, remotePresence))
            {
                OrbitLogger.Info(LogCategory, $"LAN reconnection failed for {device.DeviceName}, but Firebase remote presence is active. Switching to ConnectedRemote.");
                lock (_stateLock)
                {
                    _connectionState = MobileConnectionState.ConnectedRemote;
                    if (_activeDevice != null)
                    {
                        _activeDevice.IsOnline = true;
                        _activeDevice.LastKnownStatus = "Remote (Firebase)";
                    }
                }
                RaiseConnectionStateChanged(MobileConnectionState.ConnectedRemote, device);
            }
            else
            {
                OrbitLogger.Warn(LogCategory, $"Reconnection failed for {device.DeviceName}. Device unreachable on LAN.");
                SetState(MobileConnectionState.ConnectionError, device, "Connection error: device unreachable");
                _deviceInfoService.InvalidateTelemetry();
            }
        }
    }

    private bool IsStillPaired(string deviceId)
    {
        return _deviceRepository.GetDevice(deviceId) != null;
    }

    public void ForgetDevice(string deviceId)
    {
        OrbitLogger.Info(LogCategory, $"Revoking and forgetting paired device: {deviceId}");

        var existingDevice = _deviceRepository.GetDevice(deviceId);
        if (!string.IsNullOrWhiteSpace(existingDevice?.RemoteLinkId))
        {
            _firebaseRemoteSyncService?.Stop();
            _ = _firebasePresenceService?.RevokeLinkAsync(existingDevice.RemoteLinkId, existingDevice.RemoteFirebaseUid);
        }

        // Remove the persisted record first so any in-flight connect/reconnect/heartbeat
        // detects the removal (IsStillPaired) and cannot re-attach or re-save the device.
        _deviceRepository.RemoveDevice(deviceId);
        MobileLanServer.ForgetDeviceAuthTokens(deviceId);

        bool wasActive = false;
        lock (_stateLock)
        {
            if (_activeDevice != null && string.Equals(_activeDevice.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                wasActive = true;
                _activeDevice = null;
                InvalidateActiveSessionInternal();
                _connectionState = MobileConnectionState.Disconnected;
                _missedHeartbeats = 0;
            }
        }

        if (!wasActive)
        {
            // Forgetting a device that is not the active one must not disturb the live connection.
            return;
        }

        _deviceInfoService.ResetTelemetry();
        RaiseConnectionStateChanged(MobileConnectionState.Disconnected, null);
    }

    public void RecordCommunicationSuccess(string deviceId)
    {
        lock (_stateLock)
        {
            if (_activeDevice != null && string.Equals(_activeDevice.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                _lastSuccessfulCommunication = DateTime.UtcNow;
                _missedHeartbeats = 0;
                _activeDevice.LastConnected = DateTime.UtcNow;
                _activeDevice.IsOnline = true;
                _activeDevice.LastKnownStatus = "Online";
                OrbitLogger.Info(LogCategory, $"Last successful communication updated for {deviceId} at {_lastSuccessfulCommunication:HH:mm:ss.fff}");
            }
        }
    }

    public bool ValidateSession(string? sessionId, long epoch)
    {
        lock (_stateLock)
        {
            if (_connectionState == MobileConnectionState.TemporarilyUnavailable ||
                _connectionState == MobileConnectionState.LanReachable ||
                _connectionState == MobileConnectionState.Paired)
            {
                // Auto-restore Connected state on incoming valid telemetry from paired device
                if (_activeDevice != null)
                {
                    _connectionState = MobileConnectionState.Connected;
                    _activeDevice.IsOnline = true;
                    _activeDevice.LastKnownStatus = "Online";
                    _activeDevice.LastConnected = DateTime.UtcNow;
                    _missedHeartbeats = 0;
                    RaiseConnectionStateChanged(MobileConnectionState.Connected, _activeDevice);
                }
            }

            if (_connectionState != MobileConnectionState.Connected)
            {
                OrbitLogger.Warn(LogCategory, "Stale telemetry update rejected: device is not in Connected state.");
                return false;
            }

            if (epoch > 0 && epoch != _currentSessionEpoch)
            {
                OrbitLogger.Warn(LogCategory, $"Stale telemetry update rejected: epoch mismatch (incoming={epoch}, current={_currentSessionEpoch}).");
                return false;
            }

            if (!string.IsNullOrEmpty(sessionId) && !string.IsNullOrEmpty(_currentSessionId) &&
                !string.Equals(sessionId, _currentSessionId, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Warn(LogCategory, $"Stale telemetry update rejected: session ID mismatch.");
                return false;
            }

            return true;
        }
    }

    public void InvalidateActiveSession()
    {
        lock (_stateLock)
        {
            InvalidateActiveSessionInternal();
        }
    }

    private void InvalidateActiveSessionInternal()
    {
        _currentSessionId = null;
        _currentSessionEpoch++;
        _lastSuccessfulCommunication = null;
        _missedHeartbeats = 0;
        OrbitLogger.Info(LogCategory, $"Active session invalidated. Epoch incremented to {_currentSessionEpoch}.");
    }

    private void SetState(MobileConnectionState state, MobileDevice? device, string logReason)
    {
        lock (_stateLock)
        {
            _connectionState = state;
            if (device != null)
            {
                _activeDevice = device;
            }
            OrbitLogger.Info(LogCategory, $"Connection state transition: {state}. Reason: {logReason}");
        }

        RaiseConnectionStateChanged(state, device);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        int probeCounter = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HeartbeatInterval, ct);

                MobileDevice? device;
                MobileConnectionState currentState;
                DateTime? lastComm;
                int missed;

                lock (_stateLock)
                {
                    device = _activeDevice;
                    currentState = _connectionState;
                    lastComm = _lastSuccessfulCommunication;
                    missed = _missedHeartbeats;
                }

                if (device == null || string.IsNullOrWhiteSpace(device.IpAddress) || device.IpAddress == "unknown")
                {
                    continue;
                }

                if (currentState == MobileConnectionState.Connected)
                {
                    var elapsedSinceComm = lastComm.HasValue ? DateTime.UtcNow - lastComm.Value : TimeSpan.MaxValue;

                    // If we haven't received telemetry or clipboard communication recently, send an active ping
                    if (elapsedSinceComm >= InactivityPingThreshold)
                    {
                        OrbitLogger.Info(LogCategory, $"Inactivity threshold reached ({elapsedSinceComm.TotalSeconds:F1}s). Sending active heartbeat ping to {device.DeviceName} ({device.IpAddress}:{device.ReceiverPort})...");
                        bool alive = await PingDeviceAsync(device, HeartbeatTimeout);
                        if (!IsStillPaired(device.DeviceId)) continue;

                        if (alive)
                        {
                            RecordCommunicationSuccess(device.DeviceId);
                            OrbitLogger.Info(LogCategory, $"Heartbeat acknowledged by {device.DeviceName}. Round-trip verified.");
                        }
                        else
                        {
                            int newMissed;
                            lock (_stateLock)
                            {
                                _missedHeartbeats++;
                                newMissed = _missedHeartbeats;
                            }

                            OrbitLogger.Warn(LogCategory, $"Missed heartbeat ({newMissed}/{MissedHeartbeatThreshold}) for {device.DeviceName}. Last successful communication was {elapsedSinceComm.TotalSeconds:F1}s ago.");

                            if (newMissed >= MissedHeartbeatThreshold && newMissed < MissedHeartbeatThreshold + 3)
                            {
                                var remotePresence = _firebasePresenceService?.PeerPresence;
                                if (IsRemotePeerActive(device, remotePresence))
                                {
                                    OrbitLogger.Info(LogCategory, $"LAN heartbeat missed ({newMissed}) for {device.DeviceName}, but Firebase remote presence is active. Switching to ConnectedRemote.");
                                    lock (_stateLock)
                                    {
                                        _connectionState = MobileConnectionState.ConnectedRemote;
                                        if (_activeDevice != null)
                                        {
                                            _activeDevice.IsOnline = true;
                                            _activeDevice.LastKnownStatus = "Remote (Firebase)";
                                        }
                                    }
                                    RaiseConnectionStateChanged(MobileConnectionState.ConnectedRemote, device);
                                }
                                else
                                {
                                    OrbitLogger.Warn(LogCategory, $"Missed heartbeat threshold reached ({newMissed}). Declaring {device.DeviceName} Temporarily Unavailable.");

                                    lock (_stateLock)
                                    {
                                        _connectionState = MobileConnectionState.TemporarilyUnavailable;
                                        if (_activeDevice != null)
                                        {
                                            _activeDevice.IsOnline = false;
                                            _activeDevice.LastKnownStatus = "Temporarily Unavailable";
                                        }
                                    }

                                    _deviceInfoService.InvalidateTelemetry();
                                    RaiseConnectionStateChanged(MobileConnectionState.TemporarilyUnavailable, device);
                                }
                            }
                            else if (newMissed >= MissedHeartbeatThreshold + 3)
                            {
                                var remotePresence = _firebasePresenceService?.PeerPresence;
                                if (IsRemotePeerActive(device, remotePresence))
                                {
                                    OrbitLogger.Info(LogCategory, $"Extended LAN heartbeat missed ({newMissed}) for {device.DeviceName}; keeping ConnectedRemote via Firebase.");
                                    lock (_stateLock)
                                    {
                                        _connectionState = MobileConnectionState.ConnectedRemote;
                                        if (_activeDevice != null)
                                        {
                                            _activeDevice.IsOnline = true;
                                            _activeDevice.LastKnownStatus = "Remote (Firebase)";
                                        }
                                    }
                                    RaiseConnectionStateChanged(MobileConnectionState.ConnectedRemote, device);
                                }
                                else
                                {
                                    OrbitLogger.Warn(LogCategory, $"Extended missed heartbeat threshold reached ({newMissed}). Declaring {device.DeviceName} Disconnected.");

                                    lock (_stateLock)
                                    {
                                        _connectionState = MobileConnectionState.Disconnected;
                                        if (_activeDevice != null)
                                        {
                                            _activeDevice.IsOnline = false;
                                            _activeDevice.LastKnownStatus = "Offline";
                                            _deviceRepository.UpdateDeviceStatus(_activeDevice.DeviceId, false, "Offline");
                                        }
                                        InvalidateActiveSessionInternal();
                                    }

                                    _deviceInfoService.InvalidateTelemetry();
                                    RaiseConnectionStateChanged(MobileConnectionState.Disconnected, device);
                                }
                            }
                        }
                    }
                }
                else if (currentState == MobileConnectionState.ConnectedRemote ||
                         currentState == MobileConnectionState.TemporarilyUnavailable ||
                         currentState == MobileConnectionState.Disconnected ||
                         currentState == MobileConnectionState.Paired)
                {
                    // Automatic LAN Rediscovery and Reconnection:
                    // Probe the paired device periodically without requiring the user to rescan QR code
                    probeCounter++;
                    if (probeCounter % 3 == 0)
                    {
                        bool reachable = await PingDeviceAsync(device, HeartbeatTimeout);
                        if (reachable && IsStillPaired(device.DeviceId))
                        {
                            OrbitLogger.Info(LogCategory, $"Paired device {device.DeviceName} responded on LAN ({device.IpAddress}:{device.ReceiverPort}). Auto-reconnecting without QR scan.");
                            SetConnectedDevice(device);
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
                OrbitLogger.Warn(LogCategory, $"Heartbeat monitor loop encountered error: {ex.Message}");
            }
        }
    }

    private static bool IsRemotePeerActive(MobileDevice? device, Orbit.Services.Mobile.Firebase.RemotePeerPresenceInfo? peerPresence)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.RemoteLinkId))
            return false;

        if (peerPresence == null || !peerPresence.Online || peerPresence.IsStale)
            return false;

        if (peerPresence.LastSeenMs <= 0)
            return false;

        long ageMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - peerPresence.LastSeenMs;
        return ageMs <= 75_000;
    }

    /// <summary>
    /// Pure helper for resolving unified connection state from LAN state and Firebase remote presence.
    /// LAN Connected always takes priority.
    /// </summary>
    public static MobileConnectionState ResolveEffectiveState(
        MobileConnectionState lanState,
        MobileDevice? device,
        Orbit.Services.Mobile.Firebase.RemotePeerPresenceInfo? peerPresence)
    {
        if (lanState == MobileConnectionState.Connected)
            return MobileConnectionState.Connected;

        if (IsRemotePeerActive(device, peerPresence))
            return MobileConnectionState.ConnectedRemote;

        return lanState;
    }

    private void OnFirebasePeerPresenceChanged(Orbit.Services.Mobile.Firebase.RemotePeerPresenceInfo? peerPresence)
    {
        MobileDevice? deviceToNotify = null;
        MobileConnectionState? nextState = null;

        lock (_stateLock)
        {
            if (_activeDevice == null || string.IsNullOrWhiteSpace(_activeDevice.RemoteLinkId))
                return;

            // LAN always takes priority; never let Firebase override a healthy LAN session.
            if (_connectionState == MobileConnectionState.Connected)
                return;

            if (IsRemotePeerActive(_activeDevice, peerPresence))
            {
                if (_connectionState != MobileConnectionState.ConnectedRemote)
                {
                    _connectionState = MobileConnectionState.ConnectedRemote;
                    _activeDevice.IsOnline = true;
                    _activeDevice.LastKnownStatus = "Remote (Firebase)";
                    deviceToNotify = _activeDevice;
                    nextState = MobileConnectionState.ConnectedRemote;
                    OrbitLogger.Info(LogCategory, $"Firebase peer presence online for {_activeDevice.DeviceName}. Transitioning to ConnectedRemote.");
                }
            }
            else if (_connectionState == MobileConnectionState.ConnectedRemote)
            {
                _connectionState = MobileConnectionState.Disconnected;
                _activeDevice.IsOnline = false;
                _activeDevice.LastKnownStatus = "Offline";
                deviceToNotify = _activeDevice;
                nextState = MobileConnectionState.Disconnected;
                OrbitLogger.Info(LogCategory, $"Firebase peer presence offline/stale for {_activeDevice.DeviceName}. Transitioning to Disconnected.");
            }
        }

        if (nextState.HasValue)
        {
            RaiseConnectionStateChanged(nextState.Value, deviceToNotify);
        }
    }

    private async Task<bool> PingDeviceAsync(MobileDevice device, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(device.IpAddress)) return false;

        try
        {
            string url = $"http://{device.IpAddress}:{device.ReceiverPort}/api/mobile/ping";
            using var cts = new CancellationTokenSource(timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);

            if (!string.IsNullOrWhiteSpace(device.AuthToken))
            {
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {device.AuthToken}");
            }

            var resp = await _httpClient.SendAsync(req, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void RaiseConnectionStateChanged(MobileConnectionState state, MobileDevice? device)
    {
        bool isConn = state == MobileConnectionState.Connected;
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() =>
            {
                ConnectionStateChanged?.Invoke(state, device);
                SimpleConnectionStateChanged?.Invoke(isConn, device);
            });
        }
        else
        {
            ConnectionStateChanged?.Invoke(state, device);
            SimpleConnectionStateChanged?.Invoke(isConn, device);
        }
    }

    public void Dispose()
    {
        try
        {
            _heartbeatCts.Cancel();
            _heartbeatCts.Dispose();
            _httpClient.Dispose();
        }
        catch { }
    }
}
