using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.Ai;
using Orbit.Services.Ai.Providers;
using Orbit.Services.Commands;
using Xunit;

namespace Orbit.Tests;

public class AiBackendRegistryAndProviderTests
{
    private sealed class FakeTestProvider : IAiBackendProvider
    {
        public AiBackendInfo Info { get; }
        public bool IsHealthy { get; set; } = true;
        public bool WasCancelled { get; private set; }
        public List<string> ChunksToEmit { get; set; } = new() { "Chunk1 ", "Chunk2" };
        public event Action<AiBackendStatus>? StatusChanged;

        public FakeTestProvider(string id, string name)
        {
            Info = new AiBackendInfo(id, name, "Test Provider");
        }

        public AiBackendStatus GetStatus() =>
            new(IsHealthy ? AiBackendState.Ready : AiBackendState.Offline, IsHealthy);

        public Task<AiBackendStatus> CheckHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(GetStatus());

        public Task InitializeAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<AiResponseChunk> StreamChatAsync(
            IEnumerable<AiChatMessage> messages,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!IsHealthy)
            {
                yield return new AiResponseChunk("Provider offline", AiChunkKind.Error);
                yield break;
            }

            foreach (var chunk in ChunksToEmit)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }
                yield return new AiResponseChunk(chunk, AiChunkKind.Text);
            }
        }

        public void CancelActiveGeneration()
        {
            WasCancelled = true;
        }

        public void Dispose() { }
    }

    [Fact]
    public void AiBackendRegistry_RegistersAndResolvesProviders()
    {
        var registry = new AiBackendRegistry();
        var p1 = new FakeTestProvider("ollama-qwen", "Local Qwen");
        var p2 = new FakeTestProvider("antigravity-acp", "Antigravity ACP");

        registry.RegisterProvider(p1);
        registry.RegisterProvider(p2);

        var all = registry.GetAllProviders();
        Assert.Equal(2, all.Count);
        Assert.Same(p1, registry.GetProvider("ollama-qwen"));
        Assert.Same(p2, registry.GetProvider("antigravity-acp"));
        Assert.Same(p1, registry.ActiveProvider);
    }

    [Fact]
    public void AiBackendRegistry_SwitchesActiveProviderAndFiresEvent()
    {
        var registry = new AiBackendRegistry();
        var p1 = new FakeTestProvider("ollama-qwen", "Local Qwen");
        var p2 = new FakeTestProvider("antigravity-acp", "Antigravity ACP");

        registry.RegisterProvider(p1);
        registry.RegisterProvider(p2);

        IAiBackendProvider? switchedTo = null;
        registry.ActiveBackendChanged += p => switchedTo = p;

        bool success = registry.SetActiveProvider("antigravity-acp");

        Assert.True(success);
        Assert.Same(p2, registry.ActiveProvider);
        Assert.Same(p2, switchedTo);

        // Unknown provider returns false
        Assert.False(registry.SetActiveProvider("non-existent"));
        Assert.Same(p2, registry.ActiveProvider);
    }

    [Fact]
    public async Task AiAssistantService_WorksThroughRegistryAndProvider()
    {
        var fakeProvider = new FakeTestProvider("ollama-qwen", "Local Qwen");
        fakeProvider.ChunksToEmit = new() { "Hello ", "from ", "provider!" };

        var registry = new AiBackendRegistry(new[] { fakeProvider });
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(registry, appRegistry);

        Assert.Same(fakeProvider, aiService.ActiveBackend);

        var tokens = new List<string>();
        aiService.TokenReceived += t => tokens.Add(t);

        string response = await aiService.ProcessVoiceTranscriptionAsync("Test prompt");

        Assert.Equal("Hello from provider!", response);
        Assert.Equal(3, tokens.Count);
    }

    [Fact]
    public async Task AiAssistantService_HandlesProviderErrorState()
    {
        var fakeProvider = new FakeTestProvider("ollama-qwen", "Local Qwen")
        {
            IsHealthy = false
        };

        var registry = new AiBackendRegistry(new[] { fakeProvider });
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(registry, appRegistry);

        string? failedMsg = null;
        aiService.GenerationFailed += err => failedMsg = err;

        string response = await aiService.ProcessVoiceTranscriptionAsync("Test prompt");

        Assert.NotNull(failedMsg);
        Assert.Contains("offline", response, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AiAssistantService_CancelsProviderActiveGeneration()
    {
        var fakeProvider = new FakeTestProvider("ollama-qwen", "Local Qwen");
        var registry = new AiBackendRegistry(new[] { fakeProvider });
        var appRegistry = new AppRegistry();

        using var aiService = new AiAssistantService(registry, appRegistry);

        aiService.CancelActiveGeneration();
        Assert.True(fakeProvider.WasCancelled);
    }
}
