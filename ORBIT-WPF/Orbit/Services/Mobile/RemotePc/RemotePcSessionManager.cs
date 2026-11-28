using System;
using Orbit.Core;

namespace Orbit.Services.Mobile.RemotePc;

public sealed record RemotePcSessionInfo(
    string SessionId,
    int StreamPort,
    int Width,
    int Height,
    int TargetFps,
    string Codec,
    bool IsHardwareAccelerated);

public interface IRemotePcSessionManager : IDisposable
{
    bool IsSessionActive { get; }
    RemotePcSessionInfo? ActiveSession { get; }
    RemotePcSessionInfo? StartSession(RemotePcQualityProfile? profile = null);
    void StopSession();
}

/// <summary>
/// Coordinates WGC capture, Media Foundation H.264 encoding, and TCP streaming
/// for an active Remote PC session.
/// </summary>
public sealed class RemotePcSessionManager : IRemotePcSessionManager
{
    private const string LogCategory = "REMOTE_PC_SESSION";

    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly object _lock = new();

    private RemotePcCaptureService? _captureService;
    private RemotePcEncoderService? _encoderService;
    private RemotePcStreamServer? _streamServer;
    private RemotePcInputService? _inputService;
    private RemotePcInputServer? _inputServer;
    private EncodedVideoFrame? _lastKeyFrame;
    private RemotePcQualityProfile _activeProfile = RemotePcQualityProfile.Balanced1080p30;
    private bool _disposed;

    public bool IsSessionActive { get; private set; }
    public RemotePcSessionInfo? ActiveSession { get; private set; }

    public RemotePcSessionManager(IPairedDeviceRepository deviceRepository)
    {
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
    }

    public RemotePcSessionInfo? StartSession(RemotePcQualityProfile? profile = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            if (IsSessionActive && ActiveSession != null)
            {
                return ActiveSession;
            }

            StopInternal();

            var requestedProfile = profile ?? RemotePcQualityProfile.Balanced1080p30;
            _activeProfile = requestedProfile;

            var capture = new RemotePcCaptureService();
            var encoder = new RemotePcEncoderService();
            var streamServer = new RemotePcStreamServer(_deviceRepository);
            var inputService = new RemotePcInputService();
            var inputServer = new RemotePcInputServer(_deviceRepository, inputService);

            try
            {
                if (!capture.Initialize() || capture.D3DDevice == null || capture.D3DContext == null)
                {
                    OrbitLogger.Warn(LogCategory, $"Remote PC capture failed to initialize: {capture.LastError}");
                    capture.Dispose();
                    encoder.Dispose();
                    streamServer.Dispose();
                    return null;
                }

                if (!encoder.Initialize(
                        capture.D3DDevice,
                        capture.D3DContext,
                        capture.SourceWidth,
                        capture.SourceHeight,
                        requestedProfile))
                {
                    // Fallback to lightweight 720p30 profile if balanced 1080p initialization fails
                    _activeProfile = RemotePcQualityProfile.Lightweight720p30;
                    if (!encoder.Initialize(
                            capture.D3DDevice,
                            capture.D3DContext,
                            capture.SourceWidth,
                            capture.SourceHeight,
                            _activeProfile))
                    {
                        OrbitLogger.Warn(LogCategory, $"Remote PC encoder failed to initialize: {encoder.LastError}");
                        capture.Dispose();
                        encoder.Dispose();
                        streamServer.Dispose();
                        return null;
                    }
                }

                string sessionId = Guid.NewGuid().ToString("N");
                if (!streamServer.Start(
                        sessionId,
                        encoder.EncodedWidth,
                        encoder.EncodedHeight,
                        _activeProfile.TargetFps))
                {
                    capture.Dispose();
                    encoder.Dispose();
                    streamServer.Dispose();
                    return null;
                }

                inputServer.Start();
                _lastKeyFrame = null;
                capture.FrameArrived += (tex, ts) => encoder.EncodeFrame(tex, ts);
                encoder.FrameEncoded += frame =>
                {
                    if (frame.IsKeyFrame)
                    {
                        _lastKeyFrame = frame;
                    }
                    streamServer.EnqueueFrame(frame);
                };
                streamServer.ClientAuthenticated += () =>
                {
                    var cachedKey = _lastKeyFrame;
                    if (cachedKey != null)
                    {
                        streamServer.EnqueueFrame(cachedKey);
                    }
                    else
                    {
                        for (int i = 0; i < 4 && _lastKeyFrame == null; i++)
                        {
                            encoder.PumpLastNv12Frame();
                        }
                    }
                    encoder.RequestKeyFrame();
                };
                if (!capture.BeginCapture())
                {
                    capture.Dispose();
                    encoder.Dispose();
                    streamServer.Dispose();
                    inputServer.Dispose();
                    inputService.Dispose();
                    return null;
                }
                streamServer.InputPacketReceived += (typeByte, payload) => inputServer.DispatchPacket(typeByte, payload);
                streamServer.ClientDisconnected += () =>
                {
                    inputService.ReleaseAll();
                    StopSession();
                };
                capture.ResolutionChanged += (newW, newH) =>
                {
                    if (capture.D3DDevice != null && capture.D3DContext != null)
                    {
                        if (encoder.Initialize(capture.D3DDevice, capture.D3DContext, newW, newH, _activeProfile))
                        {
                            streamServer.UpdateVideoConfig(encoder.EncodedWidth, encoder.EncodedHeight, _activeProfile.TargetFps);
                            encoder.RequestKeyFrame();
                        }
                    }
                };

                _captureService = capture;
                _encoderService = encoder;
                _streamServer = streamServer;
                _inputService = inputService;
                _inputServer = inputServer;
                IsSessionActive = true;
                ActiveSession = new RemotePcSessionInfo(
                    SessionId: sessionId,
                    StreamPort: streamServer.Port,
                    Width: encoder.EncodedWidth,
                    Height: encoder.EncodedHeight,
                    TargetFps: _activeProfile.TargetFps,
                    Codec: "video/avc",
                    IsHardwareAccelerated: encoder.IsHardwareAccelerated);

                OrbitLogger.Info(
                    LogCategory,
                    $"Remote PC session {sessionId} started ({ActiveSession.Width}x{ActiveSession.Height}@{ActiveSession.TargetFps}, HW={ActiveSession.IsHardwareAccelerated}, port={ActiveSession.StreamPort}).");
                return ActiveSession;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error starting Remote PC session: {ex.Message}");
                capture.Dispose();
                encoder.Dispose();
                streamServer.Dispose();
                StopInternal();
                return null;
            }
        }
    }

    public void StopSession()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        IsSessionActive = false;
        ActiveSession = null;
        _lastKeyFrame = null;

        try { _inputServer?.Dispose(); } catch { }
        _inputServer = null;

        try { _inputService?.Dispose(); } catch { }
        _inputService = null;

        try { _streamServer?.Dispose(); } catch { }
        _streamServer = null;

        try { _captureService?.Dispose(); } catch { }
        _captureService = null;

        try { _encoderService?.Dispose(); } catch { }
        _encoderService = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSession();
    }
}
