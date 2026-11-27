using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile.Firebase;

public interface IFirebaseFileTransferSyncService : IDisposable
{
    void Start(string linkId);
    void Stop();
    Task ProcessPendingTransfersAsync(string linkId, CancellationToken ct = default);
}

/// <summary>
/// Phase 4.1 Windows remote file transfer receiver:
/// - Observes /links/{linkId}/transfers/events via RTDB SSE
/// - Validates sender/target UIDs, device IDs, linkId, expiry, HMAC signature, replay, size limit, and disk space
/// - Streams encrypted object from Firebase Storage, decrypts via FileTransferCrypto, verifies SHA-256
/// - Commits to MobileFileTransferService (shared %LOCALAPPDATA%\Orbit\Transfers\ + transfers.json + FileReceived)
/// - Writes recipient ack and cleans up RTDB event + cloud Storage object only after completion.
/// </summary>
public sealed class FirebaseFileTransferSyncService : IFirebaseFileTransferSyncService
{
    private const string LogCategory = "FIREBASE_FILE_TRANSFER";
    private const long DiskHeadroomBytes = 10L * 1024 * 1024; // 10 MB safety margin
    private const int MaxDownloadRetries = 2;

    private readonly IFirebaseAuthService _authService;
    private readonly IPairedDeviceRepository _deviceRepository;
    private readonly IMobileFileTransferService _fileTransferService;
    private readonly IWindowsDeviceIdentityService? _deviceIdentity;
    private readonly IFirestoreAclMirrorService? _aclMirrorService;
    private readonly string _databaseUrl;
    private readonly string _storageApiBaseUrl;
    private readonly Func<string, long> _getAvailableFreeSpaceBytes;

    private readonly HttpClient _httpClient;
    private readonly HttpClient _downloadClient;
    private readonly HttpClient _sseClient;
    private readonly SemaphoreSlim _processLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _inFlightTransfers = new(StringComparer.Ordinal);
    private readonly BoundedReplayCache _replayCache = new(512);

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private string? _activeLinkId;
    private bool _disposed;

    public FirebaseFileTransferSyncService(
        IFirebaseAuthService authService,
        IPairedDeviceRepository deviceRepository,
        IMobileFileTransferService fileTransferService,
        IWindowsDeviceIdentityService? deviceIdentity = null,
        HttpClient? httpClient = null,
        HttpClient? downloadClient = null,
        string? databaseUrl = null,
        string? storageApiBaseUrl = null,
        Func<string, long>? getAvailableFreeSpaceBytes = null,
        IFirestoreAclMirrorService? aclMirrorService = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _fileTransferService = fileTransferService ?? throw new ArgumentNullException(nameof(fileTransferService));
        _deviceIdentity = deviceIdentity;
        _aclMirrorService = aclMirrorService;
        _databaseUrl = string.IsNullOrWhiteSpace(databaseUrl) ? FirebaseClientConfig.DatabaseUrl : databaseUrl.TrimEnd('/');
        _storageApiBaseUrl = string.IsNullOrWhiteSpace(storageApiBaseUrl) ? FirebaseClientConfig.StorageApiBaseUrl : storageApiBaseUrl.TrimEnd('/');
        _getAvailableFreeSpaceBytes = getAvailableFreeSpaceBytes ?? DefaultGetAvailableFreeSpaceBytes;

        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _downloadClient = downloadClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _sseClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Start(string linkId)
    {
        if (string.IsNullOrWhiteSpace(linkId)) return;

        lock (_lock)
        {
            if (_activeLinkId == linkId && _cts != null && !_cts.IsCancellationRequested)
                return;
        }

        Stop();

        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _activeLinkId = linkId;
            _cts = cts;
        }

        OrbitLogger.Info(LogCategory, $"Starting Firebase remote file transfer observer for linkId={linkId}.");
        _ = Task.Run(() => EnsureLegacyAclMirrorAsync(linkId, cts.Token), cts.Token);
        _ = Task.Run(() => TransferSseLoopAsync(linkId, cts.Token), cts.Token);
    }

    private async Task EnsureLegacyAclMirrorAsync(string linkId, CancellationToken ct)
    {
        if (_aclMirrorService == null) return;
        try
        {
            await _aclMirrorService.FlushPendingRevocationsAsync(ct);
            var paired = _deviceRepository.GetPairedDevices()
                .FirstOrDefault(d => string.Equals(d.RemoteLinkId, linkId, StringComparison.Ordinal));
            if (paired != null && !string.IsNullOrWhiteSpace(paired.RemoteFirebaseUid))
            {
                await _aclMirrorService.EnsureMirrorForLegacyLinkAsync(linkId, paired.RemoteFirebaseUid, ct);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Legacy ACL mirror check failed for {linkId}: {ex.Message}");
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            _activeLinkId = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private async Task TransferSseLoopAsync(string linkId, CancellationToken ct)
    {
        int backoffMs = 2000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                string? idToken = await _authService.GetValidIdTokenAsync(ct);
                if (string.IsNullOrWhiteSpace(idToken))
                {
                    await Task.Delay(3000, ct);
                    continue;
                }

                await ProcessPendingTransfersAsync(linkId, ct);

                string sseUrl = $"{_databaseUrl}/links/{linkId}/transfers/events.json?auth={Uri.EscapeDataString(idToken)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, sseUrl);
                req.Headers.Accept.ParseAdd("text/event-stream");

                using var resp = await _sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    OrbitLogger.Warn(LogCategory, $"Remote transfer SSE rejected: HTTP {(int)resp.StatusCode}");
                    await Task.Delay(backoffMs, ct);
                    backoffMs = Math.Min(backoffMs * 2, 15000);
                    continue;
                }

                backoffMs = 2000;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                string? currentEvent = null;
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct);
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
                            await ProcessPendingTransfersAsync(linkId, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Remote transfer SSE interrupted: {ex.Message}. Reconnecting in {backoffMs}ms...");
                try { await Task.Delay(backoffMs, ct); } catch { break; }
                backoffMs = Math.Min(backoffMs * 2, 15000);
            }
        }
    }

    public async Task ProcessPendingTransfersAsync(string linkId, CancellationToken ct = default)
    {
        await _processLock.WaitAsync(ct);
        try
        {
            string? uid = await _authService.EnsureAuthenticatedAsync(ct);
            string? idToken = await _authService.GetValidIdTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(idToken)) return;

            string url = $"{_databaseUrl}/links/{linkId}/transfers/events.json?auth={Uri.EscapeDataString(idToken)}";
            string json = await _httpClient.GetStringAsync(url, ct);
            if (string.IsNullOrWhiteSpace(json) || json == "null") return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var pairedDevice = _deviceRepository.GetPairedDevices()
                .FirstOrDefault(d => string.Equals(d.RemoteLinkId, linkId, StringComparison.Ordinal));
            string winDeviceId = _deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string transferId = prop.Name;
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;

                var env = JsonSerializer.Deserialize<RemoteTransferEnvelope>(prop.Value.GetRawText());
                if (env == null) continue;
                if (string.IsNullOrWhiteSpace(env.TransferId)) env.TransferId = transferId;

                if (string.Equals(env.SenderUid, uid, StringComparison.Ordinal) ||
                    string.Equals(env.SenderDeviceId, winDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!_inFlightTransfers.TryAdd(env.TransferId, 1))
                    continue;

                try
                {
                    await HandleSingleTransferAsync(linkId, env, pairedDevice, winDeviceId, uid, idToken, ct);
                }
                finally
                {
                    _inFlightTransfers.TryRemove(env.TransferId, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error processing pending remote transfers: {ex.Message}");
        }
        finally
        {
            _processLock.Release();
        }
    }

    internal async Task HandleSingleTransferAsync(
        string linkId,
        RemoteTransferEnvelope env,
        MobileDevice? pairedDevice,
        string winDeviceId,
        string windowsUid,
        string idToken,
        CancellationToken ct)
    {
        if (string.Equals(env.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            await DeleteTransferEventAsync(linkId, env.TransferId, idToken, ct);
            return;
        }

        if (!string.Equals(env.Status, "Available", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (env.ExpiresAtMs <= 0 || nowMs > env.ExpiresAtMs)
        {
            OrbitLogger.Warn(LogCategory, $"Remote transfer {env.TransferId} expired.");
            await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Expired", "Transfer expired.", idToken, ct);
            return;
        }

        var validationErr = ValidateEnvelope(linkId, env, pairedDevice, winDeviceId, windowsUid, nowMs);
        if (validationErr != TransferValidationError.None)
        {
            OrbitLogger.Warn(LogCategory, $"Rejected remote transfer {env.TransferId}: {validationErr}");
            await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Rejected", validationErr.ToString(), idToken, ct);
            return;
        }

        if (!_replayCache.TryRegister(env.TransferId, env.Signature, env.ExpiresAtMs, nowMs))
        {
            OrbitLogger.Warn(LogCategory, $"Rejected duplicate/replayed remote transfer {env.TransferId}.");
            await DeleteTransferEventAsync(linkId, env.TransferId, idToken, ct);
            return;
        }

        string transfersDir = _fileTransferService.GetTransfersDirectoryPath();
        Directory.CreateDirectory(transfersDir);

        long requiredBytes = env.FileSize + env.EncryptedSize + DiskHeadroomBytes;
        long availableBytes = _getAvailableFreeSpaceBytes(transfersDir);
        if (availableBytes >= 0 && availableBytes < requiredBytes)
        {
            OrbitLogger.Warn(LogCategory, $"Insufficient disk space for remote transfer {env.TransferId}. Required={requiredBytes}, Available={availableBytes}.");
            await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Failed", "Insufficient disk space on Windows.", idToken, ct);
            return;
        }

        string encTempPath = Path.Combine(transfersDir, $"remote_enc_{env.TransferId}.tmp");
        string decTempPath = Path.Combine(transfersDir, $"remote_dec_{env.TransferId}.tmp");

        try
        {
            await UpdateEventStatusAsync(linkId, env.TransferId, "Downloading", idToken, ct);
            await WriteAckAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Downloading", null, idToken, ct);

            long maxEncryptedBound = Math.Max(env.EncryptedSize, FileTransferCrypto.MaxRemoteFileSizeBytes + 4L * 1024 * 1024);
            bool downloaded = await DownloadStorageObjectWithRetryAsync(env.StoragePath, encTempPath, maxEncryptedBound, idToken, ct);
            if (!downloaded)
            {
                await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Failed", "Failed to download encrypted payload from Storage.", idToken, ct);
                return;
            }

            FileDecryptResult decResult;
            using (var encStream = new FileStream(encTempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var decStream = new FileStream(decTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                decResult = FileTransferCrypto.DecryptStream(
                    encStream,
                    decStream,
                    pairedDevice!.RemoteSharedSecret!,
                    env.TransferId,
                    env.FileSize,
                    env.PlaintextSha256);
            }

            if (!decResult.Success)
            {
                OrbitLogger.Warn(LogCategory, $"Decryption/integrity failed for {env.TransferId}: {decResult.Error} ({decResult.ErrorMessage})");
                await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Failed", decResult.ErrorMessage ?? decResult.Error.ToString(), idToken, ct);
                return;
            }

            var committed = await _fileTransferService.CommitRemoteFileAsync(
                env.TransferId,
                env.FileName,
                env.MimeType,
                decTempPath,
                decResult.ComputedPlaintextSha256 ?? env.PlaintextSha256,
                ct);

            if (committed == null)
            {
                await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Failed", "Failed to commit file to Transfers directory.", idToken, ct);
                return;
            }

            await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Completed", null, idToken, ct);
            await DeleteStorageObjectAsync(env.StoragePath, idToken, ct);
            OrbitLogger.Info(LogCategory, $"Remote transfer {env.TransferId} ('{committed.FileName}') completed and cloud object cleaned up.");
        }
        catch (OperationCanceledException)
        {
            OrbitLogger.Info(LogCategory, $"Remote transfer {env.TransferId} cancelled.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Remote transfer {env.TransferId} error: {ex.Message}");
            await WriteAckAndCleanupEventAsync(linkId, env.TransferId, winDeviceId, windowsUid, "Failed", "Transfer processing error.", idToken, ct);
        }
        finally
        {
            try { if (File.Exists(encTempPath)) File.Delete(encTempPath); } catch { }
            try { if (File.Exists(decTempPath)) File.Delete(decTempPath); } catch { }
        }
    }

    internal static TransferValidationError ValidateEnvelope(
        string expectedLinkId,
        RemoteTransferEnvelope env,
        MobileDevice? pairedDevice,
        string winDeviceId,
        string windowsUid,
        long nowMs)
    {
        if (string.IsNullOrWhiteSpace(env.TransferId) ||
            string.IsNullOrWhiteSpace(env.FileName) ||
            string.IsNullOrWhiteSpace(env.StoragePath) ||
            env.StoragePath.Contains("..", StringComparison.Ordinal))
        {
            return TransferValidationError.MalformedEnvelope;
        }

        if (!string.Equals(env.LinkId, expectedLinkId, StringComparison.Ordinal))
            return TransferValidationError.InvalidLinkId;

        if (pairedDevice == null || string.IsNullOrWhiteSpace(pairedDevice.RemoteSharedSecret))
            return TransferValidationError.UnauthorizedSender;

        if (!string.Equals(env.SenderDeviceId, pairedDevice.DeviceId, StringComparison.OrdinalIgnoreCase))
            return TransferValidationError.UnauthorizedSender;

        if (!string.IsNullOrWhiteSpace(pairedDevice.RemoteFirebaseUid) &&
            !string.Equals(env.SenderUid, pairedDevice.RemoteFirebaseUid, StringComparison.Ordinal))
        {
            return TransferValidationError.UnauthorizedSender;
        }

        if (!string.Equals(env.TargetUid, windowsUid, StringComparison.Ordinal))
            return TransferValidationError.InvalidTargetUid;

        if (!string.Equals(env.TargetDeviceId, winDeviceId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(env.TargetDeviceId, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return TransferValidationError.InvalidTargetDevice;
        }

        if (env.IssuedAtMs > nowMs + FileTransferCrypto.MaxClockSkewMs)
            return TransferValidationError.FutureTimestamp;

        if (env.EncryptionVersion != FileTransferCrypto.ProtocolVersion)
            return TransferValidationError.UnsupportedVersion;

        if (env.FileSize < 0 || env.FileSize > FileTransferCrypto.MaxRemoteFileSizeBytes || env.EncryptedSize <= 0)
            return TransferValidationError.FileTooLarge;

        if (!FileTransferCrypto.VerifyEnvelopeSignature(pairedDevice.RemoteSharedSecret, env))
            return TransferValidationError.InvalidSignature;

        return TransferValidationError.None;
    }

    private async Task<bool> DownloadStorageObjectWithRetryAsync(
        string storagePath,
        string destinationPath,
        long maxEncryptedBytes,
        string idToken,
        CancellationToken ct)
    {
        string url = $"{_storageApiBaseUrl}/{Uri.EscapeDataString(storagePath)}?alt=media";

        for (int attempt = 0; attempt <= MaxDownloadRetries; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Authorization", $"Firebase {idToken}");

                using var resp = await _downloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    if ((int)resp.StatusCode >= 500 && attempt < MaxDownloadRetries)
                    {
                        await Task.Delay(1000 * (attempt + 1), ct);
                        continue;
                    }
                    OrbitLogger.Warn(LogCategory, $"Storage download failed with HTTP {(int)resp.StatusCode} for {storagePath}.");
                    return false;
                }

                if (resp.Content.Headers.ContentLength is long contentLen && contentLen > maxEncryptedBytes)
                {
                    OrbitLogger.Warn(LogCategory, $"Storage object Content-Length ({contentLen}) exceeds bound ({maxEncryptedBytes}).");
                    return false;
                }

                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);

                byte[] buffer = new byte[64 * 1024];
                long totalRead = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    totalRead += read;
                    if (totalRead > maxEncryptedBytes)
                    {
                        OrbitLogger.Warn(LogCategory, $"Storage download exceeded max bound ({maxEncryptedBytes}). Aborting.");
                        return false;
                    }
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxDownloadRetries)
            {
                OrbitLogger.Warn(LogCategory, $"Storage download attempt {attempt + 1} failed: {ex.Message}. Retrying...");
                await Task.Delay(1000 * (attempt + 1), ct);
            }
        }

        return false;
    }

    private async Task DeleteStorageObjectAsync(string storagePath, string idToken, CancellationToken ct)
    {
        try
        {
            string url = $"{_storageApiBaseUrl}/{Uri.EscapeDataString(storagePath)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            req.Headers.TryAddWithoutValidation("Authorization", $"Firebase {idToken}");
            var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to delete cloud Storage object {storagePath}: HTTP {(int)resp.StatusCode}");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error deleting cloud Storage object {storagePath}: {ex.Message}");
        }
    }

    private async Task UpdateEventStatusAsync(string linkId, string transferId, string status, string idToken, CancellationToken ct)
    {
        try
        {
            string url = $"{_databaseUrl}/links/{linkId}/transfers/events/{transferId}/status.json?auth={Uri.EscapeDataString(idToken)}";
            using var req = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent($"\"{status}\"", Encoding.UTF8, "application/json")
            };
            await _httpClient.SendAsync(req, ct);
        }
        catch { }
    }

    private async Task WriteAckAsync(
        string linkId,
        string transferId,
        string targetDeviceId,
        string targetUid,
        string status,
        string? error,
        string idToken,
        CancellationToken ct)
    {
        try
        {
            var ack = new
            {
                transferId,
                targetDeviceId,
                ackedByUid = targetUid,
                status,
                error,
                ackedAtMs = new Dictionary<string, string> { [".sv"] = "timestamp" }
            };
            string url = $"{_databaseUrl}/links/{linkId}/transfers/acks/{transferId}.json?auth={Uri.EscapeDataString(idToken)}";
            using var req = new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(ack), Encoding.UTF8, "application/json")
            };
            await _httpClient.SendAsync(req, ct);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed writing transfer ack for {transferId}: {ex.Message}");
        }
    }

    private async Task WriteAckAndCleanupEventAsync(
        string linkId,
        string transferId,
        string targetDeviceId,
        string targetUid,
        string status,
        string? error,
        string idToken,
        CancellationToken ct)
    {
        await WriteAckAsync(linkId, transferId, targetDeviceId, targetUid, status, error, idToken, ct);
        await DeleteTransferEventAsync(linkId, transferId, idToken, ct);
    }

    private async Task DeleteTransferEventAsync(string linkId, string transferId, string idToken, CancellationToken ct)
    {
        try
        {
            string url = $"{_databaseUrl}/links/{linkId}/transfers/events/{transferId}.json?auth={Uri.EscapeDataString(idToken)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, url);
            await _httpClient.SendAsync(req, ct);
        }
        catch { }
    }

    private static long DefaultGetAvailableFreeSpaceBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return -1;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _processLock.Dispose();
        _httpClient.Dispose();
        _downloadClient.Dispose();
        _sseClient.Dispose();
    }
}
