using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Ai.Persistence;
using Orbit.Services.Mobile;
using Orbit.Services.Mobile.Firebase;
using Xunit;

namespace Orbit.Tests;

public sealed class FirebaseAiSyncTests
{
    private sealed class FakeFirebaseAuthService : IFirebaseAuthService
    {
        public string? CurrentUid => "win-uid-1";
        public bool IsAuthenticated => true;
        public Task<string?> EnsureAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult<string?>("win-uid-1");
        public Task<string?> GetValidIdTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>("fake-id-token");
        public void Dispose() { }
    }

    private sealed class RecordedRequest
    {
        public string Method { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string Body { get; init; } = string.Empty;
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Requests.Enqueue(new RecordedRequest
            {
                Method = request.Method.Method,
                Path = path,
                Body = body
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FakeMobileAiService : IMobileAiService
    {
        public event Action<MobileAiEvent>? LiveAiEventOccurred;
        public MobilePermissionMode PermissionMode { get; set; } = MobilePermissionMode.AutoApproveSafe;

        public ConcurrentDictionary<string, MobileAiConversation> Conversations { get; } = new();
        public ConcurrentDictionary<string, List<MobileAiMessage>> Messages { get; } = new();
        public List<string> CancelledConversations { get; } = new();
        public int StreamCallCount;
        public Func<string, string, string?, string?, CancellationToken, IAsyncEnumerable<MobileAiEvent>>? CustomStreamHandler { get; set; }
        public Func<string, string, Task<bool>>? PermissionResolveHandler { get; set; }

        public Task<MobileAiStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new MobileAiStatus(true, "ready", "antigravity-acp", "Ready", PermissionMode.ToString()));

        public Task<IReadOnlyList<MobileAiConversation>> GetConversationsAsync(string? origin = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MobileAiConversation>>(Conversations.Values.ToList());

        public Task<MobileAiConversation?> GetConversationAsync(string conversationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Conversations.TryGetValue(conversationId, out var conv) ? conv : null);

        public Task<IReadOnlyList<MobileAiMessage>> GetMessagesAsync(string conversationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MobileAiMessage>>(Messages.TryGetValue(conversationId, out var list) ? list : new List<MobileAiMessage>());

        public Task<MobileAiConversation> CreateConversationAsync(string? title = null, string origin = "Mobile", string? conversationId = null, CancellationToken cancellationToken = default)
        {
            string id = string.IsNullOrWhiteSpace(conversationId) ? Guid.NewGuid().ToString("N") : conversationId;
            var now = DateTime.UtcNow;
            var conv = new MobileAiConversation(id, title ?? "New Chat", "antigravity-acp", null, now, now, false, false, origin);
            Conversations[id] = conv;
            return Task.FromResult(conv);
        }

        public Task<MobileAiConversation?> RenameConversationAsync(string conversationId, string newTitle, CancellationToken cancellationToken = default)
        {
            if (!Conversations.TryGetValue(conversationId, out var existing)) return Task.FromResult<MobileAiConversation?>(null);
            var updated = existing with { Title = newTitle, UpdatedAtUtc = DateTime.UtcNow };
            Conversations[conversationId] = updated;
            LiveAiEventOccurred?.Invoke(new MobileAiEvent("conversation_updated", conversationId, Text: newTitle));
            return Task.FromResult<MobileAiConversation?>(updated);
        }

        public Task SoftDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default)
        {
            Conversations.TryRemove(conversationId, out _);
            LiveAiEventOccurred?.Invoke(new MobileAiEvent("conversation_deleted", conversationId));
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<MobileAiEvent> StreamPromptAsync(
            string conversationId,
            string prompt,
            string? userMessageId = null,
            string? assistantMessageId = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref StreamCallCount);
            if (CustomStreamHandler != null)
            {
                await foreach (var ev in CustomStreamHandler(conversationId, prompt, userMessageId, assistantMessageId, cancellationToken))
                {
                    yield return ev;
                }
                yield break;
            }

            yield return new MobileAiEvent("chunk", conversationId, assistantMessageId, Text: "Hello ");
            yield return new MobileAiEvent("chunk", conversationId, assistantMessageId, Text: "world!");
            yield return new MobileAiEvent("complete", conversationId, assistantMessageId, Text: "Hello world!");
        }

        public Task<bool> ResolvePermissionAsync(string requestId, string optionId) =>
            PermissionResolveHandler != null ? PermissionResolveHandler(requestId, optionId) : Task.FromResult(true);

        public void CancelActiveGeneration(string conversationId) => CancelledConversations.Add(conversationId);

        public void Dispose() { }
    }

    private static FirebaseAiSyncService CreateService(
        RecordingHttpHandler handler,
        FakeMobileAiService aiService,
        TimeSpan? flushInterval = null,
        int batchChars = 128,
        TimeSpan? retention = null)
    {
        return new FirebaseAiSyncService(
            new FakeFirebaseAuthService(),
            aiService,
            new HttpClient(handler),
            "https://test.firebaseio.com",
            chunkFlushInterval: flushInterval ?? TimeSpan.FromMilliseconds(150),
            chunkBatchThresholdChars: batchChars,
            completedStreamRetention: retention ?? TimeSpan.FromMinutes(7),
            statusPublishInterval: TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ConversationCommands_CreateRenameFetchDelete_AndPolicy_WorkAndPublish()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        using var svc = CreateService(handler, ai);

        // Create
        var createRes = await svc.HandleCommandAsync("link1", "cmd1", "ai.conversation.create", """{"conversationId":"conv1","title":"Initial"}""");
        Assert.True(createRes.Ok);
        Assert.True(ai.Conversations.ContainsKey("conv1"));
        Assert.Contains(handler.Requests, r => r.Method == "PUT" && r.Path == "/links/link1/ai/conversations/conv1.json");

        // Rename
        var renameRes = await svc.HandleCommandAsync("link1", "cmd2", "ai.conversation.rename", """{"conversationId":"conv1","title":"Renamed Chat"}""");
        Assert.True(renameRes.Ok);
        Assert.Equal("Renamed Chat", ai.Conversations["conv1"].Title);
        Assert.Contains(handler.Requests, r => r.Method == "PUT" && r.Path == "/links/link1/ai/conversations/conv1.json" && r.Body.Contains("Renamed Chat"));

        // Fetch
        ai.Messages["conv1"] = new List<MobileAiMessage>
        {
            new("m1", "conv1", "user", "Hi", DateTime.UtcNow, "completed"),
            new("m2", "conv1", "assistant", "Hello", DateTime.UtcNow, "completed")
        };
        var fetchRes = await svc.HandleCommandAsync("link1", "cmd3", "ai.conversation.fetch", """{"conversationId":"conv1","requestId":"req-99"}""");
        Assert.True(fetchRes.Ok);
        var syncReq = handler.Requests.FirstOrDefault(r => r.Path == "/links/link1/ai/sync/req-99.json");
        Assert.NotNull(syncReq);
        Assert.Contains("Hello", syncReq!.Body);

        // Policy & Permission
        var policyRes = await svc.HandleCommandAsync("link1", "cmd4", "ai.policy.set", """{"policy":"AlwaysAsk"}""");
        Assert.True(policyRes.Ok);
        Assert.Equal(MobilePermissionMode.AlwaysAsk, ai.PermissionMode);

        var permRes = await svc.HandleCommandAsync("link1", "cmd5", "ai.permission.resolve", """{"requestId":"p1","optionId":"allow"}""");
        Assert.True(permRes.Ok);

        // Delete
        var delRes = await svc.HandleCommandAsync("link1", "cmd6", "ai.conversation.delete", """{"conversationId":"conv1"}""");
        Assert.True(delRes.Ok);
        Assert.False(ai.Conversations.ContainsKey("conv1"));
        Assert.Contains(handler.Requests, r => r.Path == "/links/link1/ai/conversations/conv1.json" && r.Body.Contains("\"isDeleted\":true"));

        // Unsupported
        var badRes = await svc.HandleCommandAsync("link1", "cmd7", "ai.unknown", "{}");
        Assert.False(badRes.Ok);
    }

    [Fact]
    public async Task PromptStart_AcknowledgesImmediately_WhileStreamingRunsAsynchronously()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        var gate = new TaskCompletionSource<bool>();

        ai.CustomStreamHandler = (cid, prompt, uId, aId, ct) =>
        {
            return StreamImpl();
            async IAsyncEnumerable<MobileAiEvent> StreamImpl()
            {
                await gate.Task;
                yield return new MobileAiEvent("chunk", cid, aId, Text: "Delayed chunk");
                yield return new MobileAiEvent("complete", cid, aId, Text: "Delayed chunk");
            }
        };

        using var svc = CreateService(handler, ai);

        // HandleCommandAsync must return immediately without waiting for gate
        var startTask = svc.HandleCommandAsync("link1", "cmd1", "ai.prompt.start",
            """{"conversationId":"c1","prompt":"hello","userMessageId":"u1","assistantMessageId":"a1"}""");

        var completed = await Task.WhenAny(startTask, Task.Delay(1000));
        Assert.Same(startTask, completed);
        Assert.True((await startTask).Ok);

        // Stream header initialized immediately
        Assert.Contains(handler.Requests, r => r.Method == "PUT" && r.Path == "/links/link1/ai/streams/c1/a1.json");

        // Now release the AI stream and verify async completion
        gate.SetResult(true);
        await Task.Delay(250);

        Assert.Contains(handler.Requests, r => r.Path.StartsWith("/links/link1/ai/streams/c1/a1/events/") && r.Body.Contains("\"type\":\"complete\""));
    }

    [Fact]
    public async Task ChunkCoalescing_Sequencing_AndTerminalFlushing_PreserveOrderWithoutDataLoss()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        ai.CustomStreamHandler = (cid, prompt, uId, aId, ct) => StreamTokens();

        async IAsyncEnumerable<MobileAiEvent> StreamTokens()
        {
            // 5 small tokens totaling 15 chars (< 128 threshold), should coalesce into 1 chunk before tool event
            yield return new MobileAiEvent("chunk", "c1", "a1", Text: "One ");
            yield return new MobileAiEvent("chunk", "c1", "a1", Text: "Two ");
            yield return new MobileAiEvent("chunk", "c1", "a1", Text: "Three ");
            yield return new MobileAiEvent("tool", "c1", "a1", ToolCallId: "tc1", ToolName: "read_file", ToolStatus: "completed");
            yield return new MobileAiEvent("chunk", "c1", "a1", Text: "Tail");
            yield return new MobileAiEvent("complete", "c1", "a1", Text: "One Two Three Tail");
            await Task.CompletedTask;
        }

        using var svc = CreateService(handler, ai, flushInterval: TimeSpan.FromSeconds(5), batchChars: 128);
        var res = await svc.HandleCommandAsync("link1", "cmd1", "ai.prompt.start",
            """{"conversationId":"c1","prompt":"hi","userMessageId":"u1","assistantMessageId":"a1"}""");
        Assert.True(res.Ok);

        await Task.Delay(300);

        var eventWrites = handler.Requests
            .Where(r => r.Method == "PUT" && r.Path.StartsWith("/links/link1/ai/streams/c1/a1/events/"))
            .ToList();

        // Expect 4 events in exact sequence: 000001 (chunk "One Two Three "), 000002 (tool), 000003 (chunk "Tail"), 000004 (complete)
        Assert.Equal(4, eventWrites.Count);
        Assert.EndsWith("/000001.json", eventWrites[0].Path);
        Assert.Contains("One Two Three ", eventWrites[0].Body);
        Assert.EndsWith("/000002.json", eventWrites[1].Path);
        Assert.Contains("\"type\":\"tool\"", eventWrites[1].Body);
        Assert.EndsWith("/000003.json", eventWrites[2].Path);
        Assert.Contains("Tail", eventWrites[2].Body);
        Assert.EndsWith("/000004.json", eventWrites[3].Path);
        Assert.Contains("\"type\":\"complete\"", eventWrites[3].Body);

        // Verify final stream state and lastSeq = 4 for recovery
        Assert.Contains(handler.Requests, r => r.Method == "PATCH" && r.Path == "/links/link1/ai/streams/c1/a1.json" && r.Body.Contains("\"state\":\"completed\"") && r.Body.Contains("\"lastSeq\":4"));
    }

    [Fact]
    public async Task DuplicatePromptStart_IsHandledIdempotently()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        using var svc = CreateService(handler, ai);

        string payload = """{"conversationId":"c1","prompt":"hi","userMessageId":"u1","assistantMessageId":"a-dup"}""";
        var r1 = await svc.HandleCommandAsync("link1", "cmd1", "ai.prompt.start", payload);
        var r2 = await svc.HandleCommandAsync("link1", "cmd2", "ai.prompt.start", payload);

        Assert.True(r1.Ok);
        Assert.True(r2.Ok);
        await Task.Delay(200);
        Assert.Equal(1, ai.StreamCallCount);
    }

    [Fact]
    public async Task PromptCancel_CancelsActiveStream_AndWritesCancelledState()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        ai.CustomStreamHandler = (cid, prompt, uId, aId, ct) => SlowStream(ct);

        async IAsyncEnumerable<MobileAiEvent> SlowStream([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new MobileAiEvent("chunk", "c1", "a-cancel", Text: "Partial");
            await Task.Delay(5000, ct);
        }

        using var svc = CreateService(handler, ai, flushInterval: TimeSpan.FromSeconds(5));
        await svc.HandleCommandAsync("link1", "cmd1", "ai.prompt.start",
            """{"conversationId":"c1","prompt":"hi","userMessageId":"u1","assistantMessageId":"a-cancel"}""");

        await Task.Delay(100);
        var cancelRes = await svc.HandleCommandAsync("link1", "cmd2", "ai.prompt.cancel", """{"conversationId":"c1"}""");
        Assert.True(cancelRes.Ok);

        await Task.Delay(200);
        Assert.Contains("c1", ai.CancelledConversations);
        Assert.Contains(handler.Requests, r => r.Method == "PATCH" && r.Path == "/links/link1/ai/streams/c1/a-cancel.json" && r.Body.Contains("\"state\":\"cancelled\""));
        Assert.Contains(handler.Requests, r => r.Path.StartsWith("/links/link1/ai/streams/c1/a-cancel/events/") && r.Body.Contains("Partial"));
    }

    [Fact]
    public async Task CleanupExpiredNodes_RemovesOnlyExpiredCompletedStreams_AndNeverActiveStreams()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        var activeGate = new TaskCompletionSource<bool>();

        ai.CustomStreamHandler = (cid, prompt, uId, aId, ct) =>
        {
            return aId == "a-active" ? ActiveStream() : QuickStream();
            async IAsyncEnumerable<MobileAiEvent> ActiveStream()
            {
                yield return new MobileAiEvent("chunk", cid, aId, Text: "Working");
                await activeGate.Task;
            }
            async IAsyncEnumerable<MobileAiEvent> QuickStream()
            {
                yield return new MobileAiEvent("complete", cid, aId, Text: "Done");
                await Task.CompletedTask;
            }
        };

        using var svc = CreateService(handler, ai, retention: TimeSpan.FromMilliseconds(50));

        await svc.HandleCommandAsync("link1", "c1", "ai.prompt.start",
            """{"conversationId":"c1","prompt":"quick","userMessageId":"u1","assistantMessageId":"a-done"}""");
        await svc.HandleCommandAsync("link1", "c2", "ai.prompt.start",
            """{"conversationId":"c2","prompt":"active","userMessageId":"u2","assistantMessageId":"a-active"}""");

        await Task.Delay(150);
        await svc.CleanupExpiredNodesAsync();

        Assert.Contains(handler.Requests, r => r.Method == "DELETE" && r.Path == "/links/link1/ai/streams/c1/a-done.json");
        Assert.DoesNotContain(handler.Requests, r => r.Method == "DELETE" && r.Path == "/links/link1/ai/streams/c2/a-active.json");

        activeGate.SetResult(true);
    }

    [Fact]
    public async Task Reconnect_StartStopStart_RePublishesStatusWithoutDuplicatingPrompts()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        using var svc = CreateService(handler, ai);

        svc.Start("link1");
        await Task.Delay(120);
        svc.Stop();
        svc.Start("link1");
        await Task.Delay(120);

        int statusWrites = handler.Requests.Count(r => r.Method == "PUT" && r.Path == "/links/link1/ai/status.json");
        Assert.True(statusWrites >= 2);
    }

    [Fact]
    public void DatabaseRules_IncludeOwnerOnlyWritesForAiPaths_AndPreserveExistingRules()
    {
        string? dir = AppContext.BaseDirectory;
        string? rulesPath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir, "firebase", "database.rules.json");
            if (File.Exists(candidate))
            {
                rulesPath = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.NotNull(rulesPath);
        using var doc = JsonDocument.Parse(File.ReadAllText(rulesPath!));
        var linkRules = doc.RootElement.GetProperty("rules").GetProperty("links").GetProperty("$linkId");

        // Existing paths preserved
        Assert.True(linkRules.TryGetProperty("commands", out _));
        Assert.True(linkRules.TryGetProperty("acks", out _));
        Assert.True(linkRules.TryGetProperty("controls", out _));
        Assert.True(linkRules.TryGetProperty("clipboard", out _));
        Assert.True(linkRules.TryGetProperty("transfers", out _));

        // New AI paths require ownerUid === auth.uid
        var aiRules = linkRules.GetProperty("ai");
        Assert.Contains("ownerUid", aiRules.GetProperty("status").GetProperty(".write").GetString());
        Assert.Contains("ownerUid", aiRules.GetProperty("conversations").GetProperty("$conversationId").GetProperty(".write").GetString());
        Assert.Contains("ownerUid", aiRules.GetProperty("streams").GetProperty("$conversationId").GetProperty("$messageId").GetProperty(".write").GetString());
        Assert.Contains("ownerUid", aiRules.GetProperty("sync").GetProperty("$requestId").GetProperty(".write").GetString());
    }

    [Fact]
    public async Task RestartRecovery_PreventsDuplicatePromptViaSqlite_AndReconcilesStaleStreams()
    {
        var handler = new RecordingHttpHandler();
        var ai = new FakeMobileAiService();
        string tempStatePath = Path.Combine(Path.GetTempPath(), $"orbit_ai_streams_{Guid.NewGuid():N}.json");

        try
        {
            // Seed durable active streams file as if Windows crashed mid-stream
            File.WriteAllText(tempStatePath, """
                [
                  {"LinkId":"link1","ConversationId":"c-done","AssistantMessageId":"a-done","StartedAtMs":1000},
                  {"LinkId":"link1","ConversationId":"c-cut","AssistantMessageId":"a-cut","StartedAtMs":2000}
                ]
            """);

            ai.Conversations["c-done"] = new MobileAiConversation("c-done", "Done Chat", "antigravity-acp", null, DateTime.UtcNow, DateTime.UtcNow, false, false, "Mobile");
            ai.Messages["c-done"] = new List<MobileAiMessage>
            {
                new("a-done", "c-done", "assistant", "Completed before crash", DateTime.UtcNow, AiGenerationStatus.Completed)
            };

            ai.Conversations["c-cut"] = new MobileAiConversation("c-cut", "Cut Chat", "antigravity-acp", null, DateTime.UtcNow, DateTime.UtcNow, false, false, "Mobile");
            ai.Messages["c-cut"] = new List<MobileAiMessage>
            {
                new("a-cut", "c-cut", "assistant", "Partial", DateTime.UtcNow, AiGenerationStatus.Interrupted)
            };

            using var svc = new FirebaseAiSyncService(
                new FakeFirebaseAuthService(),
                ai,
                new HttpClient(handler),
                "https://test.firebaseio.com",
                activeStreamStatePath: tempStatePath);

            // 1. Reconcile stale streams on startup
            await svc.ReconcileStaleStreamsAsync("link1");
            Assert.Contains(handler.Requests, r => r.Method == "PATCH" && r.Path == "/links/link1/ai/streams/c-done/a-done.json" && r.Body.Contains("\"state\":\"completed\""));
            Assert.Contains(handler.Requests, r => r.Method == "PATCH" && r.Path == "/links/link1/ai/streams/c-cut/a-cut.json" && r.Body.Contains("\"state\":\"failed\""));

            // 2. Re-sending ai.prompt.start for a-done after restart must NOT re-execute StreamPromptAsync
            var dupRes = await svc.HandleCommandAsync("link1", "cmd-restart", "ai.prompt.start",
                """{"conversationId":"c-done","prompt":"repeat","userMessageId":"u1","assistantMessageId":"a-done"}""");
            Assert.True(dupRes.Ok);
            await Task.Delay(100);
            Assert.Equal(0, ai.StreamCallCount);
        }
        finally
        {
            if (File.Exists(tempStatePath)) File.Delete(tempStatePath);
        }
    }
}
