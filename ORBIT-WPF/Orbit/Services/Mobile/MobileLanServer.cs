using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IMobileLanServer : IDisposable
{
    int Port { get; }
    bool IsRunning { get; }
    void Start(int port = 8765);
    void Stop();
}

public sealed class MobileLanServer : IMobileLanServer
{
    private const string LogCategory = "MOBILE_LAN_SERVER";
    private readonly IMobilePairingService _pairingService;
    private readonly IMobileDeviceInfoService _deviceInfoService;
    private readonly IMobileClipboardService _clipboardService;
    private readonly IMobileConnectionManager _connectionManager;
    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly Orbit.Services.SystemControls.ISystemControlsService? _systemControlsService;
    private readonly ITrackpadInputService? _trackpadInputService;
    private readonly Orbit.Services.SystemMonitor.ISystemMonitorService? _systemMonitorService;
    private readonly IMobileAiService? _mobileAiService;
    private readonly IMobileFileTransferService _fileTransferService;
    private readonly Orbit.Services.Mobile.Firebase.IFirebaseAuthService? _firebaseAuthService;
    private readonly Orbit.Services.Mobile.Firebase.IFirebasePresenceService? _firebasePresenceService;
    private readonly Orbit.Services.Mobile.Firebase.IFirebaseRemoteSyncService? _firebaseRemoteSyncService;
    private readonly Orbit.Services.Mobile.RemotePc.IRemotePcSessionManager? _remotePcSessionManager;
    private readonly Orbit.Services.Mobile.Voice.IMobileVoiceService? _mobileVoiceService;
    private readonly IWindowsDeviceIdentityService? _windowsDeviceIdentity;

    private TcpListener? _tcpListener;
    private UdpClient? _udpDiscovery;
    private CancellationTokenSource? _cts;
    private int _port = 8765;
    private bool _isRunning;

    // Active auth tokens for paired devices: Token -> DeviceId
    private static readonly ConcurrentDictionary<string, string> _authTokens = new();

    /// <summary>Remove any process-local authorization entries owned by a forgotten device.</summary>
    internal static void ForgetDeviceAuthTokens(string deviceId)
    {
        foreach (var (token, ownerDeviceId) in _authTokens)
        {
            if (string.Equals(ownerDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                _authTokens.TryRemove(token, out _);
            }
        }
    }

    // Active Server-Sent Events (SSE) subscribers for instantaneous live controls synchronization
    private static readonly ConcurrentDictionary<StreamWriter, byte> _sseSubscribers = new();
    private static readonly ConcurrentDictionary<StreamWriter, byte> _voiceSseSubscribers = new();

    // Active SSE subscribers for live Antigravity AI conversation streaming
    private static readonly ConcurrentDictionary<StreamWriter, byte> _aiSseSubscribers = new();

    public static async Task BroadcastSseEventAsync(string eventName, string dataJson)
    {
        foreach (var (sub, _) in _sseSubscribers)
        {
            try
            {
                await sub.WriteLineAsync($"event: {eventName}");
                await sub.WriteLineAsync($"data: {dataJson}");
                await sub.WriteLineAsync();
                await sub.FlushAsync();
            }
            catch
            {
                _sseSubscribers.TryRemove(sub, out _);
            }
        }
    }

    public static async Task BroadcastAiSseEventAsync(string eventName, string dataJson)
    {
        foreach (var (sub, _) in _aiSseSubscribers)
        {
            try
            {
                await sub.WriteLineAsync($"event: {eventName}");
                await sub.WriteLineAsync($"data: {dataJson}");
                await sub.WriteLineAsync();
                await sub.FlushAsync();
            }
            catch
            {
                _aiSseSubscribers.TryRemove(sub, out _);
            }
        }
    }

    private static async Task SendSseEventAsync(StreamWriter writer, string eventName, string dataJson)
    {
        await writer.WriteLineAsync($"event: {eventName}");
        await writer.WriteLineAsync($"data: {dataJson}");
        await writer.WriteLineAsync();
        await writer.FlushAsync();
    }

    public int Port => _port;
    public bool IsRunning => _isRunning;

    public MobileLanServer(
        IMobilePairingService pairingService,
        IMobileDeviceInfoService deviceInfoService,
        IMobileClipboardService clipboardService,
        IMobileConnectionManager connectionManager,
        IPairedDeviceRepository deviceRepository,
        Orbit.Services.SystemControls.ISystemControlsService? systemControlsService = null,
        ITrackpadInputService? trackpadInputService = null,
        Orbit.Services.SystemMonitor.ISystemMonitorService? systemMonitorService = null,
        IMobileAiService? mobileAiService = null,
        IMobileFileTransferService? fileTransferService = null,
        Orbit.Services.Mobile.Firebase.IFirebaseAuthService? firebaseAuthService = null,
        Orbit.Services.Mobile.Firebase.IFirebasePresenceService? firebasePresenceService = null,
        IWindowsDeviceIdentityService? windowsDeviceIdentity = null,
        Orbit.Services.Mobile.Firebase.IFirebaseRemoteSyncService? firebaseRemoteSyncService = null,
        Orbit.Services.Mobile.RemotePc.IRemotePcSessionManager? remotePcSessionManager = null,
        Orbit.Services.Mobile.Voice.IMobileVoiceService? mobileVoiceService = null)
    {
        _pairingService = pairingService ?? throw new ArgumentNullException(nameof(pairingService));
        _deviceInfoService = deviceInfoService ?? throw new ArgumentNullException(nameof(deviceInfoService));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _systemControlsService = systemControlsService;
        _trackpadInputService = trackpadInputService ?? new TrackpadInputService(connectionManager);
        _systemMonitorService = systemMonitorService;
        _mobileAiService = mobileAiService;
        _fileTransferService = fileTransferService ?? new MobileFileTransferService();
        _firebaseAuthService = firebaseAuthService;
        _firebasePresenceService = firebasePresenceService;
        _firebaseRemoteSyncService = firebaseRemoteSyncService;
        _remotePcSessionManager = remotePcSessionManager;
        _mobileVoiceService = mobileVoiceService;
        _windowsDeviceIdentity = windowsDeviceIdentity;

        if (_mobileVoiceService != null)
        {
            _mobileVoiceService.OutboundSseEvent += BroadcastVoiceSseEventAsync;
        }

        if (_mobileAiService != null)
        {
            _mobileAiService.LiveAiEventOccurred += aiEvent =>
            {
                var payload = JsonSerializer.Serialize(aiEvent);
                _ = BroadcastAiSseEventAsync("ai_event", payload);
            };
        }

        if (_systemControlsService != null)
        {
            _systemControlsService.StatusChanged += status =>
            {
                var payload = JsonSerializer.Serialize(new
                {
                    type = status.ControlType.ToString().ToLowerInvariant(),
                    isAvailable = status.IsAvailable,
                    isEnabled = status.IsEnabled,
                    statusLabel = status.StatusLabel,
                    detail = status.Detail
                });
                _ = BroadcastSseEventAsync("control_update", payload);
            };

            _systemControlsService.SystemVolumeChanged += (pct, muted) =>
            {
                var payload = JsonSerializer.Serialize(new
                {
                    type = "volume",
                    percentage = pct,
                    isMuted = muted
                });
                _ = BroadcastSseEventAsync("control_update", payload);
            };

            _systemControlsService.BrightnessChanged += pct =>
            {
                var payload = JsonSerializer.Serialize(new
                {
                    type = "brightness",
                    percentage = pct,
                    isAvailable = true,
                    statusLabel = $"{pct}%"
                });
                _ = BroadcastSseEventAsync("control_update", payload);
            };
        }
    }

    public void Start(int port = 8765)
    {
        if (_isRunning) return;

        _port = port;
        _cts = new CancellationTokenSource();

        try
        {
            _tcpListener = new TcpListener(IPAddress.Any, _port);
            _tcpListener.Start();
            _isRunning = true;
            OrbitLogger.Info(LogCategory, $"Mobile LAN Server listening on TCP 0.0.0.0:{_port}");

            _ = AcceptTcpClientsAsync(_cts.Token);
            _ = StartUdpDiscoveryResponderAsync(_cts.Token);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to start LAN server on port {_port}: {ex.Message}");
            // Fallback port attempt
            if (_port == 8765)
            {
                Start(8766);
            }
        }
    }

    public void Stop()
    {
        if (!_isRunning) return;

        _isRunning = false;
        try
        {
            _trackpadInputService?.ReleaseHeldButtons();
            _cts?.Cancel();
            _tcpListener?.Stop();
            _udpDiscovery?.Close();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error while stopping LAN server: {ex.Message}");
        }

        OrbitLogger.Info(LogCategory, "Mobile LAN Server stopped.");
    }

    private async Task AcceptTcpClientsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _isRunning && _tcpListener != null)
        {
            try
            {
                var client = await _tcpListener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_isRunning)
                {
                    OrbitLogger.Warn(LogCategory, $"Error accepting TCP connection: {ex.Message}");
                }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var stream = client.GetStream())
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
        {
            try
            {
                client.ReceiveTimeout = 60000;
                client.SendTimeout = 60000;

                // Read HTTP request line and headers into a memory buffer
                byte[] headerBuffer = new byte[8192];
                int headerBytesRead = 0;
                int headerEndPos = -1;

                while (headerEndPos < 0 && headerBytesRead < headerBuffer.Length)
                {
                    int read = await stream.ReadAsync(headerBuffer.AsMemory(headerBytesRead, headerBuffer.Length - headerBytesRead), ct);
                    if (read <= 0) break;
                    headerBytesRead += read;

                    // Scan for \r\n\r\n
                    for (int i = 3; i < headerBytesRead; i++)
                    {
                        if (headerBuffer[i - 3] == '\r' && headerBuffer[i - 2] == '\n' &&
                            headerBuffer[i - 1] == '\r' && headerBuffer[i] == '\n')
                        {
                            headerEndPos = i + 1;
                            break;
                        }
                    }
                }

                if (headerEndPos <= 0) return;

                string headerText = Encoding.ASCII.GetString(headerBuffer, 0, headerEndPos);
                var lines = headerText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                string requestLine = lines[0];
                var parts = requestLine.Split(' ');
                if (parts.Length < 2) return;

                string method = parts[0].ToUpperInvariant();
                string path = parts[1];

                int contentLength = 0;
                string? authHeader = null;
                var headerDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    int colonIdx = line.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        string headerName = line[..colonIdx].Trim();
                        string headerVal = line[(colonIdx + 1)..].Trim();
                        headerDict[headerName] = headerVal;

                        if (string.Equals(headerName, "content-length", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(headerVal, out contentLength);
                        }
                        else if (string.Equals(headerName, "authorization", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(headerName, "x-orbit-token", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(headerName, "x-orbit-device-id", StringComparison.OrdinalIgnoreCase))
                        {
                            authHeader = headerVal;
                        }
                    }
                }

                int leftoverCount = headerBytesRead - headerEndPos;
                byte[] leftoverBytes = leftoverCount > 0 ? headerBuffer[headerEndPos..headerBytesRead] : Array.Empty<byte>();

                string remoteIp = ((IPEndPoint?)client.Client.RemoteEndPoint)?.Address.ToString() ?? "unknown";

                int queryIdx = path.IndexOf('?');
                string cleanPath = queryIdx >= 0 ? path[..queryIdx] : path;

                if (cleanPath == "/api/mobile/files/chunk" && method == "POST")
                {
                    await HandleFileChunkUploadAsync(path, headerDict, authHeader, leftoverBytes, stream, contentLength, writer, ct);
                }
                else
                {
                    string body = string.Empty;
                    if (contentLength > 0)
                    {
                        byte[] bodyBuffer = new byte[contentLength];
                        int totalRead = 0;

                        if (leftoverBytes.Length > 0)
                        {
                            int toCopy = Math.Min(leftoverBytes.Length, contentLength);
                            Buffer.BlockCopy(leftoverBytes, 0, bodyBuffer, 0, toCopy);
                            totalRead += toCopy;
                        }

                        while (totalRead < contentLength)
                        {
                            int read = await stream.ReadAsync(bodyBuffer.AsMemory(totalRead, contentLength - totalRead), ct);
                            if (read <= 0) break;
                            totalRead += read;
                        }
                        body = Encoding.UTF8.GetString(bodyBuffer, 0, totalRead);
                    }

                    await RouteRequestAsync(method, path, body, authHeader, remoteIp, writer, ct);
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error processing HTTP request: {ex.Message}");
                try
                {
                    await WriteResponseAsync(writer, 500, "{\"error\":\"Internal server error\"}");
                }
                catch { }
            }
        }
    }

    private async Task RouteRequestAsync(
        string method,
        string path,
        string body,
        string? authHeader,
        string remoteIp,
        StreamWriter writer,
        CancellationToken ct)
    {
        // Strip query params for routing
        int queryIdx = path.IndexOf('?');
        string cleanPath = queryIdx >= 0 ? path[..queryIdx] : path;

        switch (cleanPath)
        {
            case "/api/mobile/ping":
                await HandlePingAsync(writer);
                break;

            case "/api/mobile/reconnect":
                if (method == "POST")
                {
                    await HandleReconnectAsync(body, authHeader, remoteIp, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/pair":
                if (method == "POST")
                {
                    await HandlePairAsync(body, remoteIp, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/telemetry":
                if (method == "POST")
                {
                    await HandleTelemetryAsync(body, authHeader, remoteIp, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/clipboard":
                if (method == "POST")
                {
                    await HandleClipboardAsync(body, authHeader, remoteIp, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/clipboard/history":
                if (method == "GET")
                {
                    await HandleGetClipboardHistoryAsync(writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/clipboard/sync-state":
                if (method == "POST")
                {
                    await HandleClipboardSyncStateAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/disconnect":
                await HandleDisconnectAsync(body, authHeader, writer);
                break;

            case "/api/mobile/controls/status":
                if (method == "GET")
                {
                    await HandleGetControlsStatusAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/wifi/networks":
                if (method == "GET")
                {
                    await HandleGetWifiNetworksAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/wifi/connect":
                if (method == "POST")
                {
                    await HandleWifiConnectAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/wifi/disconnect":
                if (method == "POST")
                {
                    await HandleWifiDisconnectAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/wifi/power":
            case "/api/mobile/controls/wifi/toggle":
                if (method == "POST")
                {
                    await HandleWifiPowerAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/bluetooth/power":
            case "/api/mobile/controls/bluetooth/toggle":
                if (method == "POST")
                {
                    await HandleBluetoothPowerAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/bluetooth/devices":
                if (method == "GET")
                {
                    await HandleGetBluetoothDevicesAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/bluetooth/connect":
                if (method == "POST")
                {
                    await HandleBluetoothConnectAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/bluetooth/disconnect":
                if (method == "POST")
                {
                    await HandleBluetoothDisconnectAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/microphone/toggle":
                if (method == "POST")
                {
                    await HandleMicrophoneToggleAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/camera/toggle":
                if (method == "POST")
                {
                    await HandleCameraToggleAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/volume":
                if (method == "POST")
                {
                    await HandleVolumeSetAsync(body, authHeader, writer);
                }
                else if (method == "GET")
                {
                    await HandleVolumeGetAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/volume/mute":
                if (method == "POST")
                {
                    await HandleVolumeMuteAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/brightness":
                if (method == "POST")
                {
                    await HandleBrightnessSetAsync(body, authHeader, writer);
                }
                else if (method == "GET")
                {
                    await HandleBrightnessGetAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/controls/events":
                if (method == "GET")
                {
                    await HandleControlsEventsAsync(authHeader, writer, ct);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/system/stats":
            case "/api/mobile/system/monitor":
                if (method == "GET")
                {
                    await HandleGetSystemStatsAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/trackpad/input":
                if (method == "POST")
                {
                    await HandleTrackpadInputAsync(body, authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/trackpad/release":
                if (method == "POST")
                {
                    await HandleTrackpadReleaseAsync(authHeader, writer);
                }
                else
                {
                    await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                }
                break;

            case "/api/mobile/ai/status":
                if (method == "GET") await HandleGetAiStatusAsync(authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/conversations":
                if (method == "GET") await HandleGetAiConversationsAsync(authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/conversations/new":
                if (method == "POST") await HandleCreateAiConversationAsync(body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/prompt":
                if (method == "POST") await HandleAiPromptStreamAsync(body, authHeader, writer, ct);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/events":
                if (method == "GET") await HandleAiEventsSseAsync(authHeader, writer, ct);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/permission/resolve":
                if (method == "POST") await HandleResolveAiPermissionAsync(body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/policy":
                if (method == "POST") await HandleSetAiPolicyAsync(body, authHeader, writer);
                else if (method == "GET") await HandleGetAiPolicyAsync(authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/ai/cancel":
                if (method == "POST") await HandleCancelAiPromptAsync(body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/files/init":
                if (method == "POST") await HandleFileInitAsync(body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/files/complete":
                if (method == "POST") await HandleFileCompleteAsync(body, authHeader, writer, ct);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/files/cancel":
                if (method == "POST") await HandleFileCancelAsync(body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/files":
                if (method == "GET") await HandleFileListAsync(authHeader, writer);
                else if (method == "DELETE") await HandleFileClearAllAsync(authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/files/delete":
                if (method == "POST" || method == "DELETE") await HandleFileDeleteAsync(path, body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/files/clear":
                if (method == "POST" || method == "DELETE") await HandleFileClearAllAsync(authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/remotepc/start":
                if (method == "POST") await HandleRemotePcStartAsync(body, authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/remotepc/stop":
                if (method == "POST") await HandleRemotePcStopAsync(authHeader, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/voice/event":
                if (method == "POST") await HandleVoiceEventAsync(body, authHeader, remoteIp, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/voice/submit":
                if (method == "POST") await HandleVoiceSubmitAsync(body, authHeader, remoteIp, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/voice/cancel":
                if (method == "POST") await HandleVoiceCancelAsync(body, authHeader, remoteIp, writer);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            case "/api/mobile/voice/events":
                if (method == "GET") await HandleGetVoiceEventsAsync(authHeader, remoteIp, writer, ct);
                else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                break;

            default:
                if (cleanPath.StartsWith("/api/mobile/files/"))
                {
                    string fileId = cleanPath.Substring("/api/mobile/files/".Length).Trim('/');
                    if (method == "DELETE") await HandleFileDeleteByIdAsync(fileId, authHeader, writer);
                    else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                    break;
                }
                if (path.StartsWith("/api/mobile/ai/conversations/"))
                {
                    string convId = path.Substring("/api/mobile/ai/conversations/".Length).Trim('/');
                    if (method == "GET") await HandleGetAiConversationByIdAsync(convId, authHeader, writer);
                    else if (method == "PUT" || method == "PATCH") await HandleRenameAiConversationAsync(convId, body, authHeader, writer);
                    else if (method == "DELETE") await HandleDeleteAiConversationAsync(convId, authHeader, writer);
                    else await WriteResponseAsync(writer, 405, "{\"error\":\"Method Not Allowed\"}");
                    break;
                }
                await WriteResponseAsync(writer, 404, "{\"error\":\"Not Found\"}");
                break;
        }
    }

    private async Task HandlePingAsync(StreamWriter writer)
    {
        if (_connectionManager.IsConnected && _connectionManager.ActiveDevice != null)
        {
            _connectionManager.RecordCommunicationSuccess(_connectionManager.ActiveDevice.DeviceId);
        }

        var response = new
        {
            status = "pong",
            serverName = Environment.MachineName,
            serverVersion = "2.0.0",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandlePairAsync(string body, string remoteIp, StreamWriter writer)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                await WriteResponseAsync(writer, 400, "{\"error\":\"Empty pairing payload\"}");
                return;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string sessionId = root.TryGetProperty("sessionId", out var s) ? s.GetString() ?? "" : "";
            string nonce = root.TryGetProperty("nonce", out var n) ? n.GetString() ?? "" : "";
            string clientDeviceId = root.TryGetProperty("clientDeviceId", out var cid) ? cid.GetString() ?? "" : Guid.NewGuid().ToString("N");
            string clientDeviceName = root.TryGetProperty("clientDeviceName", out var cn) ? cn.GetString() ?? "Android Phone" : "Android Phone";
            string clientDeviceModel = root.TryGetProperty("clientDeviceModel", out var cm) ? cm.GetString() ?? "Android" : "Android";
            string osVersion = root.TryGetProperty("osVersion", out var os) ? os.GetString() ?? "Android" : "Android";
            string appVersion = root.TryGetProperty("appVersion", out var av) ? av.GetString() ?? "ORBIT Mobile" : "ORBIT Mobile";

            var currentSession = _pairingService.CurrentSession;
            if (currentSession == null || currentSession.IsExpired)
            {
                OrbitLogger.Warn(LogCategory, $"Pairing request rejected: session is expired or invalid.");
                await WriteResponseAsync(writer, 400, "{\"error\":\"Pairing session expired or invalid\"}");
                return;
            }

            if (!string.Equals(currentSession.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Warn(LogCategory, $"Pairing request rejected: session ID mismatch ({sessionId} vs {currentSession.SessionId}).");
                await WriteResponseAsync(writer, 400, "{\"error\":\"Session ID mismatch\"}");
                return;
            }

            OrbitLogger.Info(LogCategory, $"Incoming pairing request from {clientDeviceName} ({remoteIp}). Awaiting user approval...");

            // Submit incoming request to PairingService and await user decision
            bool approved = await _pairingService.RequestIncomingPairingAsync(new IncomingPairingRequest
            {
                RequestId = Guid.NewGuid().ToString("N"),
                SessionId = sessionId,
                DeviceName = clientDeviceName,
                DeviceModel = clientDeviceModel,
                IpAddress = remoteIp,
                Fingerprint = nonce,
                Timestamp = DateTime.UtcNow
            });

            if (!approved)
            {
                OrbitLogger.Info(LogCategory, $"Pairing request declined by user for {clientDeviceName}.");
                await WriteResponseAsync(writer, 403, "{\"status\":\"rejected\",\"message\":\"Pairing request declined on Windows PC.\"}");
                return;
            }

            // User Approved! Persist device and generate authenticated token
            string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            _authTokens[token] = clientDeviceId;

            int clientReceiverPort = root.TryGetProperty("receiverPort", out var rp) ? rp.GetInt32() : 8768;
            string? androidFirebaseUid = root.TryGetProperty("firebaseUid", out var fbProp) ? fbProp.GetString() : null;

            var mobileDevice = new MobileDevice
            {
                DeviceId = clientDeviceId,
                DeviceName = clientDeviceName,
                DeviceModel = clientDeviceModel,
                OsVersion = osVersion,
                AppVersion = appVersion,
                IsOnline = true,
                LastConnected = DateTime.UtcNow,
                LastKnownStatus = "Online",
                IpAddress = remoteIp,
                ReceiverPort = clientReceiverPort,
                AuthToken = token
            };

            object? remoteLinkPayload = await ProvisionRemoteLinkAsync(mobileDevice, androidFirebaseUid);

            // 1. Persist paired device registration
            _deviceRepository.SaveDevice(mobileDevice);

            var pairResponse = new
            {
                status = "approved",
                serverDeviceId = Environment.MachineName,
                serverDeviceName = Environment.MachineName,
                authToken = token,
                remoteLink = remoteLinkPayload,
                endpoints = new
                {
                    telemetry = "/api/mobile/telemetry",
                    clipboard = "/api/mobile/clipboard",
                    ping = "/api/mobile/ping",
                    disconnect = "/api/mobile/disconnect"
                }
            };

            OrbitLogger.Info(LogCategory, $"Pairing approved for {clientDeviceName}! Sending HTTP response...");
            
            // 2. Transmit HTTP 200 response to phone FIRST so Android receives approval confirmation
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(pairResponse));

            // 3. Notify ConnectionManager on the UI Dispatcher to update Windows UI cleanly
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.Invoke(() => _connectionManager.SetConnectedDevice(mobileDevice));
            }
            else
            {
                _connectionManager.SetConnectedDevice(mobileDevice);
            }

            OrbitLogger.Info(LogCategory, $"Pairing complete and active for {clientDeviceName}.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Pairing handling error: {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleTelemetryAsync(string body, string? authHeader, string remoteIp, StreamWriter writer)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                await WriteResponseAsync(writer, 400, "{\"error\":\"Empty telemetry body\"}");
                return;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string clientDeviceId = root.TryGetProperty("clientDeviceId", out var cidProp) ? cidProp.GetString() ?? "" : "";
            string? incomingToken = null;
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                incomingToken = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? authHeader[7..].Trim()
                    : authHeader.Trim();
            }
            else if (root.TryGetProperty("authToken", out var atProp))
            {
                incomingToken = atProp.GetString();
            }

            // Stale Asynchronous Update Protection / Auto-Restore:
            // If device is not connected, check if it's a known paired device restoring connection.
            if (!_connectionManager.IsConnected || _connectionManager.ActiveDevice == null)
            {
                var paired = !string.IsNullOrEmpty(clientDeviceId) ? _deviceRepository.GetDevice(clientDeviceId) : null;
                if (paired == null && !string.IsNullOrEmpty(incomingToken))
                {
                    paired = _deviceRepository.GetPairedDevices().FirstOrDefault(d => d.AuthToken == incomingToken);
                }

                if (paired != null && (string.IsNullOrEmpty(paired.AuthToken) || paired.AuthToken == incomingToken))
                {
                    OrbitLogger.Info(LogCategory, $"Restoring session for paired device {paired.DeviceName} on telemetry heartbeat.");
                    paired.IpAddress = remoteIp;
                    paired.IsOnline = true;
                    paired.LastConnected = DateTime.UtcNow;
                    var app = System.Windows.Application.Current;
                    if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
                    {
                        app.Dispatcher.Invoke(() => _connectionManager.SetConnectedDevice(paired));
                    }
                    else
                    {
                        _connectionManager.SetConnectedDevice(paired);
                    }
                }
                else
                {
                    OrbitLogger.Warn(LogCategory, "Stale telemetry update rejected: no active connected session on PC.");
                    await WriteResponseAsync(writer, 409, "{\"error\":\"Device is not connected\",\"code\":\"STALE_SESSION\"}");
                    return;
                }
            }

            // Session ID and Epoch validation if provided
            string? incomingSession = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() : null;
            long incomingEpoch = root.TryGetProperty("epoch", out var epProp) ? epProp.GetInt64() : 0;
            if (!_connectionManager.ValidateSession(incomingSession, incomingEpoch))
            {
                OrbitLogger.Warn(LogCategory, "Stale telemetry update rejected: session mismatch or inactive session.");
                await WriteResponseAsync(writer, 409, "{\"error\":\"Stale session rejected\",\"code\":\"STALE_SESSION\"}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(clientDeviceId) &&
                !string.Equals(clientDeviceId, _connectionManager.ActiveDevice.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Warn(LogCategory, $"Stale telemetry update rejected: device ID mismatch ({clientDeviceId} vs {_connectionManager.ActiveDevice.DeviceId})");
                await WriteResponseAsync(writer, 403, "{\"error\":\"Device ID mismatch\"}");
                return;
            }

            // Verify authentication token if required
            if (!string.IsNullOrWhiteSpace(_connectionManager.ActiveDevice.AuthToken))
            {
                if (!string.Equals(incomingToken, _connectionManager.ActiveDevice.AuthToken, StringComparison.Ordinal))
                {
                    OrbitLogger.Warn(LogCategory, "Telemetry update rejected: invalid auth token.");
                    await WriteResponseAsync(writer, 401, "{\"error\":\"Unauthorized token\"}");
                    return;
                }
            }

            // Keep device IP, receiver port and auth token fresh
            if (!string.IsNullOrWhiteSpace(remoteIp) && remoteIp != "unknown")
            {
                _connectionManager.ActiveDevice.IpAddress = remoteIp;
            }
            if (root.TryGetProperty("receiverPort", out var rp) && rp.GetInt32() > 0)
            {
                _connectionManager.ActiveDevice.ReceiverPort = rp.GetInt32();
            }

            int batteryPercent = root.TryGetProperty("batteryPercent", out var bp) ? bp.GetInt32() : 0;
            bool isCharging = root.TryGetProperty("isCharging", out var ic) && ic.GetBoolean();
            string batteryStatusText = root.TryGetProperty("batteryStatusText", out var bst) ? bst.GetString() ?? $"{batteryPercent}%" : $"{batteryPercent}%";
            string? batteryHealth = root.TryGetProperty("batteryHealth", out var bh) ? bh.GetString() : null;
            string? batteryTemp = root.TryGetProperty("batteryTemperature", out var bt) ? bt.GetString() : null;
            string? chargeSource = root.TryGetProperty("chargeSource", out var cs) ? cs.GetString() : null;
            bool wifiConnected = root.TryGetProperty("wifiConnected", out var wc) && wc.GetBoolean();
            string? wifiSsid = root.TryGetProperty("wifiSsid", out var ws) ? ws.GetString() : null;
            string? wifiFreq = root.TryGetProperty("wifiFrequency", out var wf) ? wf.GetString() : null;
            string? wifiLinkSpeed = root.TryGetProperty("wifiLinkSpeed", out var wls) ? wls.GetString() : null;
            bool btEnabled = root.TryGetProperty("bluetoothEnabled", out var be) && be.GetBoolean();
            bool btConnected = root.TryGetProperty("bluetoothConnected", out var bc) && bc.GetBoolean();
            string? btStatus = root.TryGetProperty("bluetoothStatusText", out var bs) ? bs.GetString() : (btConnected ? "Connected" : (btEnabled ? "On" : "Disabled"));
            double usedStorageGb = root.TryGetProperty("usedStorageGb", out var us) ? us.GetDouble() : 0.0;
            double totalStorageGb = root.TryGetProperty("totalStorageGb", out var ts) ? ts.GetDouble() : 0.0;
            string? manufacturer = root.TryGetProperty("manufacturer", out var mf) ? mf.GetString() : null;

            if (!string.IsNullOrWhiteSpace(manufacturer))
            {
                _connectionManager.ActiveDevice.Manufacturer = manufacturer;
            }

            // Record successful communication timestamp for connection liveness
            string activeDevId = !string.IsNullOrWhiteSpace(clientDeviceId) ? clientDeviceId : _connectionManager.ActiveDevice.DeviceId;
            _connectionManager.RecordCommunicationSuccess(activeDevId);

            var telemetry = new MobileTelemetry
            {
                BatteryPercent = batteryPercent,
                IsCharging = isCharging,
                BatteryStatusText = batteryStatusText,
                BatteryHealth = batteryHealth,
                BatteryTemperature = batteryTemp,
                ChargeSource = chargeSource,
                WifiConnected = wifiConnected,
                WifiSsid = wifiSsid,
                WifiFrequency = wifiFreq,
                WifiLinkSpeed = wifiLinkSpeed,
                BluetoothEnabled = btEnabled,
                BluetoothConnected = btConnected,
                BluetoothStatusText = btStatus,
                UsedStorageGb = usedStorageGb,
                TotalStorageGb = totalStorageGb,
                Manufacturer = manufacturer,
                UpdatedAt = DateTime.UtcNow,
                IsStale = false,
                LastReportedAt = DateTime.UtcNow,
                SessionId = _connectionManager.CurrentSessionId,
                Epoch = _connectionManager.CurrentSessionEpoch
            };

            OrbitLogger.Info(LogCategory, $"Fresh telemetry received: Battery {batteryPercent}% (Charging: {isCharging}, Source: {chargeSource ?? "N/A"}), Wi-Fi: {(wifiConnected ? (wifiSsid ?? "Connected") : "Disconnected")}, BT: {btStatus}");
            _deviceInfoService.UpdateTelemetry(telemetry);
            await WriteResponseAsync(writer, 200, "{\"status\":\"ok\"}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error processing telemetry: {ex.Message}");
            await WriteResponseAsync(writer, 400, "{\"error\":\"Malformed telemetry payload\"}");
        }
    }

    private async Task HandleClipboardAsync(string body, string? authHeader, string remoteIp, StreamWriter writer)
    {
        try
        {
            if (!_clipboardService.IsSyncEnabled)
            {
                OrbitLogger.Info(LogCategory, "Ignored clipboard payload because mobile sync is currently disabled.");
                await WriteResponseAsync(writer, 403, "{\"error\":\"Clipboard sync is currently disabled\"}");
                return;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                await WriteResponseAsync(writer, 400, "{\"error\":\"Empty clipboard body\"}");
                return;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string typeStr = root.TryGetProperty("type", out var t) ? t.GetString() ?? "Text" : "Text";
            string? textContent = root.TryGetProperty("textContent", out var tc) ? tc.GetString() : null;
            string? urlContent = root.TryGetProperty("urlContent", out var uc) ? uc.GetString() : null;
            string? imageBase64 = root.TryGetProperty("imageBase64", out var ib) ? ib.GetString() : null;
            string? imageFileName = root.TryGetProperty("imageFileName", out var ifn) ? ifn.GetString() : null;
            string deviceOrigin = root.TryGetProperty("deviceOrigin", out var dor) ? dor.GetString() ?? "ORBIT Mobile" : "ORBIT Mobile";
            string incomingId = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";
            long incomingTs = root.TryGetProperty("timestamp", out var tsProp) ? tsProp.GetInt64() : 0;
            string incomingHash = root.TryGetProperty("contentHash", out var chProp) ? chProp.GetString() ?? "" : "";
            string? clientDeviceId = root.TryGetProperty("clientDeviceId", out var cdProp) ? cdProp.GetString() : null;
            DateTime itemTime = incomingTs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(incomingTs).UtcDateTime : DateTime.UtcNow;

            string? plainContent = !string.IsNullOrWhiteSpace(textContent) ? textContent : urlContent;
            if (!Orbit.Services.Mobile.Firebase.ClipboardCrypto.IsValidPlaintextSize(plainContent, out int utf8Bytes))
            {
                OrbitLogger.Warn(LogCategory, $"Rejected incoming LAN clipboard payload: invalid/oversized ({utf8Bytes} bytes).");
                await WriteResponseAsync(writer, 413, "{\"error\":\"Clipboard payload must be plain text <= 64 KB\"}");
                return;
            }

            var clipboardType = MobileClipboardType.Text;
            if (string.Equals(typeStr, "Url", StringComparison.OrdinalIgnoreCase))
            {
                clipboardType = MobileClipboardType.Url;
            }
            else if (string.Equals(typeStr, "Image", StringComparison.OrdinalIgnoreCase))
            {
                clipboardType = MobileClipboardType.Image;
            }

            byte[]? imageData = null;
            if (!string.IsNullOrWhiteSpace(imageBase64))
            {
                try
                {
                    imageData = Convert.FromBase64String(imageBase64);
                }
                catch { }
            }

            var item = new MobileClipboardItem
            {
                Id = !string.IsNullOrWhiteSpace(incomingId) ? incomingId : Guid.NewGuid().ToString("N"),
                Type = clipboardType,
                TextContent = textContent,
                UrlContent = urlContent,
                ImageData = imageData,
                ImageFileName = imageFileName,
                Timestamp = itemTime,
                DeviceOrigin = deviceOrigin,
                ContentHash = !string.IsNullOrWhiteSpace(incomingHash) ? incomingHash : MobileClipboardItem.ComputeHash(textContent ?? urlContent ?? ""),
                DeviceId = clientDeviceId
            };

            _clipboardService.RecordIncomingFromPhone(plainContent, item.Id);
            _clipboardService.AddItem(item);
            _clipboardService.CopyToWindowsClipboard(item);

            if (_connectionManager.IsConnected && _connectionManager.ActiveDevice != null)
            {
                _connectionManager.RecordCommunicationSuccess(_connectionManager.ActiveDevice.DeviceId);
            }

            OrbitLogger.Info(LogCategory, $"Processed incoming mobile clipboard: {clipboardType} from {deviceOrigin} (id: {item.Id})");
            await WriteResponseAsync(writer, 200, "{\"status\":\"ok\",\"copied\":true}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error processing clipboard: {ex.Message}");
            await WriteResponseAsync(writer, 400, "{\"error\":\"Malformed clipboard payload\"}");
        }
    }

    private async Task HandleGetClipboardHistoryAsync(StreamWriter writer)
    {
        try
        {
            var history = _clipboardService.GetHistory();
            var items = new System.Collections.Generic.List<object>();
            foreach (var h in history)
            {
                items.Add(new
                {
                    id = h.Id,
                    type = h.Type.ToString(),
                    content = h.TextContent ?? h.UrlContent ?? "",
                    timestamp = new DateTimeOffset(h.Timestamp).ToUnixTimeMilliseconds(),
                    origin = h.DeviceOrigin,
                    contentHash = h.ContentHash,
                    deviceId = h.DeviceId
                });
            }

            var resp = new
            {
                status = "ok",
                count = items.Count,
                items
            };
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(resp));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error fetching clipboard history: {ex.Message}");
            await WriteResponseAsync(writer, 500, "{\"error\":\"Failed to fetch clipboard history\"}");
        }
    }

    private async Task HandleClipboardSyncStateAsync(string body, string? authHeader, StreamWriter writer)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                await WriteResponseAsync(writer, 400, "{\"error\":\"Empty sync state payload\"}");
                return;
            }

            using var doc = JsonDocument.Parse(body);
            bool enabled = true;
            if (doc.RootElement.TryGetProperty("enabled", out var prop))
            {
                enabled = prop.GetBoolean();
            }

            _clipboardService.SetSyncEnabled(enabled);
            OrbitLogger.Info(LogCategory, $"Received clipboard sync state update from phone: Enabled = {enabled}");
            await WriteResponseAsync(writer, 200, $"{{\"status\":\"ok\",\"enabled\":{enabled.ToString().ToLower()}}}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error processing clipboard sync state: {ex.Message}");
            await WriteResponseAsync(writer, 400, "{\"error\":\"Malformed sync state payload\"}");
        }
    }

    private bool ValidateRequestAuthAndSession(string? authHeader, out string errorMessage, out int statusCode)
    {
        string? incomingToken = null;
        if (!string.IsNullOrWhiteSpace(authHeader))
        {
            incomingToken = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? authHeader[7..].Trim()
                : authHeader.Trim();
        }

        if (!_connectionManager.IsConnected || _connectionManager.ActiveDevice == null)
        {
            if (!string.IsNullOrEmpty(incomingToken))
            {
                var paired = _deviceRepository.GetPairedDevices().FirstOrDefault(d => 
                    string.Equals(d.AuthToken, incomingToken, StringComparison.Ordinal) ||
                    string.Equals(d.DeviceId, incomingToken, StringComparison.OrdinalIgnoreCase));
                if (paired != null)
                {
                    paired.IsOnline = true;
                    paired.LastConnected = DateTime.UtcNow;
                    var app = System.Windows.Application.Current;
                    if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
                    {
                        app.Dispatcher.Invoke(() => _connectionManager.SetConnectedDevice(paired));
                    }
                    else
                    {
                        _connectionManager.SetConnectedDevice(paired);
                    }
                }
                else
                {
                    errorMessage = "Device is not connected";
                    statusCode = 409;
                    return false;
                }
            }
            else
            {
                errorMessage = "Device is not connected";
                statusCode = 409;
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(_connectionManager.ActiveDevice.AuthToken))
        {
            if (string.IsNullOrWhiteSpace(incomingToken) ||
                (!string.Equals(incomingToken, _connectionManager.ActiveDevice.AuthToken, StringComparison.Ordinal) &&
                 !string.Equals(incomingToken, _connectionManager.ActiveDevice.DeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                errorMessage = "Unauthorized";
                statusCode = 401;
                return false;
            }
        }

        _connectionManager.RecordCommunicationSuccess(_connectionManager.ActiveDevice.DeviceId);
        errorMessage = string.Empty;
        statusCode = 200;
        return true;
    }

    private async Task HandleGetControlsStatusAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        var wifi = _systemControlsService.GetWifiDetails();
        var btStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.Bluetooth);
        var micStatus = _systemControlsService.GetMicrophoneStatus();
        var camStatus = _systemControlsService.GetCameraStatus();
        int volumePct = _systemControlsService.GetSystemVolumePercentage();
        var volStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.SystemVolume);
        var brightStatus = _systemControlsService.GetBrightnessStatus();

        var response = new
        {
            wifi = new
            {
                isAvailable = wifi.IsAvailable,
                isEnabled = wifi.IsEnabled,
                isConnected = wifi.IsConnected,
                ssid = wifi.Ssid,
                signal = wifi.SignalPercentage,
                detail = wifi.Detail
            },
            bluetooth = new
            {
                isAvailable = btStatus.IsAvailable,
                isEnabled = btStatus.IsEnabled,
                statusLabel = btStatus.StatusLabel,
                detail = btStatus.Detail
            },
            microphone = new
            {
                isAvailable = micStatus.IsAvailable,
                isEnabled = micStatus.IsEnabled,
                isMuted = !micStatus.IsEnabled,
                statusLabel = micStatus.StatusLabel
            },
            camera = new
            {
                isAvailable = camStatus.IsAvailable,
                isEnabled = camStatus.IsEnabled,
                statusLabel = camStatus.StatusLabel,
                detail = camStatus.Detail
            },
            volume = new
            {
                isAvailable = volStatus.IsAvailable,
                percentage = volumePct,
                isMuted = !volStatus.IsEnabled
            },
            brightness = new
            {
                isAvailable = brightStatus.IsAvailable,
                percentage = brightStatus.CurrentPercentage,
                statusLabel = brightStatus.StatusLabel,
                detail = brightStatus.Detail
            }
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleGetWifiNetworksAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        var networks = await _systemControlsService.ScanWifiNetworksAsync();
        var response = new
        {
            networks = networks.Select(n => new
            {
                ssid = n.Ssid,
                signal = n.SignalPercentage,
                authentication = n.Authentication,
                isConnected = n.IsConnected
            })
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleWifiConnectAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        string ssid = "";
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("ssid", out var sProp))
                {
                    ssid = sProp.GetString() ?? "";
                }
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(ssid))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Missing SSID parameter\"}");
            return;
        }

        bool success = await _systemControlsService.ConnectWifiNetworkAsync(ssid);
        var response = new
        {
            success,
            ssid,
            message = success ? $"Connecting to {ssid}..." : $"Failed to initiate connection to {ssid}"
        };

        await WriteResponseAsync(writer, success ? 200 : 500, JsonSerializer.Serialize(response));
    }

    private async Task HandleWifiDisconnectAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        bool success = await _systemControlsService.DisconnectWifiNetworkAsync();
        var response = new
        {
            success,
            message = success ? "Wi-Fi disconnected" : "Failed to disconnect Wi-Fi"
        };

        await WriteResponseAsync(writer, success ? 200 : 500, JsonSerializer.Serialize(response));
    }

    private async Task HandleWifiPowerAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        bool? targetEnabled = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("enabled", out var eProp))
                {
                    targetEnabled = eProp.GetBoolean();
                }
            }
            catch { }
        }

        var currentStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.WiFi);
        bool newEnabled = targetEnabled ?? !currentStatus.IsEnabled;
        bool success = await _systemControlsService.SetWifiEnabledAsync(newEnabled);

        var updated = _systemControlsService.GetWifiDetails();
        var response = new
        {
            success,
            isEnabled = updated.IsEnabled,
            isConnected = updated.IsConnected,
            ssid = updated.Ssid
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleBluetoothPowerAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        bool? targetEnabled = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("enabled", out var eProp))
                {
                    targetEnabled = eProp.GetBoolean();
                }
            }
            catch { }
        }

        var currentStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.Bluetooth);
        bool newEnabled = targetEnabled ?? !currentStatus.IsEnabled;
        bool success = await _systemControlsService.SetBluetoothEnabledAsync(newEnabled);

        var updatedStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.Bluetooth);
        var response = new
        {
            success,
            isEnabled = updatedStatus.IsEnabled,
            statusLabel = updatedStatus.StatusLabel
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleGetBluetoothDevicesAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        var devices = await _systemControlsService.GetBluetoothDevicesAsync();
        var response = new
        {
            devices = devices.Select(d => new
            {
                id = d.Id,
                name = d.Name,
                isPaired = d.IsPaired,
                isConnected = d.IsConnected,
                deviceType = d.DeviceType
            })
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleBluetoothConnectAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        string deviceId = "";
        if (!string.IsNullOrWhiteSpace(body))
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("deviceId", out var did))
            {
                deviceId = did.GetString() ?? "";
            }
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Missing deviceId\"}");
            return;
        }

        bool success = await _systemControlsService.ConnectBluetoothDeviceAsync(deviceId);
        var response = new
        {
            success,
            deviceId,
            message = success ? "Bluetooth connection initiated" : "Failed to connect to Bluetooth device"
        };

        await WriteResponseAsync(writer, success ? 200 : 500, JsonSerializer.Serialize(response));
    }

    private async Task HandleBluetoothDisconnectAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        string? deviceId = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("deviceId", out var did))
                {
                    deviceId = did.GetString();
                }
            }
            catch { }
        }

        bool success = await _systemControlsService.DisconnectBluetoothDeviceAsync(deviceId);
        var response = new
        {
            success,
            deviceId,
            message = success ? "Bluetooth disconnected" : "Failed to disconnect Bluetooth device"
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleMicrophoneToggleAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        bool? targetMute = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("mute", out var mProp))
                {
                    targetMute = mProp.GetBoolean();
                }
            }
            catch { }
        }

        bool currentMute = !_systemControlsService.GetMicrophoneStatus().IsEnabled;
        bool newMute = targetMute ?? !currentMute;
        bool success = _systemControlsService.SetMicrophoneMute(newMute);

        var currentStatus = _systemControlsService.GetMicrophoneStatus();
        var response = new
        {
            success,
            isEnabled = currentStatus.IsEnabled,
            isMuted = !currentStatus.IsEnabled,
            statusLabel = currentStatus.StatusLabel
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleCameraToggleAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        bool? targetEnabled = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("enabled", out var eProp))
                {
                    targetEnabled = eProp.GetBoolean();
                }
            }
            catch { }
        }

        var currentStatus = _systemControlsService.GetCameraStatus();
        bool newEnabled = targetEnabled ?? !currentStatus.IsEnabled;
        bool success = _systemControlsService.SetCameraAccess(newEnabled);

        var updatedStatus = _systemControlsService.GetCameraStatus();
        var response = new
        {
            success,
            isEnabled = updatedStatus.IsEnabled,
            statusLabel = updatedStatus.StatusLabel,
            detail = updatedStatus.Detail
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleVolumeSetAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        int percentage = -1;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("percentage", out var pProp))
                {
                    percentage = pProp.GetInt32();
                }
                else if (doc.RootElement.TryGetProperty("level", out var lProp))
                {
                    percentage = lProp.GetInt32();
                }
            }
            catch { }
        }

        if (percentage >= 0)
        {
            _systemControlsService.SetSystemVolumePercentage(percentage);
        }

        int currentPct = _systemControlsService.GetSystemVolumePercentage();
        var volStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.SystemVolume);
        var response = new
        {
            percentage = currentPct,
            isMuted = !volStatus.IsEnabled
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleVolumeGetAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        int currentPct = _systemControlsService.GetSystemVolumePercentage();
        var volStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.SystemVolume);
        var response = new
        {
            percentage = currentPct,
            isMuted = !volStatus.IsEnabled
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleVolumeMuteAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        bool? targetMute = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("mute", out var mProp))
                {
                    targetMute = mProp.GetBoolean();
                }
            }
            catch { }
        }

        var volStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.SystemVolume);
        bool currentMute = !volStatus.IsEnabled;
        bool newMute = targetMute ?? !currentMute;
        _systemControlsService.SetSystemVolumeMute(newMute);

        var updatedStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.SystemVolume);
        int currentPct = _systemControlsService.GetSystemVolumePercentage();
        var response = new
        {
            percentage = currentPct,
            isMuted = !updatedStatus.IsEnabled
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleDisconnectAsync(string body, string? authHeader, StreamWriter writer)
    {
        OrbitLogger.Info(LogCategory, "Explicit disconnect request received from phone via LAN endpoint.");
        _trackpadInputService?.ReleaseHeldButtons();
        await _connectionManager.DisconnectAsync();
        await WriteResponseAsync(writer, 200, "{\"status\":\"disconnected\"}");
    }

    private async Task HandleReconnectAsync(string body, string? authHeader, string remoteIp, StreamWriter writer)
    {
        try
        {
            string? token = null;
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                token = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? authHeader[7..].Trim()
                    : authHeader.Trim();
            }

            string clientDeviceId = "";
            string clientDeviceName = "Android Device";
            int clientReceiverPort = 8768;
            string? androidFirebaseUid = null;

            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("clientDeviceId", out var idProp))
                        clientDeviceId = idProp.GetString() ?? "";
                    if (root.TryGetProperty("clientDeviceName", out var nameProp))
                        clientDeviceName = nameProp.GetString() ?? clientDeviceName;
                    if (root.TryGetProperty("receiverPort", out var portProp))
                        clientReceiverPort = portProp.GetInt32();
                    if (root.TryGetProperty("firebaseUid", out var fbProp))
                        androidFirebaseUid = fbProp.GetString();
                    if (string.IsNullOrEmpty(token) && root.TryGetProperty("authToken", out var tokProp))
                        token = tokProp.GetString();
                }
                catch { }
            }

            // Check if device is known / paired
            var paired = !string.IsNullOrEmpty(clientDeviceId) ? _deviceRepository.GetDevice(clientDeviceId) : null;
            if (paired == null && !string.IsNullOrEmpty(token))
            {
                paired = _deviceRepository.GetPairedDevices().FirstOrDefault(d => d.AuthToken == token);
            }

            if (paired == null)
            {
                OrbitLogger.Warn(LogCategory, $"Reconnect rejected: Device {clientDeviceId} is not paired with this PC.");
                await WriteResponseAsync(writer, 401, "{\"error\":\"Device not paired. Please pair again via QR code.\",\"code\":\"NOT_PAIRED\"}");
                return;
            }

            if (!string.IsNullOrEmpty(paired.AuthToken) && !string.IsNullOrEmpty(token) && paired.AuthToken != token)
            {
                OrbitLogger.Warn(LogCategory, $"Reconnect rejected: Invalid token for device {clientDeviceId}.");
                await WriteResponseAsync(writer, 403, "{\"error\":\"Invalid authentication token.\",\"code\":\"INVALID_TOKEN\"}");
                return;
            }

            string activeToken = token ?? paired.AuthToken ?? Guid.NewGuid().ToString("N");
            _authTokens[activeToken] = paired.DeviceId;

            paired.IpAddress = remoteIp;
            paired.ReceiverPort = clientReceiverPort;
            paired.LastConnected = DateTime.UtcNow;
            paired.IsOnline = true;
            paired.AuthToken = activeToken;
            object? remoteLinkPayload = await ProvisionRemoteLinkAsync(paired, androidFirebaseUid);
            _deviceRepository.SaveDevice(paired);

            var reconnectResponse = new
            {
                status = "reconnected",
                serverDeviceId = Environment.MachineName,
                serverDeviceName = Environment.MachineName,
                authToken = activeToken,
                remoteLink = remoteLinkPayload,
                endpoints = new
                {
                    telemetry = "/api/mobile/telemetry",
                    clipboard = "/api/mobile/clipboard",
                    ping = "/api/mobile/ping",
                    disconnect = "/api/mobile/disconnect",
                    controls = "/api/mobile/controls/status",
                    events = "/api/mobile/controls/events",
                    volume = "/api/mobile/controls/volume",
                    brightness = "/api/mobile/controls/brightness"
                }
            };

            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(reconnectResponse));

            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.Invoke(() => _connectionManager.SetConnectedDevice(paired));
            }
            else
            {
                _connectionManager.SetConnectedDevice(paired);
            }

            OrbitLogger.Info(LogCategory, $"Device {paired.DeviceName} reconnected successfully.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Reconnect error: {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task<object?> ProvisionRemoteLinkAsync(MobileDevice device, string? androidFirebaseUid)
    {
        if (_firebaseAuthService == null || _firebasePresenceService == null) return null;
        string? effectiveAndroidUid = !string.IsNullOrWhiteSpace(androidFirebaseUid)
            ? androidFirebaseUid
            : device.RemoteFirebaseUid;
        if (string.IsNullOrWhiteSpace(effectiveAndroidUid)) return null;

        try
        {
            string? windowsUid = await _firebaseAuthService.EnsureAuthenticatedAsync();
            if (string.IsNullOrWhiteSpace(windowsUid)) return null;

            if (string.IsNullOrWhiteSpace(device.RemoteLinkId))
            {
                byte[] linkBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                device.RemoteLinkId = Convert.ToHexString(linkBytes).ToLowerInvariant();
            }

            if (string.IsNullOrWhiteSpace(device.RemoteSharedSecret))
            {
                byte[] secretBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                device.RemoteSharedSecret = Convert.ToBase64String(secretBytes);
            }

            device.RemoteFirebaseUid = effectiveAndroidUid;

            bool aclOk = await _firebasePresenceService.RegisterLinkAclAsync(device.RemoteLinkId, effectiveAndroidUid);
            if (!aclOk)
            {
                OrbitLogger.Warn(LogCategory, $"Remote link ACL registration failed for device {device.DeviceName}.");
                return null;
            }

            _firebasePresenceService.Start(device.RemoteLinkId);
            _firebaseRemoteSyncService?.Start(device.RemoteLinkId);

            string windowsDeviceId = _windowsDeviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName;
            OrbitLogger.Info(LogCategory, $"Provisioned remote link (linkId={device.RemoteLinkId}) for {device.DeviceName}.");

            return new
            {
                linkId = device.RemoteLinkId,
                windowsUid = windowsUid,
                windowsDeviceId = windowsDeviceId,
                sharedSecret = device.RemoteSharedSecret
            };
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to provision remote link: {ex.Message}");
            return null;
        }
    }

    private async Task HandleBrightnessGetAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        var status = _systemControlsService.GetBrightnessStatus();
        var response = new
        {
            isAvailable = status.IsAvailable,
            percentage = status.CurrentPercentage,
            statusLabel = status.StatusLabel,
            detail = status.Detail
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleBrightnessSetAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemControlsService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemControlsService is unavailable\"}");
            return;
        }

        int percentage = -1;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("percentage", out var pProp))
                {
                    percentage = pProp.GetInt32();
                }
            }
            catch { }
        }

        if (percentage >= 0)
        {
            await _systemControlsService.SetBrightnessPercentageAsync(percentage);
        }

        var status = _systemControlsService.GetBrightnessStatus();
        var response = new
        {
            isAvailable = status.IsAvailable,
            percentage = status.CurrentPercentage,
            statusLabel = status.StatusLabel,
            detail = status.Detail
        };

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleControlsEventsAsync(string? authHeader, StreamWriter writer, CancellationToken ct)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        await writer.WriteLineAsync("HTTP/1.1 200 OK");
        await writer.WriteLineAsync("Content-Type: text/event-stream; charset=utf-8");
        await writer.WriteLineAsync("Cache-Control: no-cache");
        await writer.WriteLineAsync("Connection: keep-alive");
        await writer.WriteLineAsync("Access-Control-Allow-Origin: *");
        await writer.WriteLineAsync();
        await writer.FlushAsync();

        if (_systemControlsService != null)
        {
            var wifi = _systemControlsService.GetWifiDetails();
            var btStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.Bluetooth);
            var micStatus = _systemControlsService.GetMicrophoneStatus();
            var camStatus = _systemControlsService.GetCameraStatus();
            int volumePct = _systemControlsService.GetSystemVolumePercentage();
            var volStatus = _systemControlsService.GetStatus(Orbit.Services.SystemControls.SystemControlType.SystemVolume);
            var brightStatus = _systemControlsService.GetBrightnessStatus();

            var snapshot = new
            {
                type = "snapshot",
                wifi = new { isAvailable = wifi.IsAvailable, isEnabled = wifi.IsEnabled, isConnected = wifi.IsConnected, ssid = wifi.Ssid, signal = wifi.SignalPercentage, detail = wifi.Detail },
                bluetooth = new { isAvailable = btStatus.IsAvailable, isEnabled = btStatus.IsEnabled, statusLabel = btStatus.StatusLabel, detail = btStatus.Detail },
                microphone = new { isAvailable = micStatus.IsAvailable, isEnabled = micStatus.IsEnabled, isMuted = !micStatus.IsEnabled, statusLabel = micStatus.StatusLabel },
                camera = new { isAvailable = camStatus.IsAvailable, isEnabled = camStatus.IsEnabled, statusLabel = camStatus.StatusLabel, detail = camStatus.Detail },
                volume = new { isAvailable = volStatus.IsAvailable, percentage = volumePct, isMuted = !volStatus.IsEnabled },
                brightness = new { isAvailable = brightStatus.IsAvailable, percentage = brightStatus.CurrentPercentage, statusLabel = brightStatus.StatusLabel, detail = brightStatus.Detail }
            };

            await SendSseEventAsync(writer, "controls_snapshot", JsonSerializer.Serialize(snapshot));
        }

        OrbitLogger.Info(LogCategory, "SSE controls subscriber connected; sending initial snapshot.");
        _sseSubscribers.TryAdd(writer, 0);

        try
        {
            while (!ct.IsCancellationRequested && _isRunning)
            {
                await Task.Delay(15000, ct);
                await writer.WriteLineAsync(": ping");
                await writer.FlushAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"SSE client disconnected: {ex.Message}");
        }
        finally
        {
            _sseSubscribers.TryRemove(writer, out _);
            OrbitLogger.Info(LogCategory, "SSE controls subscriber removed.");
        }
    }

    private static async Task WriteResponseAsync(StreamWriter writer, int statusCode, string jsonContent)
    {
        string statusText = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "Error"
        };

        byte[] utf8Bytes = Encoding.UTF8.GetBytes(jsonContent);
        await writer.WriteLineAsync($"HTTP/1.1 {statusCode} {statusText}");
        await writer.WriteLineAsync("Content-Type: application/json; charset=utf-8");
        await writer.WriteLineAsync($"Content-Length: {utf8Bytes.Length}");
        await writer.WriteLineAsync("Access-Control-Allow-Origin: *");
        await writer.WriteLineAsync("Connection: close");
        await writer.WriteLineAsync();
        await writer.WriteAsync(jsonContent);
        await writer.FlushAsync();
    }

    private async Task StartUdpDiscoveryResponderAsync(CancellationToken ct)
    {
        try
        {
            _udpDiscovery = new UdpClient(8766);
            _udpDiscovery.EnableBroadcast = true;
            OrbitLogger.Info(LogCategory, "UDP Discovery responder listening on port 8766");

            while (!ct.IsCancellationRequested && _isRunning)
            {
                var result = await _udpDiscovery.ReceiveAsync(ct);
                string message = Encoding.UTF8.GetString(result.Buffer);

                if (message.StartsWith("ORBIT_DISCOVERY_PROBE"))
                {
                    // Respond with server endpoint details
                    string localIp = ResolveLocalIpAddress();
                    string response = $"ORBIT_DISCOVERY_RESP|{Environment.MachineName}|{localIp}|{_port}|{Environment.MachineName}";
                    byte[] responseBytes = Encoding.UTF8.GetBytes(response);
                    await _udpDiscovery.SendAsync(responseBytes, responseBytes.Length, result.RemoteEndPoint);
                    OrbitLogger.Info(LogCategory, $"Responded to discovery probe from {result.RemoteEndPoint}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_isRunning)
            {
                OrbitLogger.Warn(LogCategory, $"UDP discovery listener stopped: {ex.Message}");
            }
        }
    }

    private async Task HandleTrackpadInputAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_trackpadInputService == null || string.IsNullOrWhiteSpace(body))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Empty trackpad payload or service unavailable\"}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            // Batch support
            if (root.TryGetProperty("events", out var eventsArray) && eventsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in eventsArray.EnumerateArray())
                {
                    ProcessSingleTrackpadEvent(element);
                }
            }
            else
            {
                ProcessSingleTrackpadEvent(root);
            }

            await WriteResponseAsync(writer, 200, "{\"status\":\"ok\"}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to process trackpad input: {ex.Message}");
            await WriteResponseAsync(writer, 400, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private void ProcessSingleTrackpadEvent(JsonElement element)
    {
        if (_trackpadInputService == null) return;

        string action = "";
        if (element.TryGetProperty("action", out var actionProp))
            action = actionProp.GetString() ?? "";
        else if (element.TryGetProperty("type", out var typeProp))
            action = typeProp.GetString() ?? "";

        switch (action.ToLowerInvariant())
        {
            case "move":
                int dx = element.TryGetProperty("dx", out var dxP) ? dxP.GetInt32() : 0;
                int dy = element.TryGetProperty("dy", out var dyP) ? dyP.GetInt32() : 0;
                _trackpadInputService.HandleMouseMove(dx, dy);
                break;

            case "button":
            case "click":
                string btnStr = element.TryGetProperty("button", out var btnP) ? btnP.GetString() ?? "left" : "left";
                string stateStr = element.TryGetProperty("state", out var stP) ? stP.GetString() ?? "down" : "down";
                var btn = btnStr.ToLowerInvariant() switch
                {
                    "right" => TrackpadMouseButton.Right,
                    "middle" => TrackpadMouseButton.Middle,
                    _ => TrackpadMouseButton.Left
                };
                var state = stateStr.ToLowerInvariant() == "up" ? TrackpadButtonState.Up : TrackpadButtonState.Down;
                _trackpadInputService.HandleMouseButton(btn, state);
                break;

            case "scroll":
                int scrollX = element.TryGetProperty("dx", out var sxP) ? sxP.GetInt32() : 0;
                int scrollY = element.TryGetProperty("dy", out var syP) ? syP.GetInt32() : 0;
                _trackpadInputService.HandleScroll(scrollX, scrollY);
                break;

            case "zoom":
            case "pinch":
                double zoomDelta = element.TryGetProperty("delta", out var zP) ? zP.GetDouble() : 0.0;
                _trackpadInputService.HandleZoom(zoomDelta);
                break;

            case "release_all":
            case "release":
                _trackpadInputService.ReleaseHeldButtons();
                break;
        }
    }

    private async Task HandleTrackpadReleaseAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        _trackpadInputService?.ReleaseHeldButtons();
        await WriteResponseAsync(writer, 200, "{\"status\":\"released\"}");
    }

    private async Task HandleRemotePcStartAsync(string body, string? authHeader, StreamWriter writer)
    {
        OrbitLogger.Info(LogCategory, "POST /api/mobile/remotepc/start received.");
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_remotePcSessionManager == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"Remote PC service unavailable\"}");
            return;
        }

        var profile = Orbit.Services.Mobile.RemotePc.RemotePcQualityProfile.Balanced1080p30;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("quality", out var qProp))
                {
                    string q = (qProp.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                    if (q == "lightweight" || q == "720p")
                        profile = Orbit.Services.Mobile.RemotePc.RemotePcQualityProfile.Lightweight720p30;
                    else if (q == "high" || q == "60fps")
                        profile = Orbit.Services.Mobile.RemotePc.RemotePcQualityProfile.High1080p60;
                }
            }
            catch { }
        }

        var session = _remotePcSessionManager.StartSession(profile);
        if (session == null)
        {
            await WriteResponseAsync(writer, 500, "{\"error\":\"Failed to start Remote PC capture/encoder session\"}");
            return;
        }

        string responseJson = JsonSerializer.Serialize(new
        {
            status = "started",
            sessionId = session.SessionId,
            streamPort = session.StreamPort,
            width = session.Width,
            height = session.Height,
            fps = session.TargetFps,
            codec = session.Codec,
            hardwareAccelerated = session.IsHardwareAccelerated
        });
        await WriteResponseAsync(writer, 200, responseJson);
    }

    private async Task HandleRemotePcStopAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        _remotePcSessionManager?.StopSession();
        await WriteResponseAsync(writer, 200, "{\"status\":\"stopped\"}");
    }

    private static async Task BroadcastVoiceSseEventAsync(string eventName, string dataJson)
    {
        foreach (var (sub, _) in _voiceSseSubscribers)
        {
            try
            {
                await sub.WriteLineAsync($"event: {eventName}");
                await sub.WriteLineAsync($"data: {dataJson}");
                await sub.WriteLineAsync();
                await sub.FlushAsync();
            }
            catch
            {
                _voiceSseSubscribers.TryRemove(sub, out _);
            }
        }
    }

    private static bool IsLanIpAddress(string remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp)) return false;
        if (!IPAddress.TryParse(remoteIp, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        }

        return false;
    }

    private bool ValidateVoiceRequest(string? authHeader, string remoteIp, out string deviceId, out string err, out int statusCode)
    {
        deviceId = string.Empty;
        if (!IsLanIpAddress(remoteIp))
        {
            err = "Voice endpoint is restricted to local LAN.";
            statusCode = 403;
            return false;
        }

        if (!ValidateRequestAuthAndSession(authHeader, out err, out statusCode))
        {
            return false;
        }

        // Strict token verification for voice: require an actual paired AuthToken (never DeviceId fallback)
        string incomingToken = !string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader[7..].Trim()
            : (authHeader ?? string.Empty).Trim();

        var active = _connectionManager.ActiveDevice;
        if (active == null || string.IsNullOrWhiteSpace(active.AuthToken) ||
            !string.Equals(incomingToken, active.AuthToken, StringComparison.Ordinal))
        {
            err = "Unauthorized voice token";
            statusCode = 401;
            return false;
        }

        deviceId = active.DeviceId;
        return true;
    }

    private async Task HandleVoiceEventAsync(string body, string? authHeader, string remoteIp, StreamWriter writer)
    {
        if (!ValidateVoiceRequest(authHeader, remoteIp, out var deviceId, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileVoiceService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"Mobile voice service unavailable\"}");
            return;
        }

        var result = _mobileVoiceService.ProcessEvent(body, deviceId);
        int status = result.Accepted ? 200 : (result.Status == "rate_limited" ? 429 : 400);
        await WriteResponseAsync(writer, status, JsonSerializer.Serialize(result));
    }

    private async Task HandleVoiceSubmitAsync(string body, string? authHeader, string remoteIp, StreamWriter writer)
    {
        if (!ValidateVoiceRequest(authHeader, remoteIp, out var deviceId, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileVoiceService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"Mobile voice service unavailable\"}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string sessionId = root.TryGetProperty("sessionId", out var sProp) ? sProp.GetString() ?? "" : "";
            string requestId = root.TryGetProperty("requestId", out var rProp) ? rProp.GetString() ?? "" : "";
            string utterance = root.TryGetProperty("utterance", out var uProp) ? uProp.GetString() ?? "" : "";

            var ack = await _mobileVoiceService.SubmitUtteranceAsync(sessionId, deviceId, requestId, utterance).ConfigureAwait(false);
            await WriteResponseAsync(writer, ack.Accepted ? 202 : 400, JsonSerializer.Serialize(ack));
        }
        catch (JsonException)
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Malformed JSON\"}");
        }
    }

    private async Task HandleVoiceCancelAsync(string body, string? authHeader, string remoteIp, StreamWriter writer)
    {
        if (!ValidateVoiceRequest(authHeader, remoteIp, out var deviceId, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileVoiceService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"Mobile voice service unavailable\"}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            string requestId = doc.RootElement.TryGetProperty("requestId", out var rProp) ? rProp.GetString() ?? "" : "";
            bool cancelled = _mobileVoiceService.CancelAiRequest(requestId, deviceId);
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { cancelled, requestId }));
        }
        catch (JsonException)
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Malformed JSON\"}");
        }
    }

    private async Task HandleGetVoiceEventsAsync(string? authHeader, string remoteIp, StreamWriter writer, CancellationToken ct)
    {
        if (!ValidateVoiceRequest(authHeader, remoteIp, out _, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        await writer.WriteLineAsync("HTTP/1.1 200 OK");
        await writer.WriteLineAsync("Content-Type: text/event-stream");
        await writer.WriteLineAsync("Cache-Control: no-cache");
        await writer.WriteLineAsync("Connection: keep-alive");
        await writer.WriteLineAsync();
        await writer.FlushAsync();

        _voiceSseSubscribers.TryAdd(writer, 0);
        try
        {
            await SendSseEventAsync(writer, "connected", "{\"status\":\"ok\"}");
            while (!ct.IsCancellationRequested && _isRunning)
            {
                await Task.Delay(15000, ct);
                await writer.WriteLineAsync(": keepalive");
                await writer.WriteLineAsync();
                await writer.FlushAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            _voiceSseSubscribers.TryRemove(writer, out _);
        }
    }

    private async Task HandleGetSystemStatsAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_systemMonitorService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"SystemMonitorService is unavailable\"}");
            return;
        }

        try
        {
            _systemMonitorService.StartMonitoring();
            var metrics = _systemMonitorService.GetCurrentMetrics();

            var payload = new
            {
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
                timestampMs = metrics.TimestampMs
            };

            string json = JsonSerializer.Serialize(payload);
            await WriteResponseAsync(writer, 200, json);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to deliver system stats: {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    #region Mobile AI Handlers (Antigravity CLI ACP)

    private async Task HandleGetAiStatusAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        try
        {
            var status = await _mobileAiService.GetStatusAsync();
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(status));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to retrieve AI status: {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleGetAiConversationsAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        try
        {
            var list = await _mobileAiService.GetConversationsAsync();
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(list));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to list AI conversations: {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleCreateAiConversationAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        string? title = null;
        string? conversationId = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("title", out var tProp))
                {
                    title = tProp.GetString();
                }
                if (doc.RootElement.TryGetProperty("id", out var idProp))
                {
                    conversationId = idProp.GetString();
                }
                else if (doc.RootElement.TryGetProperty("conversationId", out var cProp))
                {
                    conversationId = cProp.GetString();
                }
            }
            catch { }
        }

        try
        {
            var conv = await _mobileAiService.CreateConversationAsync(title, origin: "Mobile", conversationId: conversationId);
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(conv));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to create AI conversation: {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleGetAiConversationByIdAsync(string conversationId, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        try
        {
            var conv = await _mobileAiService.GetConversationAsync(conversationId);
            if (conv == null)
            {
                await WriteResponseAsync(writer, 404, "{\"error\":\"Conversation not found\"}");
                return;
            }

            var messages = await _mobileAiService.GetMessagesAsync(conversationId);
            var payload = new
            {
                conversation = conv,
                messages = messages
            };

            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to retrieve conversation '{conversationId}': {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleRenameAiConversationAsync(string conversationId, string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        string title = "";
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("title", out var tProp))
                {
                    title = tProp.GetString()?.Trim() ?? "";
                }
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Title cannot be empty\"}");
            return;
        }

        try
        {
            var updated = await _mobileAiService.RenameConversationAsync(conversationId, title);
            if (updated == null)
            {
                await WriteResponseAsync(writer, 404, "{\"error\":\"Conversation not found\"}");
                return;
            }

            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(updated));
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to rename conversation '{conversationId}': {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleDeleteAiConversationAsync(string conversationId, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        try
        {
            await _mobileAiService.SoftDeleteConversationAsync(conversationId);
            await WriteResponseAsync(writer, 200, "{\"success\":true}");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to delete conversation '{conversationId}': {ex.Message}");
            await WriteResponseAsync(writer, 500, $"{{\"error\":\"{ex.Message}\"}}");
        }
    }

    private async Task HandleAiPromptStreamAsync(string body, string? authHeader, StreamWriter writer, CancellationToken ct)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        string conversationId = "";
        string prompt = "";
        string? userMessageId = null;
        string? assistantMessageId = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            conversationId = root.TryGetProperty("conversationId", out var cid) ? cid.GetString() ?? "" : "";
            prompt = root.TryGetProperty("prompt", out var p) ? p.GetString() ?? "" : "";
            if (root.TryGetProperty("userMessageId", out var umid)) userMessageId = umid.GetString();
            if (root.TryGetProperty("assistantMessageId", out var amid)) assistantMessageId = amid.GetString();
        }
        catch (Exception ex)
        {
            await WriteResponseAsync(writer, 400, $"{{\"error\":\"Invalid request payload: {ex.Message}\"}}");
            return;
        }

        if (string.IsNullOrWhiteSpace(conversationId))
        {
            conversationId = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Prompt cannot be empty\"}");
            return;
        }

        // Stream response directly as Server-Sent Events (SSE)
        await writer.WriteLineAsync("HTTP/1.1 200 OK");
        await writer.WriteLineAsync("Content-Type: text/event-stream; charset=utf-8");
        await writer.WriteLineAsync("Cache-Control: no-cache");
        await writer.WriteLineAsync("Connection: keep-alive");
        await writer.WriteLineAsync("Access-Control-Allow-Origin: *");
        await writer.WriteLineAsync();
        await writer.FlushAsync();

        try
        {
            await foreach (var aiEvent in _mobileAiService.StreamPromptAsync(conversationId, prompt, userMessageId, assistantMessageId, ct))
            {
                if (ct.IsCancellationRequested) break;
                string json = JsonSerializer.Serialize(aiEvent);
                await writer.WriteLineAsync($"event: {aiEvent.Type}");
                await writer.WriteLineAsync($"data: {json}");
                await writer.WriteLineAsync();
                await writer.FlushAsync();
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"AI Prompt streaming error: {ex.Message}");
        }
    }

    private async Task HandleAiEventsSseAsync(string? authHeader, StreamWriter writer, CancellationToken ct)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        await writer.WriteLineAsync("HTTP/1.1 200 OK");
        await writer.WriteLineAsync("Content-Type: text/event-stream; charset=utf-8");
        await writer.WriteLineAsync("Cache-Control: no-cache");
        await writer.WriteLineAsync("Connection: keep-alive");
        await writer.WriteLineAsync("Access-Control-Allow-Origin: *");
        await writer.WriteLineAsync();
        await writer.FlushAsync();

        _aiSseSubscribers.TryAdd(writer, 0);
        OrbitLogger.Info(LogCategory, "Mobile AI SSE event stream connected.");

        try
        {
            await writer.WriteLineAsync("event: connected");
            await writer.WriteLineAsync("data: {\"status\":\"ok\"}");
            await writer.WriteLineAsync();
            await writer.FlushAsync();

            while (!ct.IsCancellationRequested && _isRunning)
            {
                await Task.Delay(15000, ct);
                await writer.WriteLineAsync(": ping");
                await writer.WriteLineAsync();
                await writer.FlushAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"AI SSE connection ended: {ex.Message}");
        }
        finally
        {
            _aiSseSubscribers.TryRemove(writer, out _);
        }
    }

    private async Task HandleResolveAiPermissionAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        string requestId = "";
        string optionId = "";

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            requestId = root.TryGetProperty("requestId", out var rid) ? rid.GetString() ?? "" : "";
            optionId = root.TryGetProperty("optionId", out var oid) ? oid.GetString() ?? "" : "";
        }
        catch { }

        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(optionId))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Missing requestId or optionId\"}");
            return;
        }

        bool success = await _mobileAiService.ResolvePermissionAsync(requestId, optionId);
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { success }));
    }

    private async Task HandleSetAiPolicyAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        string policyStr = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("policy", out var pProp))
            {
                policyStr = pProp.GetString() ?? "";
            }
        }
        catch { }

        if (Enum.TryParse<MobilePermissionMode>(policyStr, ignoreCase: true, out var mode))
        {
            _mobileAiService.PermissionMode = mode;
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { success = true, policy = mode.ToString() }));
        }
        else
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Invalid policy mode. Use AutoApproveSafe, AlwaysAsk, or AutoApproveAll.\"}");
        }
    }

    private async Task HandleGetAiPolicyAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { policy = _mobileAiService.PermissionMode.ToString() }));
    }

    private async Task HandleCancelAiPromptAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        if (_mobileAiService == null)
        {
            await WriteResponseAsync(writer, 503, "{\"error\":\"MobileAiService is unavailable\"}");
            return;
        }

        string conversationId = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("conversationId", out var cid))
            {
                conversationId = cid.GetString() ?? "";
            }
        }
        catch { }

        _mobileAiService.CancelActiveGeneration(conversationId);
        await WriteResponseAsync(writer, 200, "{\"cancelled\":true}");
    }

    #endregion

    #region File Transfer Handlers

    private async Task HandleFileChunkUploadAsync(
        string path,
        Dictionary<string, string> headers,
        string? authHeader,
        byte[] leftoverBytes,
        NetworkStream stream,
        int contentLength,
        StreamWriter writer,
        CancellationToken ct)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        string? transferId = null;
        int chunkIndex = 0;
        string? chunkSha256 = null;

        if (headers.TryGetValue("x-orbit-transfer-id", out var tId)) transferId = tId;
        if (headers.TryGetValue("x-orbit-chunk-index", out var cIdxStr) && int.TryParse(cIdxStr, out var cIdx)) chunkIndex = cIdx;
        if (headers.TryGetValue("x-orbit-chunk-sha256", out var cHash)) chunkSha256 = cHash;

        var qParams = ParseQuery(path);
        if (string.IsNullOrWhiteSpace(transferId) && qParams.TryGetValue("transferId", out var qTId)) transferId = qTId;
        if (chunkIndex == 0 && qParams.TryGetValue("chunkIndex", out var qCIdx) && int.TryParse(qCIdx, out var parsedIdx)) chunkIndex = parsedIdx;
        if (string.IsNullOrWhiteSpace(chunkSha256) && qParams.TryGetValue("chunkSha256", out var qHash)) chunkSha256 = qHash;

        if (string.IsNullOrWhiteSpace(transferId))
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Missing transferId\"}");
            return;
        }

        bool written = await _fileTransferService.WriteChunkAsync(
            transferId,
            chunkIndex,
            leftoverBytes,
            stream,
            contentLength,
            chunkSha256,
            ct);

        if (!written)
        {
            await WriteResponseAsync(writer, 400, "{\"error\":\"Failed to write chunk or hash mismatch\"}");
            return;
        }

        var response = new
        {
            success = true,
            transferId = transferId,
            chunkIndex = chunkIndex,
            receivedBytes = contentLength
        };
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleFileInitAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string transferId = root.TryGetProperty("transferId", out var tProp) ? tProp.GetString() ?? "" : "";
            string fileName = root.TryGetProperty("fileName", out var fProp) ? fProp.GetString() ?? "" : "";
            long fileSize = root.TryGetProperty("fileSize", out var sProp) ? sProp.GetInt64() : 0;
            string mimeType = root.TryGetProperty("mimeType", out var mProp) ? mProp.GetString() ?? "application/octet-stream" : "application/octet-stream";
            int totalChunks = root.TryGetProperty("totalChunks", out var cProp) ? cProp.GetInt32() : 1;
            int chunkSize = root.TryGetProperty("chunkSize", out var kProp) ? kProp.GetInt32() : 1048576;
            string sha256 = root.TryGetProperty("sha256", out var hProp) ? hProp.GetString() ?? "" : "";

            var result = await _fileTransferService.InitializeTransferAsync(transferId, fileName, fileSize, mimeType, totalChunks, chunkSize, sha256);
            if (!result.Success)
            {
                await WriteResponseAsync(writer, 400, JsonSerializer.Serialize(new { error = result.ErrorMessage ?? "Failed to initialize transfer" }));
                return;
            }

            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(result));
        }
        catch (Exception ex)
        {
            await WriteResponseAsync(writer, 400, $"{{\"error\":\"Invalid request: {ex.Message}\"}}");
        }
    }

    private async Task HandleFileCompleteAsync(string body, string? authHeader, StreamWriter writer, CancellationToken ct)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string transferId = root.TryGetProperty("transferId", out var tProp) ? tProp.GetString() ?? "" : "";
            string sha256 = root.TryGetProperty("sha256", out var hProp) ? hProp.GetString() ?? "" : "";

            var item = await _fileTransferService.CompleteTransferAsync(transferId, sha256, ct);
            if (item == null)
            {
                await WriteResponseAsync(writer, 400, "{\"error\":\"Transfer completion failed or checksum mismatch\"}");
                return;
            }

            var response = new
            {
                success = true,
                file = new
                {
                    id = item.Id,
                    fileName = item.FileName,
                    fileSize = item.FileSize,
                    formattedSize = item.FormattedSize,
                    mimeType = item.MimeType,
                    receivedAt = item.ReceivedAt.ToString("o"),
                    category = item.FileCategory
                }
            };
            await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
        }
        catch (Exception ex)
        {
            await WriteResponseAsync(writer, 400, $"{{\"error\":\"Invalid request: {ex.Message}\"}}");
        }
    }

    private async Task HandleFileCancelAsync(string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            string transferId = doc.RootElement.TryGetProperty("transferId", out var tProp) ? tProp.GetString() ?? "" : "";
            await _fileTransferService.CancelTransferAsync(transferId);
            await WriteResponseAsync(writer, 200, "{\"success\":true}");
        }
        catch
        {
            await WriteResponseAsync(writer, 200, "{\"success\":true}");
        }
    }

    private async Task HandleFileListAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        var files = _fileTransferService.GetReceivedFiles().Select(f => new
        {
            id = f.Id,
            fileName = f.FileName,
            fileSize = f.FileSize,
            formattedSize = f.FormattedSize,
            mimeType = f.MimeType,
            receivedAt = f.ReceivedAt.ToString("o"),
            receivedTimeAgo = f.ReceivedTimeAgo,
            category = f.FileCategory
        }).ToList();

        var response = new
        {
            success = true,
            files = files
        };
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(response));
    }

    private async Task HandleFileDeleteAsync(string path, string body, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        string fileId = string.Empty;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("id", out var idProp) || doc.RootElement.TryGetProperty("fileId", out idProp))
                {
                    fileId = idProp.GetString() ?? "";
                }
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(fileId))
        {
            var qParams = ParseQuery(path);
            if (qParams.TryGetValue("id", out var qId)) fileId = qId;
            else if (qParams.TryGetValue("fileId", out var qFId)) fileId = qFId;
        }

        bool deleted = await _fileTransferService.DeleteFileAsync(fileId);
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { success = deleted }));
    }

    private async Task HandleFileDeleteByIdAsync(string id, string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        bool deleted = await _fileTransferService.DeleteFileAsync(id);
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { success = deleted }));
    }

    private async Task HandleFileClearAllAsync(string? authHeader, StreamWriter writer)
    {
        if (!ValidateRequestAuthAndSession(authHeader, out var err, out var code))
        {
            await WriteResponseAsync(writer, code, $"{{\"error\":\"{err}\"}}");
            return;
        }

        int cleared = await _fileTransferService.ClearAllFilesAsync();
        await WriteResponseAsync(writer, 200, JsonSerializer.Serialize(new { success = true, count = cleared }));
    }

    private static Dictionary<string, string> ParseQuery(string path)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = path.IndexOf('?');
        if (qIdx >= 0 && qIdx < path.Length - 1)
        {
            string qs = path[(qIdx + 1)..];
            foreach (var part in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    dict[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
                }
            }
        }
        return dict;
    }

    #endregion

    private static string ResolveLocalIpAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endPoint)
            {
                return endPoint.Address.ToString();
            }
        }
        catch { }
        return "127.0.0.1";
    }

    public void Dispose()
    {
        Stop();
    }
}
