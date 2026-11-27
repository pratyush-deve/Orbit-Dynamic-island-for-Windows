using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Mobile.Firebase;
using Xunit;

namespace Orbit.Tests;

public class FirestoreAclMirrorTests
{
    private static readonly string ValidLinkId = new('a', 64);

    [Fact]
    public void BuildFirestoreDocumentJson_ProducesExpectedSchemaAndParsesBack()
    {
        string json = FirestoreAclMirrorService.BuildFirestoreDocumentJson("win-uid-1", "and-uid-1");
        bool ok = FirestoreAclMirrorService.TryParseExistingMirror(json, out string? owner, out var acl);

        Assert.True(ok);
        Assert.Equal("win-uid-1", owner);
        Assert.Equal(2, acl.Count);
        Assert.True(acl["win-uid-1"]);
        Assert.True(acl["and-uid-1"]);
    }

    [Fact]
    public async Task CreateOrReconcileMirrorAsync_CreatesFirst_AndHandles409ConflictSafely()
    {
        bool created = false;
        string currentDocJson = string.Empty;
        using var server = new MockHttpServer(req =>
        {
            if (req.HttpMethod == "POST" && req.Url!.AbsolutePath.EndsWith("/links"))
            {
                if (!created)
                {
                    created = true;
                    currentDocJson = FirestoreAclMirrorService.BuildFirestoreDocumentJson("win-uid-1", "and-uid-1");
                    return (200, Encoding.UTF8.GetBytes("{}"));
                }
                return (409, Encoding.UTF8.GetBytes("{\"error\":{\"code\":409,\"status\":\"ALREADY_EXISTS\"}}"));
            }
            if (req.HttpMethod == "GET" && req.Url!.AbsolutePath.EndsWith($"/links/{ValidLinkId}"))
            {
                return (200, Encoding.UTF8.GetBytes(currentDocJson));
            }
            if (req.HttpMethod == "PATCH" && req.Url!.AbsolutePath.EndsWith($"/links/{ValidLinkId}"))
            {
                currentDocJson = FirestoreAclMirrorService.BuildFirestoreDocumentJson("win-uid-1", "and-uid-2");
                return (200, Encoding.UTF8.GetBytes("{}"));
            }
            return (400, Encoding.UTF8.GetBytes("{}"));
        });

        using var svc = new FirestoreAclMirrorService(
            new StubAuth("win-uid-1", "tok"),
            firestoreBaseUrl: server.BaseUrl,
            pendingRevocationsPath: Path.Combine(Path.GetTempPath(), $"orbit_pending_{Guid.NewGuid():N}.json"));

        // 1. Missing doc -> POST succeeds
        Assert.True(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "and-uid-1", "tok"));
        Assert.True(created);

        // 2. Existing doc owned by same Windows UID -> 409 -> GET validates -> true
        Assert.True(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "and-uid-1", "tok"));

        // 3. Re-pair with new Android UID owned by same Windows UID -> 409 -> GET -> PATCH reconciles
        Assert.True(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "and-uid-2", "tok"));

        // 4. Conflicting owner -> 409 -> GET sees other owner -> rejected
        currentDocJson = FirestoreAclMirrorService.BuildFirestoreDocumentJson("other-win-uid", "and-uid-1");
        Assert.False(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "and-uid-1", "tok"));
    }

    [Fact]
    public async Task CreateOrReconcileMirrorAsync_RejectsInvalidAndIdenticalUids_AndExpiredAuth()
    {
        using var server = new MockHttpServer(_ => (401, Encoding.UTF8.GetBytes("{\"error\":\"UNAUTHENTICATED\"}")));
        using var svc = new FirestoreAclMirrorService(
            new StubAuth("win-uid-1", "expired-tok"),
            firestoreBaseUrl: server.BaseUrl,
            pendingRevocationsPath: Path.Combine(Path.GetTempPath(), $"orbit_pending_{Guid.NewGuid():N}.json"));

        Assert.False(await svc.CreateOrReconcileMirrorAsync("short-link", "win-uid-1", "and-uid-1", "tok"));
        Assert.False(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "win-uid-1", "tok"));
        Assert.False(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "", "tok"));
        Assert.False(await svc.CreateOrReconcileMirrorAsync(ValidLinkId, "win-uid-1", "and-uid-1", "expired-tok"));
    }

    [Fact]
    public async Task EnsureMirrorForLegacyLinkAsync_VerifiesRtdbAclBeforeCreatingMirror()
    {
        bool firestoreCreated = false;
        using var server = new MockHttpServer(req =>
        {
            string path = req.Url!.AbsolutePath;
            if (req.HttpMethod == "GET" && path.EndsWith($"/rtdb/links/{ValidLinkId}.json"))
            {
                var rtdb = new
                {
                    ownerUid = "win-uid-1",
                    acl = new Dictionary<string, bool> { ["win-uid-1"] = true, ["and-uid-1"] = true }
                };
                return (200, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rtdb)));
            }
            if (req.HttpMethod == "POST" && path.EndsWith("/fs/links"))
            {
                if (!firestoreCreated)
                {
                    firestoreCreated = true;
                    return (200, Encoding.UTF8.GetBytes("{}"));
                }
                return (409, Encoding.UTF8.GetBytes("{\"error\":{\"code\":409}}"));
            }
            if (req.HttpMethod == "GET" && path.EndsWith($"/fs/links/{ValidLinkId}"))
            {
                if (!firestoreCreated) return (403, Encoding.UTF8.GetBytes("{}"));
                return (200, Encoding.UTF8.GetBytes(FirestoreAclMirrorService.BuildFirestoreDocumentJson("win-uid-1", "and-uid-1")));
            }
            return (404, Encoding.UTF8.GetBytes("{}"));
        });

        using var svc = new FirestoreAclMirrorService(
            new StubAuth("win-uid-1", "tok"),
            firestoreBaseUrl: $"{server.BaseUrl}/fs",
            databaseUrl: $"{server.BaseUrl}/rtdb",
            pendingRevocationsPath: Path.Combine(Path.GetTempPath(), $"orbit_pending_{Guid.NewGuid():N}.json"));

        Assert.True(await svc.EnsureMirrorForLegacyLinkAsync(ValidLinkId, "and-uid-1"));
        Assert.True(firestoreCreated);

        // Idempotent second call succeeds without failing
        Assert.True(await svc.EnsureMirrorForLegacyLinkAsync(ValidLinkId, "and-uid-1"));

        // Mismatched Android UID not in RTDB ACL is rejected
        Assert.False(await svc.EnsureMirrorForLegacyLinkAsync(ValidLinkId, "rogue-android-uid"));
    }

    [Fact]
    public async Task DeleteMirrorAsync_QueuesPendingRevocationOnFailure_AndFlushesOnRetry()
    {
        string pendingPath = Path.Combine(Path.GetTempPath(), $"orbit_pending_{Guid.NewGuid():N}.json");
        bool allowDelete = false;

        using var server = new MockHttpServer(req =>
        {
            if (req.HttpMethod == "DELETE" && req.Url!.AbsolutePath.EndsWith($"/links/{ValidLinkId}"))
            {
                return allowDelete
                    ? (200, Encoding.UTF8.GetBytes("{}"))
                    : (503, Encoding.UTF8.GetBytes("{}"));
            }
            return (404, Encoding.UTF8.GetBytes("{}"));
        });

        try
        {
            using var svc = new FirestoreAclMirrorService(
                new StubAuth("win-uid-1", "tok"),
                firestoreBaseUrl: server.BaseUrl,
                pendingRevocationsPath: pendingPath);

            // First delete fails -> queued locally
            Assert.False(await svc.DeleteMirrorAsync(ValidLinkId));
            Assert.True(File.Exists(pendingPath));
            Assert.Contains(ValidLinkId, File.ReadAllText(pendingPath));

            // Retry succeeds -> pending file cleaned up
            allowDelete = true;
            await svc.FlushPendingRevocationsAsync();
            Assert.False(File.Exists(pendingPath));
        }
        finally
        {
            try { if (File.Exists(pendingPath)) File.Delete(pendingPath); } catch { }
        }
    }

    private sealed class StubAuth(string uid, string token) : IFirebaseAuthService
    {
        public string? CurrentUid => uid;
        public bool IsAuthenticated => true;
        public Task<string?> EnsureAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult<string?>(uid);
        public Task<string?> GetValidIdTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>(token);
        public void Dispose() { }
    }

    private sealed class MockHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        public string BaseUrl { get; }

        public MockHttpServer(Func<HttpListenerRequest, (int Status, byte[] Body)> handler)
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();

            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var ctx = await _listener.GetContextAsync();
                        var (status, body) = handler(ctx.Request);
                        ctx.Response.StatusCode = status;
                        ctx.Response.ContentLength64 = body.Length;
                        await ctx.Response.OutputStream.WriteAsync(body);
                        ctx.Response.Close();
                    }
                    catch { break; }
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }
}
