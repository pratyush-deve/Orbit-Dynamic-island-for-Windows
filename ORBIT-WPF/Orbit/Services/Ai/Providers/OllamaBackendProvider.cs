using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Ai.Providers;

/// <summary>
/// AI Backend Provider implementation for local Ollama running Qwen 2.5 3B.
/// Encapsulates model lifecycle, health checks, server management, and streaming token dispatch.
/// </summary>
public sealed class OllamaBackendProvider : IAiBackendProvider
{
    private const string LogCategory = "OLLAMA_PROVIDER";

    public const string ProviderId = "ollama-qwen";
    public const string DefaultModel = "qwen2.5:3b";

    private readonly IOllamaClient _ollamaClient;
    private readonly IOllamaServerManager? _serverManager;
    private readonly IModelLifecycleManager? _lifecycleManager;
    private readonly object _statusLock = new();

    private AiBackendStatus _currentStatus;
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    /// <summary>
    /// Event raised when the backend operational status changes.
    /// </summary>
    public event Action<AiBackendStatus>? StatusChanged;

    public AiBackendInfo Info { get; } = new(
        BackendId: ProviderId,
        DisplayName: "Local Qwen 2.5",
        Description: "Local on-device reasoning powered by Ollama and Qwen 2.5 (3B parameters).",
        SupportsStreaming: true,
        RequiresProject: false
    );

    public OllamaBackendProvider(
        IOllamaClient ollamaClient,
        IOllamaServerManager? serverManager = null,
        IModelLifecycleManager? lifecycleManager = null)
    {
        _ollamaClient = ollamaClient ?? throw new ArgumentNullException(nameof(ollamaClient));
        _serverManager = serverManager;
        _lifecycleManager = lifecycleManager;

        _currentStatus = new AiBackendStatus(
            AiBackendState.Uninitialized,
            IsAvailable: false,
            Message: "Provider instantiated."
        );
    }

    public AiBackendStatus GetStatus()
    {
        lock (_statusLock)
        {
            return _currentStatus;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await CheckHealthAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        lock (_statusLock)
        {
            _currentStatus = _currentStatus with { State = AiBackendState.Initializing, Message = "Checking Ollama health..." };
        }

        AiBackendStatus newStatus;
        try
        {
            bool healthy = await _ollamaClient.CheckServiceHealthAsync(cancellationToken).ConfigureAwait(false);
            if (!healthy && _serverManager != null)
            {
                OrbitLogger.Info(LogCategory, "Ollama client reported offline. Attempting server startup/recovery check...");
                healthy = await _serverManager.EnsureServerRunningAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!healthy)
            {
                newStatus = new AiBackendStatus(
                    AiBackendState.Offline,
                    IsAvailable: false,
                    Message: "Ollama is currently offline. Please ensure Ollama is running on your machine."
                );
            }
            else if (_serverManager != null && !_serverManager.IsModelReady)
            {
                string diag = _serverManager.ModelDiagnosticMessage ?? $"Model '{DefaultModel}' is not ready.";
                newStatus = new AiBackendStatus(
                    AiBackendState.Degraded,
                    IsAvailable: false,
                    Message: diag
                );
            }
            else
            {
                newStatus = new AiBackendStatus(
                    AiBackendState.Ready,
                    IsAvailable: true,
                    Message: $"Connected to Ollama ({DefaultModel} ready)."
                );
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Health check failed: {ex.Message}", ex);
            newStatus = new AiBackendStatus(
                AiBackendState.Error,
                IsAvailable: false,
                Message: $"Error checking Ollama health: {ex.Message}"
            );
        }

        lock (_statusLock)
        {
            _currentStatus = newStatus;
        }

        StatusChanged?.Invoke(newStatus);
        return newStatus;
    }

    public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
        IEnumerable<AiChatMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(OllamaBackendProvider));

        CancellationTokenSource linkedCts;
        lock (_statusLock)
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _activeCts;
        }

        _lifecycleManager?.NotifyGenerationStarted();

        // Ensure healthy status before streaming
        var status = await CheckHealthAsync(linkedCts.Token).ConfigureAwait(false);
        if (!status.IsAvailable)
        {
            _lifecycleManager?.NotifyGenerationCompleted();
            yield return new AiResponseChunk(
                Content: status.Message ?? "Ollama engine is unavailable.",
                Kind: AiChunkKind.Error
            );
            yield break;
        }

        var channel = Channel.CreateUnbounded<AiResponseChunk>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = true
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await _ollamaClient.StreamChatAsync(
                    messages,
                    chunk =>
                    {
                        if (linkedCts.IsCancellationRequested) return;
                        channel.Writer.TryWrite(new AiResponseChunk(chunk, AiChunkKind.Text));
                    },
                    DefaultModel,
                    linkedCts.Token).ConfigureAwait(false);

                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                channel.Writer.TryComplete(new OperationCanceledException(linkedCts.Token));
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, $"Ollama streaming failed: {ex.Message}", ex);
                channel.Writer.TryWrite(new AiResponseChunk(ex.Message, AiChunkKind.Error));
                channel.Writer.TryComplete(ex);
            }
            finally
            {
                _lifecycleManager?.NotifyGenerationCompleted();
            }
        }, linkedCts.Token);

        while (await channel.Reader.WaitToReadAsync(linkedCts.Token).ConfigureAwait(false))
        {
            while (channel.Reader.TryRead(out var chunk))
            {
                yield return chunk;
            }
        }
    }

    public void CancelActiveGeneration()
    {
        lock (_statusLock)
        {
            _activeCts?.Cancel();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelActiveGeneration();
        _activeCts?.Dispose();
        _activeCts = null;
    }
}
