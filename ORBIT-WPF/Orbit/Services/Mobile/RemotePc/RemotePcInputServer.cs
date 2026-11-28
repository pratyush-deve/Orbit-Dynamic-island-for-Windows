using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Mobile.RemotePc;

/// <summary>
/// Dedicated authenticated Remote PC input server & packet dispatcher.
/// Can accept dedicated TCP connections on port 8770 or dispatch upstream
/// input packets from an authenticated RemotePcStreamServer session.
/// </summary>
public sealed class RemotePcInputServer : IDisposable
{
    private const string LogCategory = "REMOTE_PC_INPUT_SRV";
    public const int DefaultPort = 8770;

    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly RemotePcInputService _inputService;
    private readonly object _lock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port = DefaultPort;
    private bool _isActive;
    private bool _disposed;

    public bool IsListening { get; private set; }
    public int Port => _port;

    public RemotePcInputServer(IPairedDeviceRepository deviceRepository, RemotePcInputService inputService)
    {
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _inputService = inputService ?? throw new ArgumentNullException(nameof(inputService));
    }

    public bool Start(int port = DefaultPort)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            StopInternal();
            _isActive = true;
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _cts = new CancellationTokenSource();
                IsListening = true;
                OrbitLogger.Info(LogCategory, $"Remote PC input server listening on 0.0.0.0:{_port}.");
                _ = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token), _cts.Token);
                return true;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Input server TCP listener failed on port {port}: {ex.Message}");
                // Keep _isActive = true so upstream packets over port 8769 still work
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
        _inputService.ReleaseAll();
    }

    public bool DispatchPacket(byte packetTypeByte, ReadOnlySpan<byte> payload)
    {
        if (!_isActive || _disposed) return false;

        var type = (RemotePcInputPacketType)packetTypeByte;
        switch (type)
        {
            case RemotePcInputPacketType.MouseMove:
                if (payload.Length != 8) return false;
                float moveX = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(0, 4));
                float moveY = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(4, 4));
                return _inputService.HandleMouseMove(moveX, moveY);

            case RemotePcInputPacketType.MouseButton:
                if (payload.Length != 10) return false;
                var btn = (RemotePcMouseButton)payload[0];
                var act = (RemotePcMouseAction)payload[1];
                float btnX = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(2, 4));
                float btnY = BinaryPrimitives.ReadSingleBigEndian(payload.Slice(6, 4));
                return _inputService.HandleMouseButton(btn, act, btnX, btnY);

            case RemotePcInputPacketType.MouseScroll:
                if (payload.Length != 8) return false;
                int dx = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
                int dy = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
                return _inputService.HandleScroll(dx, dy);

            case RemotePcInputPacketType.KeyEvent:
                if (payload.Length != 4) return false;
                var keyAct = (RemotePcKeyAction)payload[0];
                ushort vk = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(1, 2));
                var mods = (RemotePcModifierFlags)payload[3];
                return _inputService.HandleKeyEvent(keyAct, vk, mods);

            case RemotePcInputPacketType.TextInput:
                if (payload.Length == 0 || payload.Length > 2048) return false;
                string text = Encoding.UTF8.GetString(payload);
                return _inputService.HandleTextInput(text);

            case RemotePcInputPacketType.ReleaseAll:
                _inputService.ReleaseAll();
                return true;

            case RemotePcInputPacketType.MouseMoveRelative:
                if (payload.Length != 8) return false;
                int relDx = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
                int relDy = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
                return _inputService.HandleMouseMoveRelative(relDx, relDy);

            case RemotePcInputPacketType.MouseButtonRelative:
                if (payload.Length != 2) return false;
                var relBtn = (RemotePcMouseButton)payload[0];
                var relAct = (RemotePcMouseAction)payload[1];
                return _inputService.HandleMouseButtonAtCurrentPosition(relBtn, relAct);

            default:
                return false;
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
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Input accept error: {ex.Message}");
                try { client?.Dispose(); } catch { }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        using (client)
        await using (var stream = client.GetStream())
        {
            try
            {
                using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                authCts.CancelAfter(TimeSpan.FromSeconds(3));
                var authPkt = await RemotePcStreamServer.ReadPacketAsync(stream, authCts.Token);
                if (authPkt == null || authPkt.Value.Type != RemotePcPacketType.AuthRequest)
                {
                    await RemotePcStreamServer.SendPacketAsync(stream, RemotePcPacketType.AuthFail, 0, 0, Encoding.UTF8.GetBytes("Expected AuthRequest"), ct);
                    return;
                }

                string token = Encoding.UTF8.GetString(authPkt.Value.Payload).Trim();
                if (!IsValidToken(token))
                {
                    await RemotePcStreamServer.SendPacketAsync(stream, RemotePcPacketType.AuthFail, 0, 0, Encoding.UTF8.GetBytes("Unauthorized"), ct);
                    return;
                }

                await RemotePcStreamServer.SendPacketAsync(stream, RemotePcPacketType.AuthOk, 0, 0, Encoding.UTF8.GetBytes("{\"status\":\"ok\"}"), ct);

                while (!ct.IsCancellationRequested)
                {
                    var pkt = await RemotePcStreamServer.ReadRawPacketAsync(stream, ct);
                    if (pkt == null || pkt.Value.TypeByte == (byte)RemotePcPacketType.StreamStop)
                    {
                        break;
                    }
                    DispatchPacket(pkt.Value.TypeByte, pkt.Value.Payload);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                OrbitLogger.Debug(LogCategory, $"Input client ended: {ex.Message}");
            }
            finally
            {
                _inputService.ReleaseAll();
            }
        }
    }

    private bool IsValidToken(string incomingToken)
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

    private void StopInternal()
    {
        _isActive = false;
        IsListening = false;
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
