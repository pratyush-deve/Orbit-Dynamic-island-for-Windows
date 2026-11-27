using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Mobile;

public record ReceivedFileItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public string FileName { get; init; } = string.Empty;
    public string StoredFileName { get; init; } = string.Empty;
    public string StoredFilePath { get; init; } = string.Empty;
    public long FileSize { get; init; }
    public string MimeType { get; init; } = "application/octet-stream";
    public DateTime ReceivedAt { get; init; } = DateTime.UtcNow;
    public string Sha256 { get; init; } = string.Empty;

    public string FormattedSize => FormatBytes(FileSize);

    public string ReceivedTimeAgo
    {
        get
        {
            var diff = DateTime.UtcNow - ReceivedAt.ToUniversalTime();
            if (diff.TotalSeconds < 60) return "Received just now";
            if (diff.TotalMinutes < 60) return $"Received {(int)diff.TotalMinutes} min ago";
            if (diff.TotalHours < 24) return $"Received {(int)diff.TotalHours}h ago";
            return ReceivedAt.ToLocalTime().ToString("MMM dd, yyyy");
        }
    }

    public bool IsImage => FileCategory == "image";

    public string FileCategory
    {
        get
        {
            string ext = Path.GetExtension(FileName).ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" => "image",
                ".pdf" => "pdf",
                ".xlsx" or ".xls" or ".xlsm" or ".csv" or ".ods" => "spreadsheet",
                ".docx" or ".doc" or ".txt" or ".rtf" or ".odt" or ".md" or ".json" or ".xml" => "document",
                ".pptx" or ".ppt" or ".odp" => "presentation",
                ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".wmv" => "video",
                ".mp3" or ".wav" or ".m4a" or ".aac" or ".flac" or ".ogg" or ".wma" => "audio",
                ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" => "archive",
                _ => "other"
            };
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB";
    }
}

public sealed class InitTransferResult
{
    public bool Success { get; init; }
    public string TransferId { get; init; } = string.Empty;
    public string Status { get; init; } = "ready";
    public string? ErrorMessage { get; init; }
    public List<int> ReceivedChunks { get; init; } = new();
}

public interface IMobileFileTransferService
{
    event Action<ReceivedFileItem>? FileReceived;
    event Action<string>? FileDeleted;
    event Action? FilesCleared;

    Task<InitTransferResult> InitializeTransferAsync(
        string transferId,
        string fileName,
        long fileSize,
        string mimeType,
        int totalChunks,
        int chunkSize,
        string sha256);

    Task<bool> WriteChunkAsync(
        string transferId,
        int chunkIndex,
        Stream chunkStream,
        int chunkLength,
        string? chunkSha256,
        CancellationToken ct);

    Task<bool> WriteChunkAsync(
        string transferId,
        int chunkIndex,
        byte[]? initialBytes,
        Stream remainingStream,
        int totalChunkLength,
        string? chunkSha256,
        CancellationToken ct);

    Task<ReceivedFileItem?> CompleteTransferAsync(
        string transferId,
        string fullSha256,
        CancellationToken ct);

    Task<ReceivedFileItem?> CommitRemoteFileAsync(
        string transferId,
        string fileName,
        string mimeType,
        string decryptedTempFilePath,
        string computedSha256,
        CancellationToken ct);

    Task<bool> CancelTransferAsync(string transferId);

    IReadOnlyList<ReceivedFileItem> GetReceivedFiles();
    Task<bool> DeleteFileAsync(string fileId);
    Task<int> ClearAllFilesAsync();
    string GetTransfersDirectoryPath();
}

public sealed class MobileFileTransferService : IMobileFileTransferService
{
    private const string LogCategory = "MOBILE_FILE_TRANSFER";
    private readonly string _transfersDirectory;
    private readonly string _manifestPath;
    private readonly List<ReceivedFileItem> _receivedFiles = new();
    private readonly ConcurrentDictionary<string, ActiveTransferSession> _activeTransfers = new();
    private readonly object _manifestLock = new();

    public event Action<ReceivedFileItem>? FileReceived;
    public event Action<string>? FileDeleted;
    public event Action? FilesCleared;

    private sealed class ActiveTransferSession
    {
        public string TransferId { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public long FileSize { get; init; }
        public string MimeType { get; init; } = string.Empty;
        public int TotalChunks { get; init; }
        public int ChunkSize { get; init; }
        public string ExpectedSha256 { get; init; } = string.Empty;
        public string TempFilePath { get; init; } = string.Empty;
        public HashSet<int> ReceivedChunks { get; } = new();
        public object SessionLock { get; } = new();
        public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    }

    public MobileFileTransferService(string? customStorageDir = null)
    {
        if (!string.IsNullOrWhiteSpace(customStorageDir))
        {
            _transfersDirectory = customStorageDir;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _transfersDirectory = Path.Combine(localAppData, "Orbit", "Transfers");
        }

        _manifestPath = Path.Combine(_transfersDirectory, "transfers.json");

        try
        {
            Directory.CreateDirectory(_transfersDirectory);
            CleanupOldTempFiles();
            LoadManifest();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed during initialization: {ex.Message}");
        }
    }

    public string GetTransfersDirectoryPath() => _transfersDirectory;

    public IReadOnlyList<ReceivedFileItem> GetReceivedFiles()
    {
        lock (_manifestLock)
        {
            return _receivedFiles.OrderByDescending(f => f.ReceivedAt).ToList();
        }
    }

    public Task<InitTransferResult> InitializeTransferAsync(
        string transferId,
        string fileName,
        long fileSize,
        string mimeType,
        int totalChunks,
        int chunkSize,
        string sha256)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return Task.FromResult(new InitTransferResult { Success = false, ErrorMessage = "Invalid transfer ID" });
        }
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return Task.FromResult(new InitTransferResult { Success = false, ErrorMessage = "Invalid file name" });
        }
        if (fileSize < 0)
        {
            return Task.FromResult(new InitTransferResult { Success = false, ErrorMessage = "File size cannot be negative" });
        }

        string rawName = Path.GetFileName(fileName.Trim());
        char[] invalidChars = Path.GetInvalidFileNameChars();
        string cleanName = string.Concat(rawName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries)).Trim();
        string ext = Path.GetExtension(cleanName);
        string baseName = Path.GetFileNameWithoutExtension(cleanName);

        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = $"transfer_{DateTime.UtcNow.Ticks}";
        }
        string sanitizedFileName = string.IsNullOrWhiteSpace(ext) ? baseName : $"{baseName}{ext}";

        string tempFilePath = Path.Combine(_transfersDirectory, $"incomplete_{transferId}.tmp");

        try
        {
            Directory.CreateDirectory(_transfersDirectory);

            // Pre-allocate or create empty file
            using (var fs = new FileStream(tempFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                if (fileSize > 0)
                {
                    fs.SetLength(fileSize);
                }
            }

            var session = new ActiveTransferSession
            {
                TransferId = transferId,
                FileName = sanitizedFileName,
                FileSize = fileSize,
                MimeType = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType,
                TotalChunks = Math.Max(1, totalChunks),
                ChunkSize = Math.Max(1024, chunkSize),
                ExpectedSha256 = sha256 ?? string.Empty,
                TempFilePath = tempFilePath
            };

            _activeTransfers[transferId] = session;
            OrbitLogger.Info(LogCategory, $"Initialized transfer {transferId} for '{sanitizedFileName}' ({fileSize} bytes, {totalChunks} chunks).");

            return Task.FromResult(new InitTransferResult
            {
                Success = true,
                TransferId = transferId,
                Status = "ready",
                ReceivedChunks = new List<int>()
            });
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to init transfer {transferId}: {ex.Message}");
            return Task.FromResult(new InitTransferResult
            {
                Success = false,
                TransferId = transferId,
                ErrorMessage = ex.Message
            });
        }
    }

    public Task<bool> WriteChunkAsync(
        string transferId,
        int chunkIndex,
        Stream chunkStream,
        int chunkLength,
        string? chunkSha256,
        CancellationToken ct)
    {
        return WriteChunkAsync(transferId, chunkIndex, null, chunkStream, chunkLength, chunkSha256, ct);
    }

    public async Task<bool> WriteChunkAsync(
        string transferId,
        int chunkIndex,
        byte[]? initialBytes,
        Stream remainingStream,
        int totalChunkLength,
        string? chunkSha256,
        CancellationToken ct)
    {
        if (!_activeTransfers.TryGetValue(transferId, out var session))
        {
            OrbitLogger.Warn(LogCategory, $"Transfer session {transferId} not found for chunk {chunkIndex}.");
            return false;
        }

        if (totalChunkLength < 0) return false;

        long offset = (long)chunkIndex * session.ChunkSize;
        byte[] buffer = new byte[totalChunkLength];
        int totalRead = 0;

        // Copy initial pre-buffered bytes if any
        if (initialBytes != null && initialBytes.Length > 0)
        {
            int toCopy = Math.Min(initialBytes.Length, totalChunkLength);
            Buffer.BlockCopy(initialBytes, 0, buffer, 0, toCopy);
            totalRead += toCopy;
        }

        while (totalRead < totalChunkLength)
        {
            int read = await remainingStream.ReadAsync(buffer.AsMemory(totalRead, totalChunkLength - totalRead), ct);
            if (read <= 0) break;
            totalRead += read;
        }

        if (totalRead != totalChunkLength)
        {
            OrbitLogger.Warn(LogCategory, $"Chunk {chunkIndex} read mismatch: expected {totalChunkLength}, got {totalRead}.");
            return false;
        }

        // Verify chunk hash if provided
        if (!string.IsNullOrWhiteSpace(chunkSha256))
        {
            string calculatedChunkHash = ComputeSha256Hex(buffer);
            if (!string.Equals(calculatedChunkHash, chunkSha256, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Warn(LogCategory, $"Chunk {chunkIndex} SHA-256 hash mismatch.");
                return false;
            }
        }

        // Write directly at offset in the temporary file
        lock (session.SessionLock)
        {
            try
            {
                using var fs = new FileStream(session.TempFilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fs.Seek(offset, SeekOrigin.Begin);
                fs.Write(buffer, 0, buffer.Length);
                fs.Flush();

                session.ReceivedChunks.Add(chunkIndex);
                return true;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error writing chunk {chunkIndex} for transfer {transferId}: {ex.Message}");
                return false;
            }
        }
    }

    public async Task<ReceivedFileItem?> CompleteTransferAsync(
        string transferId,
        string fullSha256,
        CancellationToken ct)
    {
        if (!_activeTransfers.TryRemove(transferId, out var session))
        {
            OrbitLogger.Warn(LogCategory, $"CompleteTransfer: session {transferId} not found.");
            return null;
        }

        string tempPath = session.TempFilePath;
        if (!File.Exists(tempPath))
        {
            OrbitLogger.Warn(LogCategory, $"CompleteTransfer: temp file '{tempPath}' does not exist.");
            return null;
        }

        // Integrity verification
        string computedHash;
        using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var sha256 = SHA256.Create();
            byte[] hashBytes = await sha256.ComputeHashAsync(fs, ct);
            computedHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        }

        string expected = (string.IsNullOrWhiteSpace(fullSha256) ? session.ExpectedSha256 : fullSha256).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(expected) && !string.Equals(computedHash, expected, StringComparison.OrdinalIgnoreCase))
        {
            OrbitLogger.Warn(LogCategory, $"Checksum mismatch for transfer {transferId}. Expected {expected}, got {computedHash}.");
            try { File.Delete(tempPath); } catch { }
            return null;
        }

        // Generate non-colliding destination file name
        string storedFileName = ResolveUniqueFileName(_transfersDirectory, session.FileName);
        string finalPath = Path.Combine(_transfersDirectory, storedFileName);

        try
        {
            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(tempPath, finalPath);

            var item = new ReceivedFileItem
            {
                Id = transferId,
                FileName = session.FileName,
                StoredFileName = storedFileName,
                StoredFilePath = finalPath,
                FileSize = new FileInfo(finalPath).Length,
                MimeType = session.MimeType,
                ReceivedAt = DateTime.UtcNow,
                Sha256 = computedHash
            };

            lock (_manifestLock)
            {
                _receivedFiles.RemoveAll(f => f.Id == transferId);
                _receivedFiles.Add(item);
                SaveManifest();
            }

            OrbitLogger.Info(LogCategory, $"Transfer completed: '{item.FileName}' ({item.FormattedSize}) stored at '{finalPath}'.");
            FileReceived?.Invoke(item);
            return item;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to finalize received file {transferId}: {ex.Message}");
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return null;
        }
    }

    public Task<ReceivedFileItem?> CommitRemoteFileAsync(
        string transferId,
        string fileName,
        string mimeType,
        string decryptedTempFilePath,
        string computedSha256,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(transferId) || !File.Exists(decryptedTempFilePath))
            return Task.FromResult<ReceivedFileItem?>(null);

        ct.ThrowIfCancellationRequested();

        string rawName = Path.GetFileName((fileName ?? string.Empty).Trim());
        char[] invalidChars = Path.GetInvalidFileNameChars();
        string cleanName = string.Concat(rawName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries)).Trim();
        string ext = Path.GetExtension(cleanName);
        string baseName = Path.GetFileNameWithoutExtension(cleanName);
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = $"transfer_{DateTime.UtcNow.Ticks}";
        string sanitizedFileName = string.IsNullOrWhiteSpace(ext) ? baseName : $"{baseName}{ext}";

        try
        {
            Directory.CreateDirectory(_transfersDirectory);
            string storedFileName = ResolveUniqueFileName(_transfersDirectory, sanitizedFileName);
            string finalPath = Path.Combine(_transfersDirectory, storedFileName);

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(decryptedTempFilePath, finalPath);

            var item = new ReceivedFileItem
            {
                Id = transferId,
                FileName = sanitizedFileName,
                StoredFileName = storedFileName,
                StoredFilePath = finalPath,
                FileSize = new FileInfo(finalPath).Length,
                MimeType = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType,
                ReceivedAt = DateTime.UtcNow,
                Sha256 = computedSha256 ?? string.Empty
            };

            lock (_manifestLock)
            {
                _receivedFiles.RemoveAll(f => f.Id == transferId);
                _receivedFiles.Add(item);
                SaveManifest();
            }

            OrbitLogger.Info(LogCategory, $"Remote transfer completed: '{item.FileName}' ({item.FormattedSize}) stored at '{finalPath}'.");
            FileReceived?.Invoke(item);
            return Task.FromResult<ReceivedFileItem?>(item);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to commit remote file {transferId}: {ex.Message}");
            return Task.FromResult<ReceivedFileItem?>(null);
        }
    }

    public Task<bool> CancelTransferAsync(string transferId)
    {
        if (_activeTransfers.TryRemove(transferId, out var session))
        {
            try
            {
                if (File.Exists(session.TempFilePath))
                {
                    File.Delete(session.TempFilePath);
                }
                OrbitLogger.Info(LogCategory, $"Cancelled transfer {transferId}. Cleaned temp file.");
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error deleting temp file on cancel: {ex.Message}");
                return Task.FromResult(true);
            }
        }
        return Task.FromResult(false);
    }

    public Task<bool> DeleteFileAsync(string fileId)
    {
        ReceivedFileItem? target = null;
        lock (_manifestLock)
        {
            target = _receivedFiles.FirstOrDefault(f => f.Id == fileId);
            if (target != null)
            {
                _receivedFiles.Remove(target);
                SaveManifest();
            }
        }

        if (target != null)
        {
            try
            {
                if (File.Exists(target.StoredFilePath))
                {
                    File.Delete(target.StoredFilePath);
                }
                OrbitLogger.Info(LogCategory, $"Deleted received file '{target.FileName}' ({fileId}).");
                FileDeleted?.Invoke(fileId);
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error deleting file {target.StoredFilePath}: {ex.Message}");
                FileDeleted?.Invoke(fileId);
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<int> ClearAllFilesAsync()
    {
        List<ReceivedFileItem> toDelete;
        lock (_manifestLock)
        {
            toDelete = _receivedFiles.ToList();
            _receivedFiles.Clear();
            SaveManifest();
        }

        int count = 0;
        foreach (var file in toDelete)
        {
            try
            {
                if (File.Exists(file.StoredFilePath))
                {
                    File.Delete(file.StoredFilePath);
                }
                count++;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error clearing file {file.StoredFilePath}: {ex.Message}");
            }
        }

        OrbitLogger.Info(LogCategory, $"Cleared {count} received files from temporary storage.");
        FilesCleared?.Invoke();
        return Task.FromResult(count);
    }

    private static string ResolveUniqueFileName(string directory, string desiredName)
    {
        string baseName = Path.GetFileNameWithoutExtension(desiredName);
        string ext = Path.GetExtension(desiredName);
        string currentCandidate = desiredName;
        int counter = 1;

        while (File.Exists(Path.Combine(directory, currentCandidate)))
        {
            currentCandidate = $"{baseName} ({counter}){ext}";
            counter++;
        }

        return currentCandidate;
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        using var sha256 = SHA256.Create();
        byte[] hash = sha256.ComputeHash(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private void CleanupOldTempFiles()
    {
        try
        {
            foreach (var pattern in new[] { "incomplete_*.tmp", "remote_enc_*.tmp", "remote_dec_*.tmp" })
            {
                var tmpFiles = Directory.GetFiles(_transfersDirectory, pattern);
                foreach (var file in tmpFiles)
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private void LoadManifest()
    {
        lock (_manifestLock)
        {
            _receivedFiles.Clear();
            if (!File.Exists(_manifestPath)) return;

            try
            {
                string json = File.ReadAllText(_manifestPath);
                var items = JsonSerializer.Deserialize<List<ReceivedFileItem>>(json);
                if (items != null)
                {
                    foreach (var item in items)
                    {
                        // Ensure file still exists on disk
                        if (File.Exists(item.StoredFilePath))
                        {
                            _receivedFiles.Add(item);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to load transfers manifest: {ex.Message}");
            }
        }
    }

    private void SaveManifest()
    {
        lock (_manifestLock)
        {
            try
            {
                string tempManifest = _manifestPath + ".tmp";
                string json = JsonSerializer.Serialize(_receivedFiles, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tempManifest, json);
                File.Move(tempManifest, _manifestPath, overwrite: true);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to save transfers manifest: {ex.Message}");
            }
        }
    }
}
