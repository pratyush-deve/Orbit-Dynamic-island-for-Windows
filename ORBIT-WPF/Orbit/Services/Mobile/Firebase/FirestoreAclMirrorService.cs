using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Mobile.Firebase;

public interface IFirestoreAclMirrorService : IDisposable
{
    Task<bool> CreateOrReconcileMirrorAsync(
        string linkId,
        string windowsUid,
        string androidUid,
        string idToken,
        CancellationToken ct = default);

    Task<bool> EnsureMirrorForLegacyLinkAsync(
        string linkId,
        string expectedAndroidUid,
        CancellationToken ct = default);

    Task<bool> DeleteMirrorAsync(string linkId, CancellationToken ct = default);
    Task FlushPendingRevocationsAsync(CancellationToken ct = default);
}

/// <summary>
/// Maintains the Firestore /links/{linkId} ACL mirror for Firebase Storage Rules authorization.
/// Never stores secrets or tokens in Firestore.
/// </summary>
public sealed class FirestoreAclMirrorService : IFirestoreAclMirrorService
{
    private const string LogCategory = "FIRESTORE_ACL";
    private const int MaxRetries = 3;
    private static readonly Regex LinkIdRegex = new("^[a-f0-9]{64}$", RegexOptions.Compiled);

    private readonly IFirebaseAuthService _authService;
    private readonly HttpClient _httpClient;
    private readonly string _firestoreBaseUrl;
    private readonly string _databaseUrl;
    private readonly string _pendingRevocationsPath;
    private readonly SemaphoreSlim _pendingLock = new(1, 1);
    private bool _disposed;

    public FirestoreAclMirrorService(
        IFirebaseAuthService authService,
        HttpClient? httpClient = null,
        string? firestoreBaseUrl = null,
        string? databaseUrl = null,
        string? pendingRevocationsPath = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _firestoreBaseUrl = string.IsNullOrWhiteSpace(firestoreBaseUrl)
            ? $"https://firestore.googleapis.com/v1/projects/{FirebaseClientConfig.ProjectId}/databases/(default)/documents"
            : firestoreBaseUrl.TrimEnd('/');
        _databaseUrl = string.IsNullOrWhiteSpace(databaseUrl)
            ? FirebaseClientConfig.DatabaseUrl
            : databaseUrl.TrimEnd('/');
        _pendingRevocationsPath = string.IsNullOrWhiteSpace(pendingRevocationsPath)
            ? ResolveDefaultPendingPath()
            : pendingRevocationsPath;
    }

    private static string ResolveDefaultPendingPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ORBIT");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "pending_firestore_revocations.json");
    }

    public static bool IsValidLinkId(string? linkId) =>
        !string.IsNullOrWhiteSpace(linkId) && LinkIdRegex.IsMatch(linkId);

    public async Task<bool> CreateOrReconcileMirrorAsync(
        string linkId,
        string windowsUid,
        string androidUid,
        string idToken,
        CancellationToken ct = default)
    {
        if (!IsValidLinkId(linkId))
        {
            OrbitLogger.Warn(LogCategory, "Rejected Firestore ACL mirror: invalid linkId format.");
            return false;
        }
        if (string.IsNullOrWhiteSpace(windowsUid) || string.IsNullOrWhiteSpace(androidUid) ||
            string.Equals(windowsUid, androidUid, StringComparison.Ordinal))
        {
            OrbitLogger.Warn(LogCategory, "Rejected Firestore ACL mirror: invalid or identical UIDs.");
            return false;
        }
        if (string.IsNullOrWhiteSpace(idToken)) return false;

        string createUrl = $"{_firestoreBaseUrl}/links?documentId={Uri.EscapeDataString(linkId)}";
        string docUrl = $"{_firestoreBaseUrl}/links/{linkId}";

        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                // 1. Create-first: avoids GET on non-existent docs returning HTTP 403 under owner-only Firestore rules.
                string body = BuildFirestoreDocumentJson(windowsUid, androidUid);
                using var postReq = new HttpRequestMessage(HttpMethod.Post, createUrl)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                postReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {idToken}");

                using var postResp = await _httpClient.SendAsync(postReq, ct);
                if (postResp.IsSuccessStatusCode)
                {
                    await RemovePendingRevocationAsync(linkId, ct);
                    OrbitLogger.Info(LogCategory, $"Created Firestore ACL mirror for linkId={linkId}.");
                    return true;
                }

                // 2. Document already exists (HTTP 409) -> GET, validate ownerUid, and reconcile if owned by this Windows UID.
                if (postResp.StatusCode == HttpStatusCode.Conflict)
                {
                    using var getReq = new HttpRequestMessage(HttpMethod.Get, docUrl);
                    getReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {idToken}");
                    using var getResp = await _httpClient.SendAsync(getReq, ct);

                    if (getResp.IsSuccessStatusCode)
                    {
                        string existingJson = await getResp.Content.ReadAsStringAsync(ct);
                        if (!TryParseExistingMirror(existingJson, out string? existingOwner, out var existingAcl))
                        {
                            OrbitLogger.Warn(LogCategory, $"Existing Firestore ACL document for {linkId} is malformed.");
                            return false;
                        }

                        if (!string.Equals(existingOwner, windowsUid, StringComparison.Ordinal))
                        {
                            OrbitLogger.Warn(LogCategory, $"Conflicting Firestore ownerUid for linkId={linkId}; refusing overwrite.");
                            return false;
                        }

                        if (existingAcl.Count == 2 &&
                            existingAcl.TryGetValue(windowsUid, out bool winOk) && winOk &&
                            existingAcl.TryGetValue(androidUid, out bool andOk) && andOk)
                        {
                            await RemovePendingRevocationAsync(linkId, ct);
                            return true;
                        }

                        string patchUrl = $"{docUrl}?updateMask.fieldPaths=acl&updateMask.fieldPaths=updatedAtMs";
                        using var patchReq = new HttpRequestMessage(HttpMethod.Patch, patchUrl)
                        {
                            Content = new StringContent(body, Encoding.UTF8, "application/json")
                        };
                        patchReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {idToken}");

                        using var patchResp = await _httpClient.SendAsync(patchReq, ct);
                        if (patchResp.IsSuccessStatusCode)
                        {
                            await RemovePendingRevocationAsync(linkId, ct);
                            OrbitLogger.Info(LogCategory, $"Reconciled Firestore ACL mirror for linkId={linkId}.");
                            return true;
                        }

                        if (patchResp.StatusCode == HttpStatusCode.Unauthorized || patchResp.StatusCode == HttpStatusCode.Forbidden)
                        {
                            OrbitLogger.Warn(LogCategory, $"Firestore ACL patch unauthorized: HTTP {(int)patchResp.StatusCode}");
                            return false;
                        }

                        if ((int)patchResp.StatusCode is >= 400 and < 500 && patchResp.StatusCode != HttpStatusCode.TooManyRequests)
                        {
                            OrbitLogger.Warn(LogCategory, $"Firestore ACL patch rejected: HTTP {(int)patchResp.StatusCode}");
                            return false;
                        }
                    }
                    else if (getResp.StatusCode == HttpStatusCode.Unauthorized || getResp.StatusCode == HttpStatusCode.Forbidden)
                    {
                        // Existing document is owned by another UID (or auth invalid); never treat 403 as writable.
                        OrbitLogger.Warn(LogCategory, $"Existing Firestore ACL document for {linkId} denied read (HTTP {(int)getResp.StatusCode}); likely owned by another UID.");
                        return false;
                    }
                    else if ((int)getResp.StatusCode is >= 400 and < 500 && getResp.StatusCode != HttpStatusCode.TooManyRequests)
                    {
                        OrbitLogger.Warn(LogCategory, $"Firestore ACL lookup after 409 failed: HTTP {(int)getResp.StatusCode}");
                        return false;
                    }
                }
                else if (postResp.StatusCode == HttpStatusCode.Unauthorized || postResp.StatusCode == HttpStatusCode.Forbidden)
                {
                    OrbitLogger.Warn(LogCategory, $"Firestore ACL create unauthorized: HTTP {(int)postResp.StatusCode}");
                    return false;
                }
                else if ((int)postResp.StatusCode is >= 400 and < 500 && postResp.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    OrbitLogger.Warn(LogCategory, $"Firestore ACL create rejected: HTTP {(int)postResp.StatusCode}");
                    return false;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Firestore ACL attempt {attempt + 1} failed for {linkId}: {ex.Message}");
            }

            if (attempt + 1 < MaxRetries)
            {
                await Task.Delay(500 * (1 << attempt), ct);
            }
        }

        return false;
    }

    public async Task<bool> EnsureMirrorForLegacyLinkAsync(
        string linkId,
        string expectedAndroidUid,
        CancellationToken ct = default)
    {
        if (!IsValidLinkId(linkId) || string.IsNullOrWhiteSpace(expectedAndroidUid))
            return false;

        string? windowsUid = await _authService.EnsureAuthenticatedAsync(ct);
        string? idToken = await _authService.GetValidIdTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(windowsUid) || string.IsNullOrWhiteSpace(idToken))
            return false;

        if (string.Equals(windowsUid, expectedAndroidUid, StringComparison.Ordinal))
            return false;

        try
        {
            // Verify against authoritative RTDB link ACL before creating Firestore mirror
            string rtdbUrl = $"{_databaseUrl}/links/{linkId}.json?auth={Uri.EscapeDataString(idToken)}";
            using var resp = await _httpClient.GetAsync(rtdbUrl, ct);
            if (!resp.IsSuccessStatusCode) return false;

            string json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return false;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? rtdbOwner = root.TryGetProperty("ownerUid", out var oProp) ? oProp.GetString() : null;
            if (!string.Equals(rtdbOwner, windowsUid, StringComparison.Ordinal))
            {
                OrbitLogger.Warn(LogCategory, $"Legacy link recovery aborted for {linkId}: RTDB ownerUid mismatch.");
                return false;
            }

            if (!root.TryGetProperty("acl", out var aclProp) || aclProp.ValueKind != JsonValueKind.Object)
                return false;

            bool winInAcl = aclProp.TryGetProperty(windowsUid, out var wv) && wv.ValueKind == JsonValueKind.True;
            bool andInAcl = aclProp.TryGetProperty(expectedAndroidUid, out var av) && av.ValueKind == JsonValueKind.True;
            if (!winInAcl || !andInAcl)
            {
                OrbitLogger.Warn(LogCategory, $"Legacy link recovery aborted for {linkId}: expected UIDs missing from RTDB ACL.");
                return false;
            }

            bool ok = await CreateOrReconcileMirrorAsync(linkId, windowsUid, expectedAndroidUid, idToken, ct);
            if (ok)
            {
                OrbitLogger.Info(LogCategory, $"Legacy link Firestore mirror verified/recovered for linkId={linkId}.");
            }
            return ok;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Legacy link recovery error for {linkId}: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> DeleteMirrorAsync(string linkId, CancellationToken ct = default)
    {
        if (!IsValidLinkId(linkId)) return false;

        try
        {
            string? idToken = await _authService.GetValidIdTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(idToken))
            {
                await AddPendingRevocationAsync(linkId, ct);
                return false;
            }

            string docUrl = $"{_firestoreBaseUrl}/links/{linkId}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, docUrl);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {idToken}");
            using var resp = await _httpClient.SendAsync(req, ct);

            if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound)
            {
                await RemovePendingRevocationAsync(linkId, ct);
                OrbitLogger.Info(LogCategory, $"Deleted Firestore ACL mirror for linkId={linkId}.");
                return true;
            }

            OrbitLogger.Warn(LogCategory, $"Failed deleting Firestore ACL mirror for {linkId}: HTTP {(int)resp.StatusCode}");
            await AddPendingRevocationAsync(linkId, ct);
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error deleting Firestore ACL mirror for {linkId}: {ex.Message}");
            await AddPendingRevocationAsync(linkId, ct);
            return false;
        }
    }

    public async Task FlushPendingRevocationsAsync(CancellationToken ct = default)
    {
        List<string> pending;
        await _pendingLock.WaitAsync(ct);
        try
        {
            pending = LoadPendingRevocationsLocked();
        }
        finally
        {
            _pendingLock.Release();
        }

        foreach (string linkId in pending)
        {
            if (ct.IsCancellationRequested) break;
            await DeleteMirrorAsync(linkId, ct);
        }
    }

    internal static string BuildFirestoreDocumentJson(string windowsUid, string androidUid)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payload = new
        {
            fields = new
            {
                ownerUid = new { stringValue = windowsUid },
                acl = new
                {
                    mapValue = new
                    {
                        fields = new Dictionary<string, object>
                        {
                            [windowsUid] = new { booleanValue = true },
                            [androidUid] = new { booleanValue = true }
                        }
                    }
                },
                updatedAtMs = new { integerValue = nowMs.ToString() }
            }
        };
        return JsonSerializer.Serialize(payload);
    }

    internal static bool TryParseExistingMirror(
        string json,
        out string? ownerUid,
        out Dictionary<string, bool> acl)
    {
        ownerUid = null;
        acl = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("fields", out var fields)) return false;

            if (fields.TryGetProperty("ownerUid", out var ownerProp) &&
                ownerProp.TryGetProperty("stringValue", out var sv))
            {
                ownerUid = sv.GetString();
            }

            if (fields.TryGetProperty("acl", out var aclProp) &&
                aclProp.TryGetProperty("mapValue", out var mv) &&
                mv.TryGetProperty("fields", out var aclFields) &&
                aclFields.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in aclFields.EnumerateObject())
                {
                    bool val = entry.Value.TryGetProperty("booleanValue", out var bv) && bv.ValueKind == JsonValueKind.True;
                    acl[entry.Name] = val;
                }
            }

            return !string.IsNullOrWhiteSpace(ownerUid);
        }
        catch
        {
            return false;
        }
    }

    private async Task AddPendingRevocationAsync(string linkId, CancellationToken ct)
    {
        await _pendingLock.WaitAsync(ct);
        try
        {
            var list = LoadPendingRevocationsLocked();
            if (!list.Contains(linkId, StringComparer.Ordinal))
            {
                list.Add(linkId);
                SavePendingRevocationsLocked(list);
            }
        }
        finally
        {
            _pendingLock.Release();
        }
    }

    private async Task RemovePendingRevocationAsync(string linkId, CancellationToken ct)
    {
        await _pendingLock.WaitAsync(ct);
        try
        {
            var list = LoadPendingRevocationsLocked();
            if (list.RemoveAll(id => string.Equals(id, linkId, StringComparison.Ordinal)) > 0)
            {
                SavePendingRevocationsLocked(list);
            }
        }
        finally
        {
            _pendingLock.Release();
        }
    }

    private List<string> LoadPendingRevocationsLocked()
    {
        try
        {
            if (!File.Exists(_pendingRevocationsPath)) return new List<string>();
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_pendingRevocationsPath));
            return list ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private void SavePendingRevocationsLocked(List<string> list)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_pendingRevocationsPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            if (list.Count == 0)
            {
                if (File.Exists(_pendingRevocationsPath)) File.Delete(_pendingRevocationsPath);
                return;
            }
            File.WriteAllText(_pendingRevocationsPath, JsonSerializer.Serialize(list));
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingLock.Dispose();
        _httpClient.Dispose();
    }
}
