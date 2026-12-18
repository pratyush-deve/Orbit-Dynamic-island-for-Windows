using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Platform.Windows;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Providers;
using Orbit.Services.DesktopInteraction;

namespace Orbit.Services.Voice;

public enum VoiceConversationState
{
    Idle,
    Starting,
    Listening,
    UtteranceDetected,
    Finalizing,
    Submitting,
    Processing,
    ExecutingDesktopAction,
    AwaitingApproval,
    Speaking,
    Stopping,
    Error
}

public sealed record VoiceConversationUtterance(
    string UtteranceId,
    string ConversationId,
    string Text,
    DateTime FinalizedAtUtc);

/// <summary>
/// Coordinates native Windows voice conversations triggered by the Copilot key:
/// keeps WASAPI + Sherpa-ONNX streaming active between utterances while submitting finalized
/// utterances sequentially in strict FIFO order to Antigravity ACP (Computer-Use Orchestration V2).
/// </summary>
public sealed class VoiceConversationCoordinator : IDisposable
{
    private const string LogCategory = "VOICE_CONVERSATION";
    private const int MinMeaningfulChars = 2;

    private readonly IVoiceSessionManager _voiceSessionManager;
    private readonly IAiAssistantService _aiAssistantService;
    private readonly IGlobalHotkeyService? _hotkeyService;
    private readonly IDesktopActionExecutor? _desktopActionExecutor;
    private readonly object _lock = new();

    private Channel<VoiceConversationUtterance> _utteranceQueue;
    private CancellationTokenSource _queueWorkerCts = new();
    private CancellationTokenSource? _activeAiCts;
    private Task _queueWorkerTask;

    private VoiceConversationState _state = VoiceConversationState.Idle;
    private string? _activeConversationId;
    private bool _isMicActive;
    private bool _isFinalizingStop;
    private bool _isProcessingAi;
    private int _queuedCount;
    private string _lastSubmittedText = string.Empty;
    private DateTime _lastSubmittedUtc = DateTime.MinValue;
    private bool _disposed;

    public bool IsBusy
    {
        get { lock (_lock) return _isFinalizingStop || _isProcessingAi || _queuedCount > 0; }
    }

    public event Action<VoiceConversationState>? StateChanged;
    public event Action<bool>? MicActiveChanged;
    public event Action<string>? PartialTranscriptChanged;
    public event Action<VoiceConversationUtterance>? UtteranceQueued;
    public event Action<string, string>? UtteranceCompleted;
    public event Action<string>? ConversationError;

    public VoiceConversationState CurrentState
    {
        get { lock (_lock) return _state; }
    }

    public bool IsMicActive
    {
        get { lock (_lock) return _isMicActive; }
    }

    public string? ActiveConversationId
    {
        get { lock (_lock) return _activeConversationId; }
    }

    public VoiceConversationCoordinator(
        IVoiceSessionManager voiceSessionManager,
        IAiAssistantService aiAssistantService,
        IGlobalHotkeyService? hotkeyService = null,
        IDesktopActionExecutor? desktopActionExecutor = null)
    {
        _voiceSessionManager = voiceSessionManager ?? throw new ArgumentNullException(nameof(voiceSessionManager));
        _aiAssistantService = aiAssistantService ?? throw new ArgumentNullException(nameof(aiAssistantService));
        _hotkeyService = hotkeyService;
        _desktopActionExecutor = desktopActionExecutor;

        _utteranceQueue = Channel.CreateBounded<VoiceConversationUtterance>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _voiceSessionManager.PartialTranscriptionReceived += OnPartialTranscriptionReceived;
        _voiceSessionManager.ContinuousUtteranceFinalized += OnContinuousUtteranceFinalized;
        _voiceSessionManager.StateChanged += OnVoiceSessionStateChanged;

        _aiAssistantService.ToolActivityUpdated += OnAiToolActivityUpdated;
        if (_desktopActionExecutor != null)
        {
            _desktopActionExecutor.StatusChanged += OnDesktopStatusChanged;
        }
        if (_hotkeyService != null)
        {
            _hotkeyService.CopilotKeyActivated += OnCopilotKeyActivated;
        }

        _queueWorkerTask = Task.Run(() => ProcessQueueLoopAsync(_queueWorkerCts.Token));
    }

    private void OnCopilotKeyActivated()
    {
        ToggleConversation();
    }

    public bool ToggleConversation()
    {
        if (IsMicActive)
        {
            StopConversation();
            return false;
        }

        return StartConversation();
    }

    public bool StartConversation()
    {
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VoiceConversationCoordinator));
            if (_isMicActive) return true;

            SetStateLocked(VoiceConversationState.Starting);
            _activeConversationId ??= $"voice-conv-{Guid.NewGuid():N}";
            _lastSubmittedText = string.Empty;
            _lastSubmittedUtc = DateTime.MinValue;
        }

        if (!_voiceSessionManager.StartConversationSession())
        {
            lock (_lock)
            {
                _isMicActive = false;
                SetStateLocked(VoiceConversationState.Error);
            }
            ConversationError?.Invoke("Failed to start microphone capture for voice conversation.");
            MicActiveChanged?.Invoke(false);
            return false;
        }

        lock (_lock)
        {
            _isMicActive = true;
            SetStateLocked(VoiceConversationState.Listening);
        }
        MicActiveChanged?.Invoke(true);
        OrbitLogger.Info(LogCategory, $"Voice conversation started (conversationId='{_activeConversationId}').");
        return true;
    }

    /// <summary>
    /// Stops microphone capture and Sherpa streaming while intentionally preserving any
    /// already-submitted in-flight AI request.
    /// </summary>
    public void StopConversation()
    {
        bool wasActive;
        lock (_lock)
        {
            wasActive = _isMicActive;
            if (!wasActive) return;
            _isMicActive = false;
            _isFinalizingStop = true;
            SetStateLocked(VoiceConversationState.Stopping);
        }

        MicActiveChanged?.Invoke(false);
        _voiceSessionManager.StopConversationSession();

        // Keep _isFinalizingStop true briefly while Sherpa finishes draining on its background thread
        // so the green binary working animation never flickers off between mic-stop and AI-start.
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            lock (_lock)
            {
                _isFinalizingStop = false;
                if (!_isMicActive && !_isProcessingAi && _queuedCount == 0 && _state == VoiceConversationState.Stopping)
                {
                    SetStateLocked(VoiceConversationState.Idle);
                }
            }
            StateChanged?.Invoke(CurrentState);
        });

        OrbitLogger.Info(LogCategory, "Voice conversation microphone stopped.");
    }

    /// <summary>
    /// Cancels any currently running AI request independently of the microphone state.
    /// </summary>
    public void CancelActiveAiTask()
    {
        lock (_lock)
        {
            try { _activeAiCts?.Cancel(); } catch { }
        }
        _aiAssistantService.CancelActiveGeneration();
    }

    internal bool EnqueueFinalizedUtterance(string? rawText)
    {
        string trimmed = rawText?.Trim() ?? string.Empty;
        if (trimmed.Length < MinMeaningfulChars)
        {
            return false;
        }

        VoiceConversationUtterance utterance;
        lock (_lock)
        {
            if (string.Equals(trimmed, _lastSubmittedText, StringComparison.Ordinal) &&
                (DateTime.UtcNow - _lastSubmittedUtc).TotalSeconds < 2.0)
            {
                return false;
            }

            _lastSubmittedText = trimmed;
            _lastSubmittedUtc = DateTime.UtcNow;
            string convId = _activeConversationId ?? $"voice-conv-{Guid.NewGuid():N}";
            _activeConversationId = convId;
            utterance = new VoiceConversationUtterance(
                Guid.NewGuid().ToString("N"),
                convId,
                trimmed,
                DateTime.UtcNow);
        }

        if (_utteranceQueue.Writer.TryWrite(utterance))
        {
            lock (_lock) { _queuedCount++; }
            UtteranceQueued?.Invoke(utterance);
            return true;
        }

        return false;
    }

    private async Task ProcessQueueLoopAsync(CancellationToken workerCt)
    {
        try
        {
            await foreach (var utterance in _utteranceQueue.Reader.ReadAllAsync(workerCt).ConfigureAwait(false))
            {
                CancellationTokenSource aiCts;
                lock (_lock)
                {
                    if (_queuedCount > 0) _queuedCount--;
                    _isProcessingAi = true;
                    _activeAiCts?.Dispose();
                    _activeAiCts = CancellationTokenSource.CreateLinkedTokenSource(workerCt);
                    aiCts = _activeAiCts;
                    SetStateLocked(VoiceConversationState.Submitting);
                }

                try
                {
                    lock (_lock) { SetStateLocked(VoiceConversationState.Processing); }

                    string response = await _aiAssistantService.ProcessVoiceTranscriptionAsync(
                        transcription: utterance.Text,
                        preferredBackendId: AntigravityAcpBackendProvider.ProviderId,
                        conversationId: utterance.ConversationId,
                        origin: "Desktop",
                        cancellationToken: aiCts.Token).ConfigureAwait(false);

                    UtteranceCompleted?.Invoke(utterance.UtteranceId, response);
                }
                catch (OperationCanceledException) when (!workerCt.IsCancellationRequested)
                {
                    ConversationError?.Invoke("AI task cancelled.");
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Utterance '{utterance.UtteranceId}' failed: {ex.Message}");
                    ConversationError?.Invoke(ex.Message);
                }
                finally
                {
                    lock (_lock)
                    {
                        _isProcessingAi = false;
                        SetStateLocked(_isMicActive ? VoiceConversationState.Listening : VoiceConversationState.Idle);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private void OnPartialTranscriptionReceived(object? sender, string partial)
    {
        if (!IsMicActive) return;
        if (!string.IsNullOrWhiteSpace(partial))
        {
            lock (_lock)
            {
                if (_state == VoiceConversationState.Listening)
                {
                    SetStateLocked(VoiceConversationState.UtteranceDetected);
                }
            }
        }
        PartialTranscriptChanged?.Invoke(partial);
    }

    private void OnContinuousUtteranceFinalized(object? sender, string finalizedText)
    {
        lock (_lock)
        {
            if (_state is VoiceConversationState.Listening or VoiceConversationState.UtteranceDetected)
            {
                SetStateLocked(VoiceConversationState.Finalizing);
            }
        }

        if (!EnqueueFinalizedUtterance(finalizedText))
        {
            lock (_lock)
            {
                if (_state == VoiceConversationState.Finalizing)
                {
                    SetStateLocked(_isMicActive ? VoiceConversationState.Listening : VoiceConversationState.Idle);
                }
            }
        }
    }

    private void OnVoiceSessionStateChanged(object? sender, VoiceSessionState voiceState)
    {
        if (voiceState == VoiceSessionState.Error)
        {
            lock (_lock)
            {
                _isMicActive = false;
                SetStateLocked(VoiceConversationState.Error);
            }
            MicActiveChanged?.Invoke(false);
            ConversationError?.Invoke("Microphone capture encountered an error.");
        }
    }

    private void OnAiToolActivityUpdated(AiToolActivity activity)
    {
        lock (_lock)
        {
            if (_state is VoiceConversationState.Processing or VoiceConversationState.ExecutingDesktopAction)
            {
                SetStateLocked(VoiceConversationState.ExecutingDesktopAction);
            }
        }
    }

    private void OnDesktopStatusChanged(DesktopExecutionStatusUpdate update)
    {
        lock (_lock)
        {
            if (!_isMicActive && _state == VoiceConversationState.Idle) return;

            if (update.Status == DesktopExecutionStatus.WaitingForApproval)
            {
                SetStateLocked(VoiceConversationState.AwaitingApproval);
            }
            else if (update.Status == DesktopExecutionStatus.Executing)
            {
                SetStateLocked(VoiceConversationState.ExecutingDesktopAction);
            }
        }
    }

    private void SetStateLocked(VoiceConversationState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(next);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _isMicActive = false;
        }

        if (_hotkeyService != null)
        {
            _hotkeyService.CopilotKeyActivated -= OnCopilotKeyActivated;
        }
        if (_desktopActionExecutor != null)
        {
            _desktopActionExecutor.StatusChanged -= OnDesktopStatusChanged;
        }
        _aiAssistantService.ToolActivityUpdated -= OnAiToolActivityUpdated;
        _voiceSessionManager.PartialTranscriptionReceived -= OnPartialTranscriptionReceived;
        _voiceSessionManager.ContinuousUtteranceFinalized -= OnContinuousUtteranceFinalized;
        _voiceSessionManager.StateChanged -= OnVoiceSessionStateChanged;

        _utteranceQueue.Writer.TryComplete();
        try { _queueWorkerCts.Cancel(); } catch { }
        try { _activeAiCts?.Cancel(); } catch { }
        _queueWorkerCts.Dispose();
        _activeAiCts?.Dispose();
    }
}
