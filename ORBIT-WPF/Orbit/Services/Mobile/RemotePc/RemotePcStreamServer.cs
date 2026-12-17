using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Mobile.RemotePc;

public enum RemotePcPacketType : byte
{
    AuthRequest = 0x01,
    AuthOk = 0x02,
    AuthFail = 0x03,
    VideoConfig = 0x10,
    VideoKeyFrame = 0x11,
    VideoFrame = 0x12,
    Ping = 0x20,
    StreamStop = 0x30
}

/// <summary>
/// Dedicated authenticated binary TCP video streaming server on port 8769.
/// Uses a bounded single-consumer channel (DropOldest) so stale frames never accumulate.
/// </summary>
public sealed class RemotePcStreamServer : IDisposable
{
    private const string LogCategory = "REMOTE_PC_STREAM";
    public const int DefaultPort = 8769;
    private const int HeaderSize = 21;
    private const int MaxPayloadBytes = 16 * 1024 * 1024;
    private static readonly byte[] Magic = "ORPC"u8.ToArray();

    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly object _lock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private CancellationTokenSource? _activeClientCts;
    private TcpClient? _activeClient;
    private Channel<EncodedVideoFrame>? _frameChannel;
    private uint _sequenceNumber;
    private long _framesSent;
    private int _port = DefaultPort;
    private string _sessionId = string.Empty;
    private int _videoWidth;
    private int _videoHeight;
    private int _targetFps;
    private bool _disposed;

    public bool IsListening { get; private set; }
    public bool HasAuthenticatedClient { get; private set; }
    public int Port => _port;

    public event Action? ClientAuthenticated;
    public event Action? ClientDisconnected;
    public event Action<byte, byte[]>? InputPacketReceived;

    public RemotePcStreamServer(IPairedDeviceRepository deviceRepository)
    {
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
    }

    public bool Start(string sessionId, int width, int height, int targetFps, int port = DefaultPort)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            StopInternal();

            try
            {
                _sessionId = sessionId;
                _videoWidth = width;
                _videoHeight = height;
                _targetFps = targetFps;
                _sequenceNumber = 0;

                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;

                _serverCts = new CancellationTokenSource();
                IsListening = true;

                OrbitLogger.Info(LogCategory, $"Remote PC stream server listening on 0.0.0.0:{_port} (session={sessionId}).");
                _ = Task.Run(() => AcceptLoopAsync(_listener, _serverCts.Token), _serverCts.Token);
                return true;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to start stream server on port {port}: {ex.Message}");
                StopInternal();
                return false;
            }
        }
    }

    public void UpdateVideoConfig(int width, int height, int targetFps)
    {
        _videoWidth = width;
        _videoHeight = height;
        _targetFps = targetFps;
    }

    public void EnqueueFrame(EncodedVideoFrame frame)
    {
        var channel = _frameChannel;
        if (!HasAuthenticatedClient || channel == null) return;

        if (frame.IsKeyFrame)
        {
            // Never let a keyframe be dropped: if the queue is full of stale P-frames, clear them first.
            if (!channel.Writer.TryWrite(frame))
            {
                while (channel.Reader.TryRead(out _)) { }
                channel.Writer.TryWrite(frame);
            }
            return;
        }

        channel.Writer.TryWrite(frame);
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
            while (!ct.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct);
                    var accepted = client;
                    client = null;
                    _ = Task.Run(() => HandleClientAsync(accepted, ct), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Accept error: {ex.Message}");
                    try { client?.Dispose(); } catch { }
                }
            }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        client.SendTimeout = 5000;
        client.ReceiveTimeout = 5000;

        using (client)
        await using (var stream = client.GetStream())
        {
            // 1. Authenticate within 3 seconds before transmitting any video
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            authCts.CancelAfter(TimeSpan.FromSeconds(3));

            var authPacket = await ReadPacketAsync(stream, authCts.Token);
            if (authPacket == null || authPacket.Value.Type != RemotePcPacketType.AuthRequest)
            {
                await TrySendPacketAsync(stream, RemotePcPacketType.AuthFail, 0, 0, Encoding.UTF8.GetBytes("Expected AuthRequest"), ct);
                return;
            }

            string token = Encoding.UTF8.GetString(authPacket.Value.Payload).Trim();
            if (!IsValidToken(token))
            {
                OrbitLogger.Warn(LogCategory, $"Rejected unauthenticated Remote PC client from {client.Client.RemoteEndPoint}.");
                await TrySendPacketAsync(stream, RemotePcPacketType.AuthFail, 0, 0, Encoding.UTF8.GetBytes("Unauthorized"), ct);
                return;
            }

            // Replace any previous client cleanly
            CancellationTokenSource clientCts;
            lock (_lock)
            {
                try { _activeClientCts?.Cancel(); } catch { }
                try { _activeClientCts?.Dispose(); } catch { }
                try { _activeClient?.Close(); } catch { }
                clientCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _activeClientCts = clientCts;
                _activeClient = client;
                _framesSent = 0;
                _frameChannel = Channel.CreateBounded<EncodedVideoFrame>(new BoundedChannelOptions(8)
                {
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = true,
                    SingleWriter = false
                });
                HasAuthenticatedClient = true;
            }

            CancellationToken clientCt = clientCts.Token;
            try
            {
                var okMeta = JsonSerializer.Serialize(new
                {
                    sessionId = _sessionId,
                    width = _videoWidth,
                    height = _videoHeight,
                    fps = _targetFps,
                    codec = "video/avc"
                });
                await SendPacketAsync(stream, RemotePcPacketType.AuthOk, 0, 0, Encoding.UTF8.GetBytes(okMeta), clientCt);

                OrbitLogger.Info(LogCategory, $"Authenticated Remote PC client {client.Client.RemoteEndPoint}.");
                ClientAuthenticated?.Invoke();

                // Read loop (detects client disconnect / STREAM_STOP / PING) and cancels clientCts immediately on exit
                var readerTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!clientCt.IsCancellationRequested)
                        {
                            var pkt = await ReadRawPacketAsync(stream, clientCt);
                            if (pkt == null || pkt.Value.TypeByte == (byte)RemotePcPacketType.StreamStop)
                            {
                                break;
                            }
                            if (pkt.Value.TypeByte >= 0x40 && pkt.Value.TypeByte <= 0x4F)
                            {
                                InputPacketReceived?.Invoke(pkt.Value.TypeByte, pkt.Value.Payload);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { clientCts.Cancel(); } catch { }
                    }
                }, clientCt);

                // Write loop (drains newest encoded H.264 frames + sends 3s keepalive Ping when screen is static)
                var channel = _frameChannel!;
                int lastW = _videoWidth;
                int lastH = _videoHeight;

                while (!clientCt.IsCancellationRequested && !readerTask.IsCompleted)
                {
                    bool hasFrame = false;
                    try
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(clientCt);
                        waitCts.CancelAfter(TimeSpan.FromSeconds(3));
                        hasFrame = await channel.Reader.WaitToReadAsync(waitCts.Token);
                        if (!hasFrame) break;
                    }
                    catch (OperationCanceledException) when (!clientCt.IsCancellationRequested)
                    {
                        // Static screen for 3s: send keepalive Ping so client soTimeout does not fire
                        await SendPacketAsync(stream, RemotePcPacketType.Ping, Interlocked.Increment(ref _sequenceNumber), 0, Array.Empty<byte>(), clientCt);
                        continue;
                    }

                    while (channel.Reader.TryRead(out var frame))
                    {
                        if (frame.Width != lastW || frame.Height != lastH)
                        {
                            lastW = frame.Width;
                            lastH = frame.Height;
                            byte[] cfg = new byte[12];
                            BinaryPrimitives.WriteInt32BigEndian(cfg.AsSpan(0, 4), lastW);
                            BinaryPrimitives.WriteInt32BigEndian(cfg.AsSpan(4, 4), lastH);
                            BinaryPrimitives.WriteInt32BigEndian(cfg.AsSpan(8, 4), _targetFps);
                            await SendPacketAsync(stream, RemotePcPacketType.VideoConfig, Interlocked.Increment(ref _sequenceNumber), frame.TimestampHns, cfg, clientCt);
                        }

                        var pktType = frame.IsKeyFrame ? RemotePcPacketType.VideoKeyFrame : RemotePcPacketType.VideoFrame;
                        await SendPacketAsync(stream, pktType, Interlocked.Increment(ref _sequenceNumber), frame.TimestampHns, frame.Data, clientCt);
                        if (Interlocked.Increment(ref _framesSent) == 1)
                        {
                            OrbitLogger.Info(LogCategory, $"First Remote PC video frame sent ({frame.Width}x{frame.Height}, {frame.Data.Length} bytes, key={frame.IsKeyFrame}).");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                OrbitLogger.Info(LogCategory, $"Remote PC client stream ended: {ex.Message}");
            }
            finally
            {
                HasAuthenticatedClient = false;
                _frameChannel?.Writer.TryComplete();
                lock (_lock)
                {
                    if (ReferenceEquals(_activeClient, client))
                    {
                        _activeClient = null;
                        _activeClientCts = null;
                    }
                }
                try { clientCts.Dispose(); } catch { }
                await TrySendPacketAsync(stream, RemotePcPacketType.StreamStop, Interlocked.Increment(ref _sequenceNumber), 0, Array.Empty<byte>(), CancellationToken.None);
                ClientDisconnected?.Invoke();
            }
        }
    }

    internal bool IsValidToken(string incomingToken)
    {
        if (string.IsNullOrWhiteSpace(incomingToken)) return false;
        byte[] incomingBytes = Encoding.UTF8.GetBytes(incomingToken);
        foreach (var dev in _deviceRepository.GetPairedDevices())
        {
            if (string.IsNullOrWhiteSpace(dev.AuthToken)) continue;
            byte[] expectedBytes = Encoding.UTF8.GetBytes(dev.AuthToken);
            if (CryptographicOperations.FixedTimeEquals(expectedBytes, incomingBytes))
            {
                return true;
            }
        }
        return false;
    }

    internal static async Task<(RemotePcPacketType Type, uint Seq, long TimestampHns, byte[] Payload)?> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var raw = await ReadRawPacketAsync(stream, ct);
        if (raw == null) return null;
        return ((RemotePcPacketType)raw.Value.TypeByte, raw.Value.Seq, raw.Value.TimestampHns, raw.Value.Payload);
    }

    internal static async Task<(byte TypeByte, uint Seq, long TimestampHns, byte[] Payload)?> ReadRawPacketAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[HeaderSize];
        if (!await ReadExactAsync(stream, header, HeaderSize, ct))
            return null;

        if (header[0] != Magic[0] || header[1] != Magic[1] || header[2] != Magic[2] || header[3] != Magic[3])
            return null;

        byte typeByte = header[4];
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4));
        long ts = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(9, 8));
        uint len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(17, 4));
        if (len > MaxPayloadBytes)
            return null;

        byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
        if (len > 0 && !await ReadExactAsync(stream, payload, (int)len, ct))
            return null;

        return (typeByte, seq, ts, payload);
    }

    internal static async Task SendPacketAsync(Stream stream, RemotePcPacketType type, uint seq, long timestampHns, byte[] payload, CancellationToken ct)
    {
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[4] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5, 4), seq);
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(9, 8), timestampHns);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(17, 4), (uint)payload.Length);

        await stream.WriteAsync(header, ct);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, ct);
        }
    }

    private static async Task TrySendPacketAsync(Stream stream, RemotePcPacketType type, uint seq, long timestampHns, byte[] payload, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(500);
            await SendPacketAsync(stream, type, seq, timestampHns, payload, timeoutCts.Token);
        }
        catch { }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    private void StopInternal()
    {
        IsListening = false;
        HasAuthenticatedClient = false;

        try { _serverCts?.Cancel(); } catch { }
        try { _serverCts?.Dispose(); } catch { }
        _serverCts = null;

        try { _frameChannel?.Writer.TryComplete(); } catch { }
        _frameChannel = null;

        try { _activeClient?.Close(); } catch { }
        _activeClient = null;

        try { _listener?.Stop(); } catch { }
        _listener = null;

        OrbitLogger.Info(LogCategory, "Remote PC stream server stopped.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
