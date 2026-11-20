using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Ai;

/// <summary>
/// Contract for managing and discovering AI backend providers.
/// </summary>
public interface IAiBackendRegistry : IDisposable
{
    /// <summary>
    /// Event raised when the active backend changes or a provider's availability updates.
    /// </summary>
    event Action<IAiBackendProvider>? ActiveBackendChanged;

    /// <summary>
    /// Gets all registered AI backend providers.
    /// </summary>
    IReadOnlyList<IAiBackendProvider> GetAllProviders();

    /// <summary>
    /// Resolves a backend provider by its identifier.
    /// </summary>
    IAiBackendProvider? GetProvider(string backendId);

    /// <summary>
    /// Gets or sets the default active AI backend provider.
    /// </summary>
    IAiBackendProvider ActiveProvider { get; }

    /// <summary>
    /// Registers a provider into the registry.
    /// </summary>
    void RegisterProvider(IAiBackendProvider provider);

    /// <summary>
    /// Selects the active provider by its identifier.
    /// </summary>
    bool SetActiveProvider(string backendId);

    /// <summary>
    /// Initializes all registered providers.
    /// </summary>
    Task InitializeAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Central registry of available AI backend providers.
/// Encapsulates provider lookup and active provider state, preparing ORBIT for multi-backend support.
/// </summary>
public sealed class AiBackendRegistry : IAiBackendRegistry
{
    private const string LogCategory = "AI_REGISTRY";

    private readonly ConcurrentDictionary<string, IAiBackendProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private IAiBackendProvider? _activeProvider;
    private readonly object _lock = new();
    private bool _disposed;

    public event Action<IAiBackendProvider>? ActiveBackendChanged;

    public AiBackendRegistry(IEnumerable<IAiBackendProvider>? initialProviders = null)
    {
        if (initialProviders != null)
        {
            foreach (var provider in initialProviders)
            {
                RegisterProvider(provider);
            }
        }
    }

    public IReadOnlyList<IAiBackendProvider> GetAllProviders()
    {
        return _providers.Values.ToList().AsReadOnly();
    }

    public IAiBackendProvider? GetProvider(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId)) return null;
        _providers.TryGetValue(backendId, out var provider);
        return provider;
    }

    public IAiBackendProvider ActiveProvider
    {
        get
        {
            lock (_lock)
            {
                if (_activeProvider != null) return _activeProvider;
                _activeProvider = _providers.Values.FirstOrDefault();
                if (_activeProvider == null)
                {
                    throw new InvalidOperationException("No AI backend provider has been registered in the registry.");
                }
                return _activeProvider;
            }
        }
    }

    public void RegisterProvider(IAiBackendProvider provider)
    {
        if (provider == null) throw new ArgumentNullException(nameof(provider));

        _providers[provider.Info.BackendId] = provider;
        OrbitLogger.Info(LogCategory, $"Registered AI backend provider: {provider.Info.BackendId} ('{provider.Info.DisplayName}')");

        lock (_lock)
        {
            if (_activeProvider == null)
            {
                _activeProvider = provider;
            }
        }
    }

    public bool SetActiveProvider(string backendId)
    {
        var provider = GetProvider(backendId);
        if (provider == null)
        {
            OrbitLogger.Warn(LogCategory, $"Cannot set active AI provider. Unknown backend: '{backendId}'");
            return false;
        }

        lock (_lock)
        {
            if (ReferenceEquals(_activeProvider, provider)) return true;
            _activeProvider = provider;
        }

        OrbitLogger.Info(LogCategory, $"Active AI backend provider switched to: '{provider.Info.BackendId}'");
        ActiveBackendChanged?.Invoke(provider);
        return true;
    }

    public async Task InitializeAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var provider in _providers.Values)
        {
            try
            {
                await provider.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error initializing provider '{provider.Info.BackendId}': {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var provider in _providers.Values)
        {
            try
            {
                provider.Dispose();
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error disposing provider '{provider.Info.BackendId}': {ex.Message}");
            }
        }
        _providers.Clear();
    }
}
