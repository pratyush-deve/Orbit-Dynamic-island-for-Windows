using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.Services.Mobile.RemotePc;
using Xunit;

namespace Orbit.Tests;

public class RemotePcInputServerTests
{
    private sealed class StubDeviceRepo(MobileDevice dev) : IPairedDeviceRepository
    {
        public IReadOnlyList<MobileDevice> GetPairedDevices() => new[] { dev };
        public MobileDevice? GetDevice(string deviceId) => dev.DeviceId == deviceId ? dev : null;
        public void SaveDevice(MobileDevice device) { }
        public void RemoveDevice(string deviceId) { }
        public void UpdateDeviceStatus(string deviceId, bool isOnline, string status) { }
    }

    private sealed class FakeInjector : IRemotePcInputInjector
    {
        public RemotePcDisplayBounds GetPrimaryMonitorBounds() => new(0, 0, 1920, 1080);
        public RemotePcDisplayBounds GetVirtualDesktopBounds() => new(0, 0, 1920, 1080);
        public List<string> Events { get; } = new();
        public void SendMouseMoveAbsolute(int absX, int absY) => Events.Add($"MOVE:{absX},{absY}");
        public void SendMouseMoveRelative(int dx, int dy) => Events.Add($"RELMOVE:{dx},{dy}");
        public void SendMouseButtonFlag(uint flags, int absX, int absY, bool includeMove) => Events.Add($"BTN:0x{flags:X}");
        public void SendMouseWheel(int wheelDelta, bool horizontal) => Events.Add($"WHEEL:{wheelDelta}");
        public void SendVirtualKey(ushort vkCode, bool keyUp) => Events.Add($"VK:0x{vkCode:X}:{(keyUp ? "UP" : "DOWN")}");
        public void SendUnicodeChar(char ch, bool keyUp) => Events.Add($"UNI:{ch}:{(keyUp ? "UP" : "DOWN")}");
    }

    [Fact]
    public async Task InputServer_RejectsUnauthenticatedAndDispatchesAuthenticatedWithDisconnectCleanup()
    {
        var repo = new StubDeviceRepo(new MobileDevice
        {
            DeviceId = "oppo",
            DeviceName = "OPPO",
            AuthToken = "input-secret"
        });
        var fake = new FakeInjector();
        using var inputService = new RemotePcInputService(fake);
        using var server = new RemotePcInputServer(repo, inputService);
        Assert.True(server.Start(port: 0));

        // 1. Unauthenticated rejected
        using (var badClient = new TcpClient())
        {
            await badClient.ConnectAsync("127.0.0.1", server.Port);
            await using var s = badClient.GetStream();
            await RemotePcStreamServer.SendPacketAsync(s, RemotePcPacketType.AuthRequest, 1, 0, Encoding.UTF8.GetBytes("bad"), CancellationToken.None);
            var resp = await RemotePcStreamServer.ReadPacketAsync(s, CancellationToken.None);
            Assert.NotNull(resp);
            Assert.Equal(RemotePcPacketType.AuthFail, resp!.Value.Type);
        }

        // 2. Authenticated sends MouseDown, then disconnects -> ReleaseAll fires LeftUp
        using (var goodClient = new TcpClient())
        {
            await goodClient.ConnectAsync("127.0.0.1", server.Port);
            await using var s = goodClient.GetStream();
            await RemotePcStreamServer.SendPacketAsync(s, RemotePcPacketType.AuthRequest, 1, 0, Encoding.UTF8.GetBytes("input-secret"), CancellationToken.None);
            var resp = await RemotePcStreamServer.ReadPacketAsync(s, CancellationToken.None);
            Assert.NotNull(resp);
            Assert.Equal(RemotePcPacketType.AuthOk, resp!.Value.Type);

            byte[] btnPayload = new byte[10];
            btnPayload[0] = (byte)RemotePcMouseButton.Left;
            btnPayload[1] = (byte)RemotePcMouseAction.Down;
            BinaryPrimitives.WriteSingleBigEndian(btnPayload.AsSpan(2, 4), 0.5f);
            BinaryPrimitives.WriteSingleBigEndian(btnPayload.AsSpan(6, 4), 0.5f);

            // Write raw 0x41 packet
            byte[] header = new byte[21];
            "ORPC"u8.CopyTo(header);
            header[4] = (byte)RemotePcInputPacketType.MouseButton;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5, 4), 2);
            BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(9, 8), 0);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(17, 4), 10);
            await s.WriteAsync(header);
            await s.WriteAsync(btnPayload);
            await s.FlushAsync();

            await Task.Delay(80);
            Assert.True(inputService.IsLeftButtonDown);
        }

        // After disconnect, ReleaseAll clears held button
        await Task.Delay(120);
        Assert.False(inputService.IsLeftButtonDown);
        Assert.Contains("BTN:0x4", fake.Events);
    }
}
