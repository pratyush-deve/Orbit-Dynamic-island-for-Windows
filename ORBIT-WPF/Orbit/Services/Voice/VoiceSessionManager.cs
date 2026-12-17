using System;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Core;

namespace Orbit.Services.Voice;

/// <summary>
/// Service managing the voice session lifecycle, coordinating audio capture, VAD, and UI state.
/// </summary>
public interface IVoiceSessionManager : IDisposable
{
    VoiceSessionState CurrentState { get; }
    bool IsActive { get; }

    event EventHandler<VoiceSessionState>? StateChanged;
    event EventHandler<float>? AudioLevelUpdated;
    event EventHandler<byte[]>? UtteranceCompleted;
    event EventHandler<string>? PartialTranscriptionReceived;
    event EventHandler<string>? TranscriptionReceived;

    bool StartSession();
    void StopSession(string reason = "Manual");
    void CancelSession();
}

public sealed class VoiceSessionManager : IVoiceSessionManager
{
    private const string LogCategory = "VOICE_SESSION";

    private readonly IAudioCaptureService _captureService;
    private readonly ISherpaTranscriptionService? _sherpaService;
    private readonly IWhisperTranscriptionService? _transcriptionService;
    private readonly VoiceActivityDetector _vad;
    private readonly object _stateLock = new();

    private VoiceSessionState _currentState = VoiceSessionState.Idle;
    private CancellationTokenSource? _transcriptionCts;
    private int _sessionCounter = 0;
    private bool _disposed;

    public VoiceSessionState CurrentState
    {
        get
        {
            lock (_stateLock)
            {
                return _currentState;
            }
        }
        private set
        {
            lock (_stateLock)
            {
                if (_currentState == value) return;
                _currentState = value;
            }
            OrbitLogger.Info(LogCategory, $"VoiceSessionState -> {value}");
            StateChanged?.Invoke(this, value);
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_stateLock)
            {
                return _currentState == VoiceSessionState.Listening || _currentState == VoiceSessionState.Processing;
            }
        }
    }

    public event EventHandler<VoiceSessionState>? StateChanged;
    public event EventHandler<float>? AudioLevelUpdated;
    public event EventHandler<byte[]>? UtteranceCompleted;
    public event EventHandler<string>? PartialTranscriptionReceived;
    public event EventHandler<string>? TranscriptionReceived;

    [ActivatorUtilitiesConstructor]
    public VoiceSessionManager(
        IAudioCaptureService captureService,
        ISherpaTranscriptionService? sherpaService = null,
        IWhisperTranscriptionService? transcriptionService = null)
    {
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _sherpaService = sherpaService;
        _transcriptionService = transcriptionService;
        _vad = new VoiceActivityDetector();

        if (_sherpaService != null)
        {
            // Allow Sherpa's acoustic endpoint detector (Rule2 = 1.2s) to finalize active speech first;
            // keep VAD trailing silence as a higher fallback for non-speech background noise.
            _vad.TrailingSilenceTimeoutSeconds = 2.4;
            _captureService.AudioSamplesCaptured += OnAudioSamplesCaptured;
            _sherpaService.PartialTranscriptUpdated += OnSherpaPartialTranscriptUpdated;
            _sherpaService.EndpointDetected += OnSherpaEndpointDetected;
        }

        _captureService.AudioLevelUpdated += OnAudioLevelUpdated;
        _captureService.CaptureErrorOccurred += OnCaptureErrorOccurred;

        _vad.SpeechStarted += OnVadSpeechStarted;
        _vad.UtteranceCompleted += OnVadUtteranceCompleted;
    }

    public VoiceSessionManager(
        IAudioCaptureService captureService,
        IWhisperTranscriptionService? transcriptionService)
        : this(captureService, null, transcriptionService)
    {
    }

    public bool StartSession()
    {
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VoiceSessionManager));
            if (_currentState == VoiceSessionState.Listening || _currentState == VoiceSessionState.Processing)
            {
                OrbitLogger.Warn(LogCategory, "Voice session is already active; ignoring activation.");
                return false;
            }

            OrbitLogger.Info(LogCategory, "Starting Voice Mode session...");
            Interlocked.Increment(ref _sessionCounter);
            _transcriptionCts?.Cancel();
            _transcriptionCts?.Dispose();
            _transcriptionCts = new CancellationTokenSource();

            _vad.Reset();
            _vad.Start();

            if (_sherpaService != null)
            {
                _ = _sherpaService.StartStreamingSessionAsync(_transcriptionCts.Token);
            }

            if (!_captureService.StartCapture())
            {
                _vad.Stop();
                _transcriptionCts.Cancel();
                _transcriptionCts.Dispose();
                _transcriptionCts = null;
                _sherpaService?.CancelStreamingSession();
                CurrentState = VoiceSessionState.Error;
                return false;
            }

            CurrentState = VoiceSessionState.Listening;
            return true;
        }
    }

    public void StopSession(string reason = "Manual")
    {
        byte[] recordedPcm;
        int sessionId;
        CancellationToken token;
        bool useSherpa;

        lock (_stateLock)
        {
            if (_currentState != VoiceSessionState.Listening) return;

            OrbitLogger.Info(LogCategory, $"Stopping voice recording and finalizing utterance (reason: {reason})...");
            _vad.Stop();
            recordedPcm = _captureService.StopCapture();
            sessionId = _sessionCounter;
            useSherpa = _sherpaService != null;

            UtteranceCompleted?.Invoke(this, recordedPcm);

            if (useSherpa)
            {
                bool noSpeechCaptured = reason == "InitialSilenceTimeout" &&
                                        string.IsNullOrWhiteSpace(_sherpaService!.CurrentPartialTranscript);
                bool tooShortAndEmpty = reason != "SherpaEndpoint" &&
                                        recordedPcm.Length < 3200 &&
                                        string.IsNullOrWhiteSpace(_sherpaService!.CurrentPartialTranscript);

                if (noSpeechCaptured || tooShortAndEmpty)
                {
                    OrbitLogger.Info(LogCategory, $"Skipping Sherpa finalization (no speech captured: reason='{reason}', bytes={recordedPcm.Length}).");
                    _sherpaService!.CancelStreamingSession();
                    CurrentState = VoiceSessionState.Completed;
                    CurrentState = VoiceSessionState.Idle;
                    return;
                }
            }
            else if (reason == "InitialSilenceTimeout" || _transcriptionService == null || recordedPcm.Length < 3200)
            {
                OrbitLogger.Info(LogCategory, $"Skipping Whisper transcription (initial silence timeout or short buffer: reason='{reason}', bytes={recordedPcm.Length}).");
                CurrentState = VoiceSessionState.Completed;
                CurrentState = VoiceSessionState.Idle;
                return;
            }

            CurrentState = VoiceSessionState.Processing;

            if (_transcriptionCts == null || _transcriptionCts.IsCancellationRequested)
            {
                _transcriptionCts?.Dispose();
                _transcriptionCts = new CancellationTokenSource();
            }
            token = _transcriptionCts.Token;
        }

        // Run STT finalization/inference off the UI thread
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                string recognized = useSherpa
                    ? await _sherpaService!.FinalizeStreamingSessionAsync(token).ConfigureAwait(false)
                    : await _transcriptionService!.TranscribePcm16Async(recordedPcm, token).ConfigureAwait(false);

                lock (_stateLock)
                {
                    if (token.IsCancellationRequested || sessionId != _sessionCounter || _currentState != VoiceSessionState.Processing)
                    {
                        OrbitLogger.Debug(LogCategory, "Discarded transcription for cancelled or superseded session.");
                        return;
                    }

                    OrbitLogger.Info(LogCategory, $"Transcription received (length={recognized?.Length ?? 0}).");
                    TranscriptionReceived?.Invoke(this, recognized);
                    CurrentState = VoiceSessionState.Completed;
                    CurrentState = VoiceSessionState.Idle;
                }
            }
            catch (OperationCanceledException)
            {
                OrbitLogger.Debug(LogCategory, "Transcription was cancelled.");
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, $"Transcription failed: {ex.Message}", ex);
                lock (_stateLock)
                {
                    if (sessionId == _sessionCounter)
                    {
                        CurrentState = VoiceSessionState.Error;
                        CurrentState = VoiceSessionState.Idle;
                    }
                }
            }
        });
    }

    public void CancelSession()
    {
        lock (_stateLock)
        {
            if (_currentState == VoiceSessionState.Idle) return;

            OrbitLogger.Info(LogCategory, "Cancelling voice session immediately and purging buffers...");
            Interlocked.Increment(ref _sessionCounter);
            _transcriptionCts?.Cancel();
            _transcriptionCts?.Dispose();
            _transcriptionCts = null;

            _vad.Stop();
            _captureService.CancelCapture();
            _sherpaService?.CancelStreamingSession();

            CurrentState = VoiceSessionState.Cancelled;
            CurrentState = VoiceSessionState.Idle;
        }
    }

    private void OnAudioLevelUpdated(object? sender, float intensity)
    {
        if (CurrentState != VoiceSessionState.Listening) return;

        _vad.ProcessIntensity(intensity);
        AudioLevelUpdated?.Invoke(this, intensity);
    }

    private void OnAudioSamplesCaptured(object? sender, float[] samples)
    {
        if (CurrentState != VoiceSessionState.Listening || _sherpaService == null) return;

        _sherpaService.EnqueueAudioChunk(samples);
    }

    private void OnSherpaPartialTranscriptUpdated(object? sender, string partialText)
    {
        if (CurrentState != VoiceSessionState.Listening) return;

        if (!string.IsNullOrWhiteSpace(partialText))
        {
            _vad.MarkSpeechDetected();
        }

        // Informational only: never triggers commands or Qwen
        PartialTranscriptionReceived?.Invoke(this, partialText);
    }

    private void OnSherpaEndpointDetected(object? sender, string finalText)
    {
        OrbitLogger.Info(LogCategory, "Sherpa-ONNX endpoint detected. Finalizing active voice session.");
        StopSession("SherpaEndpoint");
    }

    private void OnCaptureErrorOccurred(object? sender, string errorMessage)
    {
        OrbitLogger.Error(LogCategory, $"Capture error encountered: {errorMessage}");
        lock (_stateLock)
        {
            _vad.Stop();
            _sherpaService?.CancelStreamingSession();
            CurrentState = VoiceSessionState.Error;
        }
    }

    private void OnVadSpeechStarted(object? sender, EventArgs e)
    {
        OrbitLogger.Info(LogCategory, "Voice utterance actively receiving speech.");
    }

    private void OnVadUtteranceCompleted(object? sender, string reason)
    {
        OrbitLogger.Info(LogCategory, $"VAD signaled completion ({reason}). Finalizing session.");
        StopSession(reason);
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;

            _captureService.AudioLevelUpdated -= OnAudioLevelUpdated;
            _captureService.CaptureErrorOccurred -= OnCaptureErrorOccurred;

            if (_sherpaService != null)
            {
                _captureService.AudioSamplesCaptured -= OnAudioSamplesCaptured;
                _sherpaService.PartialTranscriptUpdated -= OnSherpaPartialTranscriptUpdated;
                _sherpaService.EndpointDetected -= OnSherpaEndpointDetected;
                _sherpaService.CancelStreamingSession();
            }

            _vad.SpeechStarted -= OnVadSpeechStarted;
            _vad.UtteranceCompleted -= OnVadUtteranceCompleted;

            _transcriptionCts?.Cancel();
            _transcriptionCts?.Dispose();
            _transcriptionCts = null;

            _vad.Stop();
            _captureService.Dispose();
        }
    }
}

