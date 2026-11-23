using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.UI.Panels;
using Xunit;

namespace Orbit.Tests;

public class MobileIntegrationTests
{
    [Fact]
    public void PairingQrService_GeneratesVersionedTemporaryPayload()
    {
        var qrService = new PairingQrService();
        var session = new MobilePairingSession
        {
            SessionId = "test-session-123",
            Nonce = "nonce-abc",
            EndpointUrl = "http://192.168.1.50:8765/api/mobile/pair",
            Fingerprint = "fingerprint-xyz",
            ExpiresAt = DateTime.UtcNow.AddMinutes(2)
        };

        var json = qrService.GeneratePayloadJson(session);
        Assert.False(string.IsNullOrWhiteSpace(json));

        // Verify JSON content & versioned structure
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var version = root.TryGetProperty("v", out var v) ? v.GetInt32() : root.GetProperty("Version").GetInt32();
        var sessionId = root.TryGetProperty("s", out var s) ? s.GetString() : root.GetProperty("SessionId").GetString();
        var endpoint = root.TryGetProperty("ep", out var ep) ? ep.GetString() : root.GetProperty("Endpoint").GetString();
        var nonce = root.TryGetProperty("n", out var n) ? n.GetString() : root.GetProperty("Nonce").GetString();
        var fingerprint = root.TryGetProperty("fp", out var fp) ? fp.GetString() : root.GetProperty("Fingerprint").GetString();

        Assert.Equal(1, version);
        Assert.Equal("test-session-123", sessionId);
        Assert.Equal("http://192.168.1.50:8765/api/mobile/pair", endpoint);
        Assert.Equal("nonce-abc", nonce);
        Assert.Equal("fingerprint-xyz", fingerprint);

        // Ensure no permanent private keys or credentials are included
        Assert.False(root.TryGetProperty("PrivateKey", out _));
        Assert.False(root.TryGetProperty("Password", out _));
        Assert.False(root.TryGetProperty("SecretKey", out _));
    }

    [Fact]
    public void PairingQrService_GeneratesValidImageSource()
    {
        var qrService = new PairingQrService();
        var session = new MobilePairingSession
        {
            SessionId = "img-test-456",
            Nonce = "nonce-123",
            EndpointUrl = "http://127.0.0.1:8765/api/mobile/pair",
            Fingerprint = "fp-abc"
        };

        var image = qrService.GenerateQrImage(session, 200);
        Assert.NotNull(image);
        Assert.True(image.Width > 0);
        Assert.True(image.Height > 0);
    }

    [Fact]
    public void PairedDeviceRepository_ManagesDevicesCorrectly()
    {
        var repo = new PairedDeviceRepository();

        var testDevice = new MobileDevice
        {
            DeviceId = "test-dev-1",
            DeviceName = "Test Pixel Phone",
            DeviceModel = "Pixel 8",
            OsVersion = "Android 14",
            AppVersion = "ORBIT Mobile v0.1.0",
            IsOnline = true,
            LastConnected = DateTime.UtcNow
        };

        repo.SaveDevice(testDevice);

        var retrieved = repo.GetDevice("test-dev-1");
        Assert.NotNull(retrieved);
        Assert.Equal("Test Pixel Phone", retrieved.DeviceName);

        repo.UpdateDeviceStatus("test-dev-1", false, "Offline");
        var updated = repo.GetDevice("test-dev-1");
        Assert.NotNull(updated);
        Assert.False(updated.IsOnline);
        Assert.Equal("Offline", updated.LastKnownStatus);

        repo.RemoveDevice("test-dev-1");
        Assert.Null(repo.GetDevice("test-dev-1"));
    }

    [Fact]
    public void MobileDeviceInfoService_ProvidesReadOnlyTelemetryAndInvalidation()
    {
        var service = new MobileDeviceInfoService();
        var telemetry = service.CurrentTelemetry;

        Assert.NotNull(telemetry);
        Assert.Equal(0, telemetry.BatteryPercent);
        Assert.False(telemetry.WifiConnected);
        Assert.Null(telemetry.WifiSsid);
        Assert.False(telemetry.BluetoothConnected);
        Assert.True(service.IsTelemetryStale);

        bool updatedEventFired = false;
        service.TelemetryUpdated += t => updatedEventFired = true;

        service.UpdateTelemetry(new MobileTelemetry
        {
            BatteryPercent = 85,
            WifiConnected = true,
            WifiSsid = "Home_Wifi",
            BluetoothConnected = false
        });

        Assert.True(updatedEventFired);
        Assert.False(service.IsTelemetryStale);
        Assert.Equal(85, service.CurrentTelemetry.BatteryPercent);
        Assert.Equal("Home_Wifi", service.CurrentTelemetry.WifiSsid);

        // Invalidate telemetry
        bool invalidatedEventFired = false;
        service.TelemetryUpdated += t => invalidatedEventFired = true;
        service.InvalidateTelemetry();

        Assert.True(invalidatedEventFired);
        Assert.True(service.IsTelemetryStale);
        // Historical values preserved
        Assert.Equal(85, service.CurrentTelemetry.BatteryPercent);
        Assert.Equal("Home_Wifi", service.CurrentTelemetry.WifiSsid);
        // Live flags cleared
        Assert.False(service.CurrentTelemetry.WifiConnected);
        Assert.False(service.CurrentTelemetry.IsCharging);
        Assert.Equal("Offline", service.CurrentTelemetry.BatteryStatusText);
    }

    [Fact]
    public void MobileClipboardService_ManagesHistoryAndTypes()
    {
        var service = new MobileClipboardService();
        service.ClearHistory();
        Assert.Empty(service.GetHistory());

        service.AddItem(new MobileClipboardItem
        {
            Id = "item-text",
            Type = MobileClipboardType.Text,
            TextContent = "Hello from Android",
            Timestamp = DateTime.UtcNow
        });

        service.AddItem(new MobileClipboardItem
        {
            Id = "item-url",
            Type = MobileClipboardType.Url,
            UrlContent = "https://github.com/orbit-project",
            Timestamp = DateTime.UtcNow
        });

        service.AddItem(new MobileClipboardItem
        {
            Id = "item-img",
            Type = MobileClipboardType.Image,
            ImageFileName = "photo.jpg",
            Timestamp = DateTime.UtcNow
        });

        var history = service.GetHistory();
        Assert.Equal(3, history.Count);
        Assert.Equal(MobileClipboardType.Image, history[0].Type);
        Assert.Equal(MobileClipboardType.Url, history[1].Type);
        Assert.Equal(MobileClipboardType.Text, history[2].Type);

        service.ClearHistory();
        Assert.Empty(service.GetHistory());
    }

    [Fact]
    public async Task MobilePairingService_FullApprovalWorkflow()
    {
        var repo = new PairedDeviceRepository();
        var pairing = new MobilePairingService(repo);

        var session = await pairing.StartNewPairingSessionAsync();
        Assert.NotNull(session);
        Assert.Equal(PairingState.WaitingForScan, pairing.CurrentState);

        // Incoming pairing request from phone over LAN
        var requestTask = pairing.RequestIncomingPairingAsync(new IncomingPairingRequest
        {
            RequestId = "req-123",
            SessionId = session.SessionId,
            DeviceName = "Pixel 8 Pro",
            DeviceModel = "Google Pixel 8 Pro",
            IpAddress = "192.168.1.155"
        });

        Assert.Equal(PairingState.ApprovalRequired, pairing.CurrentState);
        Assert.NotNull(pairing.PendingRequest);
        Assert.Equal("Pixel 8 Pro", pairing.PendingRequest.DeviceName);

        // Explicit user approval
        await pairing.ApproveIncomingRequestAsync("req-123");
        bool approved = await requestTask;
        Assert.True(approved);

        Assert.Equal(PairingState.PairingSuccessful, pairing.CurrentState);
        Assert.Null(pairing.PendingRequest);
    }

    [Fact]
    public void StartupState_DoesNotAssumePairedDeviceIsConnected()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);

        var testDev = new MobileDevice
        {
            DeviceId = "startup-test-phone",
            DeviceName = "Saved Offline Phone",
            DeviceModel = "Pixel 8",
            IsOnline = true, // Saved as online in disk file
            LastKnownStatus = "Online"
        };
        repo.SaveDevice(testDev);

        using var manager = new MobileConnectionManager(repo, info, pairing);

        // A saved device must NOT be considered online or connected on startup
        Assert.False(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Disconnected, manager.ConnectionState);
        Assert.NotNull(manager.ActiveDevice);
        Assert.False(manager.ActiveDevice.IsOnline);
        Assert.Equal("Offline", manager.ActiveDevice.LastKnownStatus);
        Assert.True(info.IsTelemetryStale);

        // Cleanup
        manager.ForgetDevice("startup-test-phone");
    }

    [Fact]
    public async Task MobileConnectionManager_ConnectionAndDisconnectionHandling()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var testDev = new MobileDevice
        {
            DeviceId = "unit-test-phone",
            DeviceName = "Unit Test Phone",
            DeviceModel = "Pixel 8",
            IsOnline = false,
            LastKnownStatus = "Offline"
        };
        repo.SaveDevice(testDev);

        // Direct Connect through SetConnectedDevice (e.g. after pairing/handshake)
        manager.SetConnectedDevice(testDev);
        Assert.True(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Connected, manager.ConnectionState);
        Assert.NotNull(manager.ActiveDevice);
        Assert.Equal("Unit Test Phone", manager.ActiveDevice.DeviceName);
        Assert.True(manager.ActiveDevice.IsOnline);
        Assert.NotNull(manager.CurrentSessionId);
        Assert.True(manager.CurrentSessionEpoch > 0);

        // Disconnect: preserves paired registration but invalidates live connection
        await manager.DisconnectAsync();
        Assert.False(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Disconnected, manager.ConnectionState);
        Assert.NotNull(repo.GetDevice("unit-test-phone"));
        Assert.Equal("Offline", repo.GetDevice("unit-test-phone")?.LastKnownStatus);
        Assert.Null(manager.CurrentSessionId);
        Assert.True(info.IsTelemetryStale);

        // Cleanup
        manager.ForgetDevice("unit-test-phone");
        Assert.Null(repo.GetDevice("unit-test-phone"));
    }

    [Fact]
    public async Task MobileLanServer_HandlesPingAndActiveTelemetry()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var clipboard = new MobileClipboardService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var activeDev = new MobileDevice
        {
            DeviceId = "active-test-dev",
            DeviceName = "Active Dev",
            DeviceModel = "CPH2519",
            IpAddress = "127.0.0.1",
            ReceiverPort = 8799,
            AuthToken = "secret-token-123",
            IsOnline = true
        };
        repo.SaveDevice(activeDev);
        manager.SetConnectedDevice(activeDev);

        int testPort = 8789;
        using var server = new MobileLanServer(pairing, info, clipboard, manager, repo);
        server.Start(testPort);
        Assert.True(server.IsRunning);

        using var http = new HttpClient();
        
        // 1. Test Ping endpoint
        var pingResp = await http.GetAsync($"http://127.0.0.1:{testPort}/api/mobile/ping");
        Assert.True(pingResp.IsSuccessStatusCode);
        var pingBody = await pingResp.Content.ReadAsStringAsync();
        Assert.Contains("pong", pingBody);

        // 2. Test Telemetry endpoint with authenticated session
        var telemetryJson = JsonSerializer.Serialize(new
        {
            clientDeviceId = "active-test-dev",
            authToken = "secret-token-123",
            batteryPercent = 88,
            isCharging = true,
            wifiConnected = true,
            wifiSsid = "Test_WiFi_5G",
            bluetoothConnected = true,
            usedStorageGb = 32.5,
            totalStorageGb = 128.0
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{testPort}/api/mobile/telemetry");
        request.Content = new StringContent(telemetryJson, System.Text.Encoding.UTF8, "application/json");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-token-123");
        var telemetryResp = await http.SendAsync(request);
        Assert.True(telemetryResp.IsSuccessStatusCode);
        Assert.False(info.IsTelemetryStale);
        Assert.Equal(88, info.CurrentTelemetry.BatteryPercent);
        Assert.True(info.CurrentTelemetry.IsCharging);
        Assert.Equal("Test_WiFi_5G", info.CurrentTelemetry.WifiSsid);

        server.Stop();
        manager.ForgetDevice("active-test-dev");
    }

    [Fact]
    public async Task MobileLanServer_RejectsStaleTelemetry_WhenDisconnected()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var clipboard = new MobileClipboardService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        int testPort = 8795;
        using var server = new MobileLanServer(pairing, info, clipboard, manager, repo);
        server.Start(testPort);

        // Ensure manager is Disconnected
        await manager.DisconnectAsync();
        Assert.False(manager.IsConnected);

        using var http = new HttpClient();
        var telemetryJson = JsonSerializer.Serialize(new
        {
            clientDeviceId = "stale-phone",
            batteryPercent = 99,
            isCharging = true,
            wifiConnected = true
        });

        var telemetryContent = new StringContent(telemetryJson, System.Text.Encoding.UTF8, "application/json");
        var resp = await http.PostAsync($"http://127.0.0.1:{testPort}/api/mobile/telemetry", telemetryContent);

        // Must reject stale telemetry with 409 Conflict
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);
        // Current telemetry must NOT be updated
        Assert.NotEqual(99, info.CurrentTelemetry.BatteryPercent);

        server.Stop();
    }

    [Fact]
    public async Task MobileLanServer_HandlesBidirectionalClipboardHistory()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var clipboard = new MobileClipboardService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        int testPort = 8792;
        using var server = new MobileLanServer(pairing, info, clipboard, manager, repo);
        server.Start(testPort);

        // 1. Add Windows-originated item
        clipboard.AddItem(new MobileClipboardItem
        {
            Id = "win-item-1",
            Type = MobileClipboardType.Text,
            TextContent = "Hello from Windows clipboard",
            DeviceOrigin = "Windows",
            Timestamp = DateTime.UtcNow
        });

        // 2. Fetch history via GET /api/mobile/clipboard/history
        using var http = new HttpClient();
        var resp = await http.GetAsync($"http://127.0.0.1:{testPort}/api/mobile/clipboard/history");
        Assert.True(resp.IsSuccessStatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        var items = root.GetProperty("items");
        Assert.True(items.GetArrayLength() >= 1);
        Assert.Equal("Hello from Windows clipboard", items[0].GetProperty("content").GetString());
        Assert.Equal("Windows", items[0].GetProperty("origin").GetString());

        // 3. Test Echo Prevention: Record incoming phone item and verify echo flag
        clipboard.RecordIncomingFromPhone("TextFromPhone");
        Assert.True(clipboard.IsLastReceivedFromPhone("TextFromPhone"));
        Assert.False(clipboard.IsLastReceivedFromPhone("DifferentText"));

        // 4. Test Duplicate Prevention: Record sent item and verify duplicate flag
        clipboard.RecordSentToPhone("TextToPhone");
        Assert.True(clipboard.IsLastSentToPhone("TextToPhone"));
        Assert.False(clipboard.IsLastSentToPhone("AnotherText"));

        server.Stop();
    }

    [Fact]
    public async Task Disconnection_PreservesHistoricalClipboardAndDeviceRegistration()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var clipboard = new MobileClipboardService();
        clipboard.ClearHistory();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var dev = new MobileDevice
        {
            DeviceId = "preservation-dev",
            DeviceName = "OPPO CPH2519",
            DeviceModel = "CPH2519",
            IsOnline = true
        };
        repo.SaveDevice(dev);
        manager.SetConnectedDevice(dev);

        clipboard.AddItem(new MobileClipboardItem
        {
            Id = "clip-1",
            TextContent = "Persistent note",
            Timestamp = DateTime.UtcNow
        });

        // Disconnect
        await manager.DisconnectAsync();

        // Paired device record still exists in repository
        var preservedDev = repo.GetDevice("preservation-dev");
        Assert.NotNull(preservedDev);
        Assert.Equal("OPPO CPH2519", preservedDev.DeviceName);
        Assert.False(preservedDev.IsOnline);

        // Clipboard history is still completely intact
        var preservedHistory = clipboard.GetHistory();
        Assert.Single(preservedHistory);
        Assert.Equal("Persistent note", preservedHistory[0].TextContent);

        // Telemetry is marked stale
        Assert.True(info.IsTelemetryStale);

        // Cleanup
        manager.ForgetDevice("preservation-dev");
    }

    [Fact]
    public async Task ExplicitDisconnect_TransitionsToDisconnectedImmediately()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var dev = new MobileDevice
        {
            DeviceId = "explicit-disc-dev",
            DeviceName = "Test Phone",
            DeviceModel = "CPH2519",
            IsOnline = true
        };
        repo.SaveDevice(dev);
        manager.SetConnectedDevice(dev);

        Assert.True(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Connected, manager.ConnectionState);

        info.UpdateTelemetry(new MobileTelemetry
        {
            BatteryPercent = 92,
            WifiConnected = true,
            WifiSsid = "Orbit_WiFi"
        });
        Assert.False(info.IsTelemetryStale);

        // Explicit disconnect
        await manager.DisconnectAsync();

        Assert.False(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Disconnected, manager.ConnectionState);
        Assert.True(info.IsTelemetryStale);
        Assert.Equal("Offline", info.CurrentTelemetry.BatteryStatusText);
        Assert.Equal(92, info.CurrentTelemetry.BatteryPercent); // Historical value retained

        manager.ForgetDevice("explicit-disc-dev");
    }

    [Fact]
    public void Reconnection_RestoresConnectedStateAndFreshTelemetry()
    {
        var repo = new PairedDeviceRepository();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var dev = new MobileDevice
        {
            DeviceId = "reconn-dev",
            DeviceName = "Test Phone",
            DeviceModel = "CPH2519",
            IsOnline = false
        };
        repo.SaveDevice(dev);

        // Telemetry starts stale
        Assert.True(info.IsTelemetryStale);

        // Reconnect device
        manager.SetConnectedDevice(dev);

        Assert.True(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Connected, manager.ConnectionState);
        Assert.NotNull(manager.CurrentSessionId);

        // Fresh telemetry arriving replaces stale state
        info.UpdateTelemetry(new MobileTelemetry
        {
            BatteryPercent = 95,
            IsCharging = true,
            WifiConnected = true,
            WifiSsid = "Fresh_WiFi",
            BluetoothConnected = true
        });

        Assert.False(info.IsTelemetryStale);
        Assert.Equal(95, info.CurrentTelemetry.BatteryPercent);
        Assert.True(info.CurrentTelemetry.IsCharging);
        Assert.Equal("Fresh_WiFi", info.CurrentTelemetry.WifiSsid);

        manager.ForgetDevice("reconn-dev");
    }

    [Fact]
    public async Task ControlsEndpoints_WhenDisconnected_Returns409()
    {
        int testPort = 19101;
        var repo = new PairedDeviceRepository();
        var pairing = new MobilePairingService(repo);
        var info = new MobileDeviceInfoService();
        var clipboard = new MobileClipboardService();
        using var manager = new MobileConnectionManager(repo, info, pairing);
        var fakeControls = new FakeSystemControlsService();
        var server = new MobileLanServer(pairing, info, clipboard, manager, repo, fakeControls);

        server.Start(testPort);
        await Task.Delay(150);

        using var client = new HttpClient();
        try
        {
            // Device is disconnected on startup
            Assert.False(manager.IsConnected);

            var resp = await client.GetAsync($"http://127.0.0.1:{testPort}/api/mobile/controls/status");
            Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);

            var volResp = await client.PostAsync($"http://127.0.0.1:{testPort}/api/mobile/controls/volume",
                new StringContent("{\"level\":70}", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task ControlsEndpoints_WhenConnectedAndAuthenticated_ReturnsFullStatusAndUpdates()
    {
        int testPort = 19102;
        var repo = new PairedDeviceRepository();
        var pairing = new MobilePairingService(repo);
        var info = new MobileDeviceInfoService();
        var clipboard = new MobileClipboardService();
        using var manager = new MobileConnectionManager(repo, info, pairing);
        var fakeControls = new FakeSystemControlsService();
        var server = new MobileLanServer(pairing, info, clipboard, manager, repo, fakeControls);

        server.Start(testPort);
        await Task.Delay(150);

        using var client = new HttpClient();
        try
        {
            var device = new MobileDevice
            {
                DeviceId = "ctrl-dev-1",
                DeviceName = "OnePlus 11R",
                AuthToken = "token-secret-xyz",
                IsOnline = true
            };
            repo.SaveDevice(device);
            manager.SetConnectedDevice(device);

            // 1. Unauthenticated request should fail with 401
            var unauthResp = await client.GetAsync($"http://127.0.0.1:{testPort}/api/mobile/controls/status");
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            // 2. Authenticated request for status
            using var authReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{testPort}/api/mobile/controls/status");
            authReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-secret-xyz");
            var statusResp = await client.SendAsync(authReq);
            Assert.Equal(System.Net.HttpStatusCode.OK, statusResp.StatusCode);

            var statusJson = await statusResp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(statusJson);
            Assert.True(doc.RootElement.TryGetProperty("wifi", out var wifi));
            Assert.Equal("Test_WiFi", wifi.GetProperty("ssid").GetString());
            Assert.True(doc.RootElement.TryGetProperty("bluetooth", out var bt));
            Assert.True(doc.RootElement.TryGetProperty("microphone", out var mic));
            Assert.True(mic.GetProperty("isEnabled").GetBoolean());
            Assert.True(doc.RootElement.TryGetProperty("camera", out var cam));
            Assert.Equal("Allowed", cam.GetProperty("statusLabel").GetString());
            Assert.True(doc.RootElement.TryGetProperty("volume", out var vol));
            Assert.Equal(50, vol.GetProperty("percentage").GetInt32());

            // 3. Microphone toggle
            using var micReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{testPort}/api/mobile/controls/microphone/toggle");
            micReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-secret-xyz");
            micReq.Content = new StringContent("{\"mute\":true}", System.Text.Encoding.UTF8, "application/json");
            var micResp = await client.SendAsync(micReq);
            Assert.Equal(System.Net.HttpStatusCode.OK, micResp.StatusCode);
            Assert.True(fakeControls.MicMuted);

            // 4. Volume update
            using var volReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{testPort}/api/mobile/controls/volume");
            volReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-secret-xyz");
            volReq.Content = new StringContent("{\"level\":68}", System.Text.Encoding.UTF8, "application/json");
            var volResp = await client.SendAsync(volReq);
            Assert.Equal(System.Net.HttpStatusCode.OK, volResp.StatusCode);
            Assert.Equal(68, fakeControls.Volume);

            // 5. Bluetooth devices list
            using var btReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{testPort}/api/mobile/controls/bluetooth/devices");
            btReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-secret-xyz");
            var btResp = await client.SendAsync(btReq);
            Assert.Equal(System.Net.HttpStatusCode.OK, btResp.StatusCode);
            var btJson = await btResp.Content.ReadAsStringAsync();
            using var btDoc = JsonDocument.Parse(btJson);
            var devs = btDoc.RootElement.GetProperty("devices");
            Assert.Equal(2, devs.GetArrayLength());

            manager.ForgetDevice("ctrl-dev-1");
        }
        finally
        {
            server.Stop();
        }
    }

    private class FakeSystemControlsService : Orbit.Services.SystemControls.ISystemControlsService
    {
        public bool MicMuted { get; set; } = false;
        public int Volume { get; set; } = 50;
        public bool VolumeMuted { get; set; } = false;
        public bool CameraAllowed { get; set; } = true;

        public event Action<Orbit.Services.SystemControls.SystemControlStatus>? StatusChanged;

        public Task InitializeAsync() => Task.CompletedTask;

        public Orbit.Services.SystemControls.SystemControlStatus GetStatus(Orbit.Services.SystemControls.SystemControlType type)
        {
            return type switch
            {
                Orbit.Services.SystemControls.SystemControlType.Microphone => new(type, true, !MicMuted, MicMuted ? "MUTED" : "ON"),
                Orbit.Services.SystemControls.SystemControlType.SystemVolume => new(type, true, !VolumeMuted, VolumeMuted ? "MUTED" : "ON"),
                Orbit.Services.SystemControls.SystemControlType.Bluetooth => new(type, true, true, "Noise Buds VS402", "Connected: Noise Buds VS402"),
                Orbit.Services.SystemControls.SystemControlType.WiFi => new(type, true, true, "Test_WiFi", "Connected to Test_WiFi"),
                _ => new(type, true, true, "OK")
            };
        }

        public Task<bool> ToggleControlAsync(Orbit.Services.SystemControls.SystemControlType type) => Task.FromResult(true);
        public Task RefreshAllStatesAsync() => Task.CompletedTask;

        public Orbit.Services.SystemControls.WifiControlDetails GetWifiDetails() =>
            new(true, true, true, "Test_WiFi", 85, "Connected to Test_WiFi");

        public Task<IReadOnlyList<Orbit.Services.SystemControls.WifiNetworkItem>> ScanWifiNetworksAsync()
        {
            IReadOnlyList<Orbit.Services.SystemControls.WifiNetworkItem> list = new List<Orbit.Services.SystemControls.WifiNetworkItem>
            {
                new("Test_WiFi", 85, "WPA2-Personal", true),
                new("Guest_Network", 60, "Open", false)
            };
            return Task.FromResult(list);
        }

        public Task<bool> ConnectWifiNetworkAsync(string ssid) => Task.FromResult(true);
        public Task<bool> DisconnectWifiNetworkAsync() => Task.FromResult(true);
        public Task<bool> SetWifiEnabledAsync(bool enabled) => Task.FromResult(true);
        public Task<bool> SetBluetoothEnabledAsync(bool enabled) => Task.FromResult(true);

        public Task<IReadOnlyList<Orbit.Services.SystemControls.BluetoothDeviceItem>> GetBluetoothDevicesAsync()
        {
            IReadOnlyList<Orbit.Services.SystemControls.BluetoothDeviceItem> list = new List<Orbit.Services.SystemControls.BluetoothDeviceItem>
            {
                new("dev-1", "Noise Buds VS402", true, true, "Audio"),
                new("dev-2", "BT5.1 Mouse", true, false, "Peripheral")
            };
            return Task.FromResult(list);
        }

        public Task<bool> ConnectBluetoothDeviceAsync(string deviceId) => Task.FromResult(true);
        public Task<bool> DisconnectBluetoothDeviceAsync(string? deviceId = null) => Task.FromResult(true);

        public Orbit.Services.SystemControls.SystemControlStatus GetMicrophoneStatus() =>
            new(Orbit.Services.SystemControls.SystemControlType.Microphone, true, !MicMuted, MicMuted ? "MUTED" : "ON");

        public bool SetMicrophoneMute(bool mute)
        {
            MicMuted = mute;
            return true;
        }

        public Orbit.Services.SystemControls.CameraControlStatus GetCameraStatus() =>
            new(true, CameraAllowed, CameraAllowed ? "Allowed" : "Blocked", "Detail");

        public bool SetCameraAccess(bool allow)
        {
            CameraAllowed = allow;
            return true;
        }

        public int GetSystemVolumePercentage() => Volume;

        public bool SetSystemVolumePercentage(int percentage)
        {
            Volume = percentage;
            SystemVolumeChanged?.Invoke(Volume, VolumeMuted);
            return true;
        }

        public bool SetSystemVolumeMute(bool mute)
        {
            VolumeMuted = mute;
            SystemVolumeChanged?.Invoke(Volume, VolumeMuted);
            return true;
        }

        public int Brightness { get; set; } = 80;
        public event Action<int, bool>? SystemVolumeChanged;
        public event Action<int>? BrightnessChanged;

        public Orbit.Services.SystemControls.BrightnessControlStatus GetBrightnessStatus() =>
            new(true, Brightness, $"{Brightness}%");

        public Task<bool> SetBrightnessPercentageAsync(int percentage)
        {
            Brightness = percentage;
            BrightnessChanged?.Invoke(percentage);
            return Task.FromResult(true);
        }

        public void Dispose() { }
    }
}
