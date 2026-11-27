using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Mobile.Firebase;

public interface IFirebaseAuthService : IDisposable
{
    string? CurrentUid { get; }
    bool IsAuthenticated { get; }
    Task<string?> EnsureAuthenticatedAsync(CancellationToken ct = default);
    Task<string?> GetValidIdTokenAsync(CancellationToken ct = default);
}

/// <summary>
/// Lightweight Firebase Anonymous Authentication REST client for ORBIT Windows.
/// Persists the refresh token encrypted via Windows DPAPI and auto-refreshes ID tokens.
/// Never logs ID tokens or refresh tokens.
/// </summary>
public sealed class FirebaseAuthService : IFirebaseAuthService
{
    private const string LogCategory = "FIREBASE_AUTH";
    private readonly HttpClient _httpClient;
    private readonly ICredentialProtectionService _credentialProtector;
    private readonly string _storagePath;
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private string? _uid;
    private string? _idToken;
    private string? _refreshToken;
    private DateTime _expiresAtUtc = DateTime.MinValue;
    private bool _disposed;

    private sealed class PersistedFirebaseIdentity
    {
        public string Uid { get; set; } = string.Empty;
        public string ProtectedRefreshToken { get; set; } = string.Empty;
    }

    public string? CurrentUid => _uid;
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(_uid) && !string.IsNullOrWhiteSpace(_refreshToken);

    public FirebaseAuthService()
        : this(ResolveDefaultStoragePath(), DpapiCredentialProtectionService.Shared, new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
    {
    }

    public FirebaseAuthService(
        string storagePath,
        ICredentialProtectionService credentialProtector,
        HttpClient httpClient)
    {
        _storagePath = storagePath;
        _credentialProtector = credentialProtector;
        _httpClient = httpClient;
        LoadPersistedIdentity();
    }

    private static string ResolveDefaultStoragePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var orbitDir = Path.Combine(appData, "ORBIT");
        Directory.CreateDirectory(orbitDir);
        return Path.Combine(orbitDir, "firebase_identity.json");
    }

    public async Task<string?> EnsureAuthenticatedAsync(CancellationToken ct = default)
    {
        var token = await GetValidIdTokenAsync(ct);
        return string.IsNullOrWhiteSpace(token) ? null : _uid;
    }

    public async Task<string?> GetValidIdTokenAsync(CancellationToken ct = default)
    {
        await _authLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrWhiteSpace(_idToken) && DateTime.UtcNow < _expiresAtUtc.AddMinutes(-5))
            {
                return _idToken;
            }

            if (!string.IsNullOrWhiteSpace(_refreshToken))
            {
                if (await RefreshIdTokenLockedAsync(ct))
                {
                    return _idToken;
                }
            }

            if (await SignInAnonymouslyLockedAsync(ct))
            {
                return _idToken;
            }

            return null;
        }
        finally
        {
            _authLock.Release();
        }
    }

    private async Task<bool> SignInAnonymouslyLockedAsync(CancellationToken ct)
    {
        try
        {
            var url = $"https://identitytoolkit.googleapis.com/v1/accounts:signUp?key={FirebaseClientConfig.WebApiKey}";
            using var content = new StringContent("{\"returnSecureToken\":true}", Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync(url, content, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                OrbitLogger.Warn(LogCategory, $"Firebase anonymous sign-in failed with HTTP {(int)resp.StatusCode}.");
                return false;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string? uid = root.TryGetProperty("localId", out var u) ? u.GetString() : null;
            string? idToken = root.TryGetProperty("idToken", out var it) ? it.GetString() : null;
            string? refreshToken = root.TryGetProperty("refreshToken", out var rt) ? rt.GetString() : null;
            int expiresIn = root.TryGetProperty("expiresIn", out var exp) && int.TryParse(exp.GetString(), out var secs) ? secs : 3600;

            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken) || string.IsNullOrWhiteSpace(refreshToken))
            {
                OrbitLogger.Warn(LogCategory, "Firebase anonymous sign-in response missing expected fields.");
                return false;
            }

            _uid = uid;
            _idToken = idToken;
            _refreshToken = refreshToken;
            _expiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn);
            SavePersistedIdentity();

            OrbitLogger.Info(LogCategory, $"Firebase anonymous authentication succeeded (uid={_uid}).");
            return true;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Firebase anonymous sign-in error: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> RefreshIdTokenLockedAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_refreshToken)) return false;

        try
        {
            var url = $"https://securetoken.googleapis.com/v1/token?key={FirebaseClientConfig.WebApiKey}";
            var form = $"grant_type=refresh_token&refresh_token={Uri.EscapeDataString(_refreshToken)}";
            using var content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");
            using var resp = await _httpClient.PostAsync(url, content, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                OrbitLogger.Warn(LogCategory, $"Firebase token refresh failed (HTTP {(int)resp.StatusCode}); clearing cached refresh token.");
                _refreshToken = null;
                _idToken = null;
                return false;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string? idToken = root.TryGetProperty("id_token", out var it) ? it.GetString() : null;
            string? refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : _refreshToken;
            string? uid = root.TryGetProperty("user_id", out var u) ? u.GetString() : _uid;
            int expiresIn = root.TryGetProperty("expires_in", out var exp) && int.TryParse(exp.GetString(), out var secs) ? secs : 3600;

            if (string.IsNullOrWhiteSpace(idToken)) return false;

            _uid = uid;
            _idToken = idToken;
            _refreshToken = refreshToken;
            _expiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn);
            SavePersistedIdentity();

            OrbitLogger.Info(LogCategory, $"Firebase ID token refreshed successfully (uid={_uid}).");
            return true;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Firebase token refresh error: {ex.Message}");
            return false;
        }
    }

    private void LoadPersistedIdentity()
    {
        try
        {
            if (!File.Exists(_storagePath)) return;
            string json = File.ReadAllText(_storagePath, Encoding.UTF8);
            var record = JsonSerializer.Deserialize<PersistedFirebaseIdentity>(json);
            if (record == null || string.IsNullOrWhiteSpace(record.Uid) || string.IsNullOrWhiteSpace(record.ProtectedRefreshToken))
                return;

            if (_credentialProtector.TryUnprotect(record.ProtectedRefreshToken, out string? plainRt, out bool wasPlain) && !wasPlain && !string.IsNullOrWhiteSpace(plainRt))
            {
                _uid = record.Uid;
                _refreshToken = plainRt;
                OrbitLogger.Info(LogCategory, $"Recovered DPAPI-protected Firebase identity (uid={_uid}).");
            }
            else
            {
                OrbitLogger.Warn(LogCategory, "Failed to unprotect persisted Firebase refresh token; will re-authenticate.");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Could not load persisted Firebase identity: {ex.Message}");
        }
    }

    private void SavePersistedIdentity()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_uid) || string.IsNullOrWhiteSpace(_refreshToken)) return;
            var record = new PersistedFirebaseIdentity
            {
                Uid = _uid,
                ProtectedRefreshToken = _credentialProtector.Protect(_refreshToken)
            };
            File.WriteAllText(_storagePath, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to persist Firebase identity: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _authLock.Dispose();
        _httpClient.Dispose();
    }
}
