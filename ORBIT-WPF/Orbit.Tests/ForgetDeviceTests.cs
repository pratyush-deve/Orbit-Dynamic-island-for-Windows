using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.UI.Panels;
using Xunit;

namespace Orbit.Tests;

/// <summary>
/// Verifies that forgetting a paired device removes every record of it and returns the UI to the QR pairing screen.
/// All tests use isolated temporary storage; the real %APPDATA%\ORBIT\paired_devices.json is never touched.
/// </summary>
public sealed class ForgetDeviceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storagePath;

    public ForgetDeviceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"OrbitForgetTests_{Guid.NewGuid():N}"[..32]);
        Directory.CreateDirectory(_tempDir);
        _storagePath = Path.Combine(_tempDir, "paired_devices.json");
    }

    private PairedDeviceRepository CreateRepo() => new(_storagePath, DpapiCredentialProtectionService.Shared);

    private static MobileDevice MakeDevice(string id, string name, string token) => new()
    {
        DeviceId = id,
        DeviceName = name,
        DeviceModel = "CPH2519",
        IpAddress = "127.0.0.1",
        ReceiverPort = 8799,
        AuthToken = token,
        IsOnline = false,
        LastKnownStatus = "Offline"
    };

    private sealed class GatedHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void Forget_RemovesRecordFromDisk_AndScrubsPlaintextTokenFromBackup()
    {
        const string tokenA = "aaaa1111bbbb2222cccc3333dddd4444aaaa1111bbbb2222cccc3333dddd4444";
        const string tokenB = "eeee5555ffff6666aaaa7777bbbb8888eeee5555ffff6666aaaa7777bbbb8888";
        var legacy = new[]
        {
            new { DeviceId = "dev-a", DeviceName = "Phone A", DeviceModel = "X", OsVersion = "A15", AppVersion = "1", IsOnline = false, LastConnected = DateTime.UtcNow, LastKnownStatus = "Offline", ReceiverPort = 8768, AuthToken = tokenA },
            new { DeviceId = "dev-b", DeviceName = "Phone B", DeviceModel = "Y", OsVersion = "A15", AppVersion = "1", IsOnline = false, LastConnected = DateTime.UtcNow, LastKnownStatus = "Offline", ReceiverPort = 8768, AuthToken = tokenB }
        };
        File.WriteAllText(_storagePath, JsonSerializer.Serialize(legacy), Encoding.UTF8);

        var repo = CreateRepo(); // migrates and creates .bak holding both plaintext tokens
        string bakPath = _storagePath + ".bak";
        Assert.Contains(tokenA, File.ReadAllText(bakPath));

        repo.RemoveDevice("dev-a");

        Assert.Null(repo.GetDevice("dev-a"));
        Assert.NotNull(repo.GetDevice("dev-b"));
        string bak = File.ReadAllText(bakPath);
        Assert.DoesNotContain(tokenA, bak);
        Assert.DoesNotContain("dev-a", bak);
        Assert.Contains(tokenB, bak); // other device's backup preserved
        Assert.DoesNotContain("dev-a", File.ReadAllText(_storagePath));

        repo.RemoveDevice("dev-b");

        Assert.False(File.Exists(bakPath), "Backup holding only forgotten devices must be removed.");
        Assert.Equal("[]", File.ReadAllText(_storagePath).Replace(" ", "").Replace("\r", "").Replace("\n", ""));
        Assert.Empty(new PairedDeviceRepository(_storagePath, DpapiCredentialProtectionService.Shared).GetPairedDevices());
    }

    [Fact]
    public void ForgetActiveDevice_ClearsSessionTelemetry_AndRaisesSingleDisconnectedEvent()
    {
        var repo = CreateRepo();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var dev = MakeDevice("dev-active", "OPPO", "tok-active");
        repo.SaveDevice(dev);
        manager.SetConnectedDevice(dev);
        info.UpdateTelemetry(new MobileTelemetry { BatteryPercent = 77, WifiConnected = true, WifiSsid = "HomeWifi" });

        var events = new List<(MobileConnectionState State, MobileDevice? Device)>();
        manager.ConnectionStateChanged += (s, d) => events.Add((s, d));

        manager.ForgetDevice("dev-active");

        Assert.Null(repo.GetDevice("dev-active"));
        Assert.Null(manager.ActiveDevice);
        Assert.Null(manager.CurrentSessionId);
        Assert.Equal(MobileConnectionState.Disconnected, manager.ConnectionState);
        Assert.Single(events);
        Assert.Equal(MobileConnectionState.Disconnected, events[0].State);
        Assert.Null(events[0].Device);

        // Telemetry history of the forgotten device must be gone, not just marked stale
        Assert.True(info.IsTelemetryStale);
        Assert.Equal(0, info.CurrentTelemetry.BatteryPercent);
        Assert.Null(info.CurrentTelemetry.WifiSsid);
    }

    [Fact]
    public void ForgetNonActiveDevice_DoesNotDisturbLiveConnection()
    {
        var repo = CreateRepo();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        var devA = MakeDevice("dev-a", "Phone A", "tok-a");
        var devB = MakeDevice("dev-b", "Phone B", "tok-b");
        repo.SaveDevice(devA);
        repo.SaveDevice(devB);
        using var manager = new MobileConnectionManager(repo, info, pairing);
        manager.SetConnectedDevice(repo.GetDevice("dev-a")!);

        var events = new List<MobileConnectionState>();
        manager.ConnectionStateChanged += (s, d) => events.Add(s);

        manager.ForgetDevice("dev-b");

        Assert.Empty(events);
        Assert.True(manager.IsConnected);
        Assert.Equal("dev-a", manager.ActiveDevice?.DeviceId);
        Assert.Null(repo.GetDevice("dev-b"));
        Assert.NotNull(repo.GetDevice("dev-a"));
    }

    [Fact]
    public void Forget_RemovesOnlyThatDevicesProcessLocalAuthTokens()
    {
        var tokenMap = (ConcurrentDictionary<string, string>)typeof(MobileLanServer)
            .GetField("_authTokens", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        tokenMap.Clear();
        tokenMap["token-a"] = "dev-a";
        tokenMap["token-b"] = "dev-b";

        MobileLanServer.ForgetDeviceAuthTokens("dev-a");

        Assert.False(tokenMap.ContainsKey("token-a"));
        Assert.Equal("dev-b", tokenMap["token-b"]);
        tokenMap.Clear();
    }

    [Fact]
    public async Task ForgetDuringInFlightReconnect_DoesNotResurrectDevice()
    {
        var repo = CreateRepo();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        repo.SaveDevice(MakeDevice("dev-race", "Race Phone", "tok-race"));

        var handler = new GatedHandler();
        using var manager = new MobileConnectionManager(repo, info, pairing, new HttpClient(handler));

        var reconnectTask = manager.ReconnectAsync("dev-race");
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        manager.ForgetDevice("dev-race"); // user forgets while the ping is in flight
        handler.Gate.SetResult();         // ping now succeeds - previously this re-added the device
        await reconnectTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(repo.GetDevice("dev-race"));
        Assert.Empty(repo.GetPairedDevices());
        Assert.Null(manager.ActiveDevice);
        Assert.False(manager.IsConnected);
        Assert.Equal(MobileConnectionState.Disconnected, manager.ConnectionState);
        Assert.Empty(new PairedDeviceRepository(_storagePath, DpapiCredentialProtectionService.Shared).GetPairedDevices());
    }

    [Fact]
    public void ViewModel_ForgetActiveDevice_ClearsDeviceAndShowsQrPairingScreen()
    {
        var repo = CreateRepo();
        var info = new MobileDeviceInfoService();
        var pairing = new MobilePairingService(repo);
        repo.SaveDevice(MakeDevice("dev-vm", "VM Phone", "tok-vm"));
        using var manager = new MobileConnectionManager(repo, info, pairing);

        var vm = new MobileDeviceViewModel(
            pairing,
            new PairingQrService(),
            manager,
            repo,
            info,
            new MobileClipboardService(),
            new MobileFileTransferService(Path.Combine(_tempDir, "transfers")));

        Assert.True(vm.HasActiveDevice);
        Assert.False(vm.IsShowingPairNewDeviceView);
        Assert.Single(vm.PairedDevices);

        vm.ForgetDevice("dev-vm");

        Assert.Null(vm.ActiveDevice);
        Assert.False(vm.HasActiveDevice);
        Assert.True(vm.IsShowingPairNewDeviceView);
        Assert.Empty(vm.PairedDevices);
        Assert.NotNull(vm.CurrentSession);
        Assert.Equal(MobileConnectionState.Disconnected, vm.ConnectionState);
        Assert.Null(repo.GetDevice("dev-vm"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
