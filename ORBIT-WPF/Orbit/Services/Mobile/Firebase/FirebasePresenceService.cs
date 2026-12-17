using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Mobile.Firebase;

public sealed class RemotePeerPresenceInfo
{
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceName { get; init; } = "Android Device";
    public bool Online { get; init; }
    public long LastSeenMs { get; init; }
    public bool IsStale { get; init; }
}

public interface IFirebasePresenceService : IDisposable
{
    RemotePeerPresenceInfo? PeerPresence { get; }
    event Action<RemotePeerPresenceInfo?>? PeerPresenceChanged;
    Task<bool> RegisterLinkAclAsync(string linkId, string androidUid, CancellationToken ct = default);
    Task RevokeLinkAsync(string linkId, string? androidUid, CancellationToken ct = default);
    void Start(string linkId);
    void Stop(bool markOffline = true);
}

/// <summary>
/// Manages Windows remote presence in Firebase Realtime Database and observes the paired Android peer via SSE.
/// </summary>
public sealed class FirebasePresenceService : IFirebasePresenceService
{
    private const string LogCategory = "FIREBASE_PRESENCE";
    private const int KeepaliveIntervalMs = 25000;
    private const long StaleThresholdMs = 75000;

    private readonly IFirebaseAuthService _authService;
    private readonly IWindowsDeviceIdentityService? _deviceIdentity;
    private readonly IFirestoreAclMirrorService? _aclMirrorService;
    private readonly HttpClient _httpClient;
    private readonly HttpClient _sseClient;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");

    private readonly object _lock = new();
    private CancellationTokenSource? _runCts;
    private string? _activeLinkId;
    private RemotePeerPresenceInfo? _peerPresence;
    private bool _disposed;

    public RemotePeerPresenceInfo? PeerPresence
    {
        get { lock (_lock) return _peerPresence; }
    }

    public event Action<RemotePeerPresenceInfo?>? PeerPresenceChanged;

    public FirebasePresenceService(
        IFirebaseAuthService authService,
        IWindowsDeviceIdentityService? deviceIdentity = null,
        IFirestoreAclMirrorService? aclMirrorService = null)
    {
        _authService = authService;
        _deviceIdentity = deviceIdentity;
        _aclMirrorService = aclMirrorService;
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _sseClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<bool> RegisterLinkAclAsync(string linkId, string androidUid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(linkId) || string.IsNullOrWhiteSpace(androidUid)) return false;

        string? windowsUid = await _authService.EnsureAuthenticatedAsync(ct);
        string? idToken = await _authService.GetValidIdTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(windowsUid) || string.IsNullOrWhiteSpace(idToken))
        {
            OrbitLogger.Warn(LogCategory, "Cannot register remote link ACL: Windows Firebase auth unavailable.");
            return false;
        }

        if (string.Equals(windowsUid, androidUid, StringComparison.Ordinal))
        {
            OrbitLogger.Warn(LogCategory, "Cannot register remote link ACL: Windows and Android UIDs must differ.");
            return false;
        }

        bool existedInRtdb = false;
        bool wroteAndroidAcl = false;

        try
        {
            // Check if link already exists in RTDB so a failed re-pair won't destroy an existing working link
            string checkUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/ownerUid.json?auth={Uri.EscapeDataString(idToken)}";
            using (var checkResp = await _httpClient.GetAsync(checkUrl, ct))
            {
                if (checkResp.IsSuccessStatusCode)
                {
                    string existingOwner = (await checkResp.Content.ReadAsStringAsync(ct)).Trim().Trim('"');
                    existedInRtdb = !string.IsNullOrWhiteSpace(existingOwner) && existingOwner != "null";
                    if (existedInRtdb && !string.Equals(existingOwner, windowsUid, StringComparison.Ordinal))
                    {
                        OrbitLogger.Warn(LogCategory, $"Cannot register link ACL for {linkId}: RTDB ownerUid mismatch.");
                        return false;
                    }
                }
            }

            if (!existedInRtdb)
            {
                string ownerUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/ownerUid.json?auth={Uri.EscapeDataString(idToken)}";
                using (var ownerReq = new HttpRequestMessage(HttpMethod.Put, ownerUrl) { Content = new StringContent($"\"{windowsUid}\"", Encoding.UTF8, "application/json") })
                {
                    var ownerResp = await _httpClient.SendAsync(ownerReq, ct);
                    if (!ownerResp.IsSuccessStatusCode)
                    {
                        string errBody = await ownerResp.Content.ReadAsStringAsync(ct);
                        OrbitLogger.Warn(LogCategory, $"Failed to register link ownerUid for {linkId}: HTTP {(int)ownerResp.StatusCode} ({errBody})");
                        return false;
                    }
                }
            }

            string aclWinUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/acl/{windowsUid}.json?auth={Uri.EscapeDataString(idToken)}";
            using (var winReq = new HttpRequestMessage(HttpMethod.Put, aclWinUrl) { Content = new StringContent("true", Encoding.UTF8, "application/json") })
            {
                var winResp = await _httpClient.SendAsync(winReq, ct);
                if (!winResp.IsSuccessStatusCode)
                {
                    OrbitLogger.Warn(LogCategory, $"Failed to register Windows ACL for link {linkId}: HTTP {(int)winResp.StatusCode}");
                    return false;
                }
            }

            string aclAndUrl = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/acl/{androidUid}.json?auth={Uri.EscapeDataString(idToken)}";
            using (var andReq = new HttpRequestMessage(HttpMethod.Put, aclAndUrl) { Content = new StringContent("true", Encoding.UTF8, "application/json") })
            {
                var andResp = await _httpClient.SendAsync(andReq, ct);
                if (!andResp.IsSuccessStatusCode)
                {
                    OrbitLogger.Warn(LogCategory, $"Failed to register Android ACL for link {linkId}: HTTP {(int)andResp.StatusCode}");
                    return false;
                }
                wroteAndroidAcl = true;
            }

            if (_aclMirrorService != null)
            {
                bool mirrorOk = await _aclMirrorService.CreateOrReconcileMirrorAsync(linkId, windowsUid, androidUid, idToken, ct);
                if (!mirrorOk)
                {
                    OrbitLogger.Warn(LogCategory, $"Firestore ACL mirror failed for linkId={linkId}; rolling back newly created RTDB ACL.");
                    if (!existedInRtdb && wroteAndroidAcl)
                    {
                        try
                        {
                            using var delReq = new HttpRequestMessage(HttpMethod.Delete, aclAndUrl);
                            await _httpClient.SendAsync(delReq, ct);
                        }
                        catch { }
                    }
                    return false;
                }
            }

            OrbitLogger.Info(LogCategory, $"Registered RTDB + Firestore ACL for linkId={linkId} (winUid={windowsUid}, androidUid={androidUid}).");
            return true;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error registering Firebase link ACL: {ex.Message}");
            return false;
        }
    }

    public async Task RevokeLinkAsync(string linkId, string? androidUid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(linkId)) return;

        if (string.Equals(_activeLinkId, linkId, StringComparison.Ordinal))
        {
            Stop(markOffline: false);
            try
            {
                await WritePresenceOfflineAsync(linkId).ConfigureAwait(false);
            }
            catch { }
        }

        string? idToken = await _authService.GetValidIdTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(idToken)) return;

        try
        {
            if (!string.IsNullOrWhiteSpace(androidUid))
            {
                string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/acl/{androidUid}.json?auth={Uri.EscapeDataString(idToken)}";
                using var req = new HttpRequestMessage(HttpMethod.Delete, url);
                await _httpClient.SendAsync(req, ct);
            }
            if (_aclMirrorService != null)
            {
                await _aclMirrorService.DeleteMirrorAsync(linkId, ct);
            }
            OrbitLogger.Info(LogCategory, $"Revoked remote link ACL for linkId={linkId}.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error revoking remote link ACL: {ex.Message}");
        }
    }

    public void Start(string linkId)
    {
        if (string.IsNullOrWhiteSpace(linkId)) return;

        lock (_lock)
        {
            if (_activeLinkId == linkId && _runCts != null && !_runCts.IsCancellationRequested)
            {
                return;
            }
        }

        Stop(markOffline: false);

        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _activeLinkId = linkId;
            _runCts = cts;
        }

        OrbitLogger.Info(LogCategory, $"Starting Firebase remote presence & observer for linkId={linkId}.");
        _ = Task.Run(() => _aclMirrorService?.FlushPendingRevocationsAsync(cts.Token) ?? Task.CompletedTask, cts.Token);
        _ = Task.Run(() => KeepaliveLoopAsync(linkId, cts.Token), cts.Token);
        _ = Task.Run(() => SseObserverLoopAsync(linkId, cts.Token), cts.Token);
    }

    public void Stop(bool markOffline = true)
    {
        CancellationTokenSource? cts;
        string? linkId;
        lock (_lock)
        {
            cts = _runCts;
            _runCts = null;
            linkId = _activeLinkId;
            _activeLinkId = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }

        if (markOffline && !string.IsNullOrWhiteSpace(linkId))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await WritePresenceOfflineAsync(linkId).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    private async Task KeepaliveLoopAsync(string linkId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await WritePresenceOnlineAsync(linkId, ct);
                await RefreshPeerPresenceSnapshotAsync(linkId, ct);
                await Task.Delay(KeepaliveIntervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Presence keepalive error: {ex.Message}");
                try { await Task.Delay(5000, ct); } catch { break; }
            }
        }
    }

    private async Task SseObserverLoopAsync(string linkId, CancellationToken ct)
    {
        int backoffMs = 3000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                string? idToken = await _authService.GetValidIdTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(idToken))
                {
                    await Task.Delay(backoffMs, ct);
                    continue;
                }

                string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/devices.json?auth={Uri.EscapeDataString(idToken)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

                using var resp = await _sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    OrbitLogger.Warn(LogCategory, $"Firebase SSE observer rejected (HTTP {(int)resp.StatusCode}).");
                    await Task.Delay(backoffMs, ct);
                    backoffMs = Math.Min(backoffMs * 2, 15000);
                    continue;
                }

                backoffMs = 3000;
                OrbitLogger.Info(LogCategory, $"Firebase SSE presence listener connected for linkId={linkId}.");
                await RefreshPeerPresenceSnapshotAsync(linkId, ct);

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                string? currentEvent = null;
                while (!ct.IsCancellationRequested)
                {
                    // Firebase RTDB SSE emits keep-alive every 30s; 65s silence means a dead/stalled socket.
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(65));
                    string? line = await reader.ReadLineAsync(readCts.Token);
                    if (line == null) break;

                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        currentEvent = line[6..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        string data = line[5..].Trim();
                        if ((currentEvent == "put" || currentEvent == "patch") && data != "null")
                        {
                            await RefreshPeerPresenceSnapshotAsync(linkId, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                OrbitLogger.Warn(LogCategory, "Firebase SSE observer timed out (no keep-alive for 65s). Reconnecting...");
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Firebase SSE observer interrupted: {ex.Message}. Reconnecting in {backoffMs}ms...");
                try { await Task.Delay(backoffMs, ct); } catch { break; }
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
        }
    }

    private async Task RefreshPeerPresenceSnapshotAsync(string linkId, CancellationToken ct)
    {
        try
        {
            string? idToken = await _authService.GetValidIdTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(idToken)) return;

            string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/devices.json?auth={Uri.EscapeDataString(idToken)}";
            string json = await _httpClient.GetStringAsync(url, ct);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            string selfDeviceId = (_deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName);
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            RemotePeerPresenceInfo? peer = SelectBestPeerPresence(doc.RootElement, selfDeviceId, nowMs);

            RemotePeerPresenceInfo? prev;
            lock (_lock)
            {
                prev = _peerPresence;
                _peerPresence = peer;
            }

            if (prev?.Online != peer?.Online)
            {
                OrbitLogger.Info(LogCategory, $"Android remote presence transition: {prev?.Online} -> {peer?.Online} (device={peer?.DeviceName ?? "none"}, stale={peer?.IsStale}).");
                PeerPresenceChanged?.Invoke(peer);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to parse peer presence snapshot: {ex.Message}");
        }
    }

    internal static RemotePeerPresenceInfo? SelectBestPeerPresence(JsonElement devicesRoot, string selfDeviceId, long nowMs)
    {
        RemotePeerPresenceInfo? best = null;

        foreach (var prop in devicesRoot.EnumerateObject())
        {
            if (string.Equals(prop.Name, selfDeviceId, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            if (!prop.Value.TryGetProperty("presence", out var p)) continue;

            bool online = p.TryGetProperty("online", out var onProp) && onProp.ValueKind == JsonValueKind.True;
            long lastSeen = p.TryGetProperty("lastSeen", out var lsProp) && lsProp.TryGetInt64(out var lsVal) ? lsVal : 0L;
            string devName = p.TryGetProperty("deviceName", out var dnProp) ? dnProp.GetString() ?? "Android Device" : "Android Device";
            bool isStale = !online || (lastSeen > 0L && (nowMs - lastSeen) > StaleThresholdMs);

            var candidate = new RemotePeerPresenceInfo
            {
                DeviceId = prop.Name,
                DeviceName = devName,
                Online = online && !isStale,
                LastSeenMs = lastSeen,
                IsStale = isStale
            };

            if (best == null ||
                (candidate.Online && !best.Online) ||
                (candidate.Online == best.Online && candidate.LastSeenMs > best.LastSeenMs))
            {
                best = candidate;
            }
        }

        return best;
    }

    private async Task WritePresenceOnlineAsync(string linkId, CancellationToken ct)
    {
        string? uid = await _authService.EnsureAuthenticatedAsync(ct);
        string? idToken = await _authService.GetValidIdTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken)) return;

        string winDeviceId = (_deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName);
        string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/devices/{winDeviceId}/presence.json?auth={Uri.EscapeDataString(idToken)}";

        var payload = new
        {
            online = true,
            role = "windows",
            ownerUid = uid,
            deviceName = Environment.MachineName,
            sessionId = _sessionId,
            appVersion = "2.0.0",
            lastSeen = new Dictionary<string, string> { [".sv"] = "timestamp" }
        };

        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        var resp = await _httpClient.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to publish Windows presence: HTTP {(int)resp.StatusCode}");
        }
    }

    private async Task WritePresenceOfflineAsync(string linkId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        string? idToken = await _authService.GetValidIdTokenAsync(cts.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(idToken)) return;

        string winDeviceId = (_deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName);
        string url = $"{FirebaseClientConfig.DatabaseUrl}/links/{linkId}/devices/{winDeviceId}/presence.json?auth={Uri.EscapeDataString(idToken)}";
        var payload = new
        {
            online = false,
            lastSeen = new Dictionary<string, string> { [".sv"] = "timestamp" }
        };

        using var req = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
        OrbitLogger.Info(LogCategory, "Published Windows offline presence.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop(markOffline: true);
        _httpClient.Dispose();
        _sseClient.Dispose();
    }
}
