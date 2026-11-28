using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.Services.Mobile.RemotePc;
using Xunit;

namespace Orbit.Tests;

public class RemotePcStreamServerTests
{
    private sealed class StubDeviceRepo(MobileDevice dev) : IPairedDeviceRepository
    {
        public IReadOnlyList<MobileDevice> GetPairedDevices() => new[] { dev };
        public MobileDevice? GetDevice(string deviceId) => dev.DeviceId == deviceId ? dev : null;
        public void SaveDevice(MobileDevice device) { }
        public void RemoveDevice(string deviceId) { }
        public void UpdateDeviceStatus(string deviceId, bool isOnline, string status) { }
    }

    private static MobileDevice CreatePairedDevice(string token = "valid-remote-pc-token") => new()
    {
        DeviceId = "oppo-cph2519",
        DeviceName = "OPPO CPH2519",
        AuthToken = token
    };

    [Fact]
    public async Task StreamServer_ValidToken_ReceivesAuthOkAndVideoFrames()
    {
        var repo = new StubDeviceRepo(CreatePairedDevice("secret-token-123"));
        using var server = new RemotePcStreamServer(repo);
        var authTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClientAuthenticated += () => authTcs.TrySetResult();

        Assert.True(server.Start("sess-1", 1920, 1080, 30, port: 0));
        Assert.True(server.IsListening);
        Assert.True(server.Port > 0);

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port);
        await using var stream = client.GetStream();

        await RemotePcStreamServer.SendPacketAsync(
            stream,
            RemotePcPacketType.AuthRequest,
            1,
            0,
            Encoding.UTF8.GetBytes("secret-token-123"),
            CancellationToken.None);

        var authResp = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(authResp);
        Assert.Equal(RemotePcPacketType.AuthOk, authResp!.Value.Type);

        using var doc = JsonDocument.Parse(authResp.Value.Payload);
        Assert.Equal("sess-1", doc.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal(1920, doc.RootElement.GetProperty("width").GetInt32());
        Assert.Equal(1080, doc.RootElement.GetProperty("height").GetInt32());
        Assert.Equal(30, doc.RootElement.GetProperty("fps").GetInt32());
        Assert.Equal("video/avc", doc.RootElement.GetProperty("codec").GetString());

        await authTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(server.HasAuthenticatedClient);

        byte[] idrPayload = { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
        byte[] pPayload = { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x01 };

        server.EnqueueFrame(new EncodedVideoFrame(idrPayload, 1000, true, 1920, 1080));
        var pkt1 = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(pkt1);
        Assert.Equal(RemotePcPacketType.VideoKeyFrame, pkt1!.Value.Type);
        Assert.Equal(1000, pkt1.Value.TimestampHns);
        Assert.Equal(idrPayload, pkt1.Value.Payload);

        server.EnqueueFrame(new EncodedVideoFrame(pPayload, 2000, false, 1920, 1080));
        var pkt2 = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(pkt2);
        Assert.Equal(RemotePcPacketType.VideoFrame, pkt2!.Value.Type);
        Assert.Equal(2000, pkt2.Value.TimestampHns);
        Assert.Equal(pPayload, pkt2.Value.Payload);

        server.Stop();
        Assert.False(server.IsListening);
        Assert.False(server.HasAuthenticatedClient);
    }

    [Fact]
    public async Task StreamServer_InvalidToken_ReceivesAuthFailAndRejectsClient()
    {
        var repo = new StubDeviceRepo(CreatePairedDevice("expected-token"));
        using var server = new RemotePcStreamServer(repo);
        Assert.True(server.Start("sess-2", 1280, 720, 30, port: 0));

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port);
        await using var stream = client.GetStream();

        await RemotePcStreamServer.SendPacketAsync(
            stream,
            RemotePcPacketType.AuthRequest,
            1,
            0,
            Encoding.UTF8.GetBytes("wrong-token"),
            CancellationToken.None);

        var resp = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(resp);
        Assert.Equal(RemotePcPacketType.AuthFail, resp!.Value.Type);
        Assert.False(server.HasAuthenticatedClient);
    }

    [Fact]
    public async Task StreamServer_ResolutionChange_EmitsVideoConfigPacket()
    {
        var repo = new StubDeviceRepo(CreatePairedDevice("token-abc"));
        using var server = new RemotePcStreamServer(repo);
        var authTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ClientAuthenticated += () => authTcs.TrySetResult();

        Assert.True(server.Start("sess-3", 1920, 1080, 30, port: 0));

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port);
        await using var stream = client.GetStream();

        await RemotePcStreamServer.SendPacketAsync(
            stream,
            RemotePcPacketType.AuthRequest,
            1,
            0,
            Encoding.UTF8.GetBytes("token-abc"),
            CancellationToken.None);

        var authResp = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.Equal(RemotePcPacketType.AuthOk, authResp!.Value.Type);
        await authTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        server.EnqueueFrame(new EncodedVideoFrame(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65 }, 5000, true, 1280, 720));

        var cfgPkt = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(cfgPkt);
        Assert.Equal(RemotePcPacketType.VideoConfig, cfgPkt!.Value.Type);
        Assert.Equal(12, cfgPkt.Value.Payload.Length);
        Assert.Equal(1280, BinaryPrimitives.ReadInt32BigEndian(cfgPkt.Value.Payload.AsSpan(0, 4)));
        Assert.Equal(720, BinaryPrimitives.ReadInt32BigEndian(cfgPkt.Value.Payload.AsSpan(4, 4)));
        Assert.Equal(30, BinaryPrimitives.ReadInt32BigEndian(cfgPkt.Value.Payload.AsSpan(8, 4)));

        var framePkt = await RemotePcStreamServer.ReadPacketAsync(stream, CancellationToken.None);
        Assert.NotNull(framePkt);
        Assert.Equal(RemotePcPacketType.VideoKeyFrame, framePkt!.Value.Type);
    }

    [Fact]
    public void SessionManager_StartAndStop_CleansUpSessionState()
    {
        var repo = new StubDeviceRepo(CreatePairedDevice("token-mgr"));
        using var manager = new RemotePcSessionManager(repo);

        var session = manager.StartSession(RemotePcQualityProfile.Lightweight720p30);
        Assert.NotNull(session);
        Assert.True(manager.IsSessionActive);
        Assert.Equal(RemotePcStreamServer.DefaultPort, session!.StreamPort);
        Assert.Equal("video/avc", session.Codec);

        manager.StopSession();
        Assert.False(manager.IsSessionActive);
        Assert.Null(manager.ActiveSession);
    }
}
