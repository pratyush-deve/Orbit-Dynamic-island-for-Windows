using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Orbit.Core;
using Orbit.Models;

namespace Orbit.Services.Mobile;

public interface IPairedDeviceRepository
{
    IReadOnlyList<MobileDevice> GetPairedDevices();
    MobileDevice? GetDevice(string deviceId);
    void SaveDevice(MobileDevice device);
    void RemoveDevice(string deviceId);
    void UpdateDeviceStatus(string deviceId, bool isOnline, string statusText);
}

public sealed class PairedDeviceRepository : IPairedDeviceRepository
{
    private const string LogCategory = "PAIRED_DEVICES";
    private const int CurrentRecordSchemaVersion = 2;

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly List<MobileDevice> _devices = new();
    private readonly Dictionary<string, string> _undecryptableProtectedTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly string _storagePath;
    private readonly ICredentialProtectionService _credentialProtector;
    private readonly Action<string>? _beforeTempFileFlushHook;

    private bool _isWriteBlockedDueToCorruptFile;
    private bool _hasUnmigratedLegacyDataOnDisk;

    private sealed class PersistedPairedDeviceRecord
    {
        public int SchemaVersion { get; set; } = CurrentRecordSchemaVersion;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = "Android Device";
        public string DeviceModel { get; set; } = "Android";
        public string? Manufacturer { get; set; }
        public string OsVersion { get; set; } = "Android";
        public string AppVersion { get; set; } = "ORBIT Mobile";
        public bool IsOnline { get; set; }
        public DateTime LastConnected { get; set; } = DateTime.UtcNow;
        public string LastKnownStatus { get; set; } = "Disconnected";
        public string? IpAddress { get; set; }
        public int ReceiverPort { get; set; } = 8768;
        public string? ProtectedAuthToken { get; set; }
        public string? RemoteLinkId { get; set; }
        public string? RemoteFirebaseUid { get; set; }
        public string? ProtectedRemoteSecret { get; set; }

        // Deserialized only from legacy v1 plaintext files; always null when writing.
        public string? AuthToken { get; set; }
    }

    public PairedDeviceRepository()
        : this(
            ResolveDefaultStoragePath(),
            DpapiCredentialProtectionService.Shared,
            beforeTempFileFlushHook: null)
    {
    }

    public PairedDeviceRepository(
        string storagePath,
        ICredentialProtectionService credentialProtector,
        Action<string>? beforeTempFileFlushHook = null)
    {
        if (string.IsNullOrWhiteSpace(storagePath))
        {
            throw new ArgumentException("Storage path cannot be null or whitespace.", nameof(storagePath));
        }

        _storagePath = Path.GetFullPath(storagePath);
        _credentialProtector = credentialProtector ?? throw new ArgumentNullException(nameof(credentialProtector));
        _beforeTempFileFlushHook = beforeTempFileFlushHook;

        string? parentDir = Path.GetDirectoryName(_storagePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        LoadFromDisk();
    }

    private static string ResolveDefaultStoragePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var orbitDir = Path.Combine(appData, "ORBIT");
        Directory.CreateDirectory(orbitDir);
        return Path.Combine(orbitDir, "paired_devices.json");
    }

    public IReadOnlyList<MobileDevice> GetPairedDevices()
    {
        lock (_lock)
        {
            return _devices.ToList();
        }
    }

    public MobileDevice? GetDevice(string deviceId)
    {
        lock (_lock)
        {
            return _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void SaveDevice(MobileDevice device)
    {
        lock (_lock)
        {
            var existing = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, device.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.DeviceName = device.DeviceName;
                existing.DeviceModel = device.DeviceModel;
                existing.OsVersion = device.OsVersion;
                existing.AppVersion = device.AppVersion;
                existing.IsOnline = device.IsOnline;
                existing.LastConnected = device.LastConnected;
                existing.LastKnownStatus = device.LastKnownStatus;
                existing.IpAddress = device.IpAddress;
                if (!string.IsNullOrWhiteSpace(device.AuthToken)) existing.AuthToken = device.AuthToken;
                if (!string.IsNullOrWhiteSpace(device.RemoteLinkId)) existing.RemoteLinkId = device.RemoteLinkId;
                if (!string.IsNullOrWhiteSpace(device.RemoteFirebaseUid)) existing.RemoteFirebaseUid = device.RemoteFirebaseUid;
                if (!string.IsNullOrWhiteSpace(device.RemoteSharedSecret)) existing.RemoteSharedSecret = device.RemoteSharedSecret;
            }
            else
            {
                _devices.Add(device);
            }
            PersistToDisk();
        }
    }

    public void RemoveDevice(string deviceId)
    {
        lock (_lock)
        {
            _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            _undecryptableProtectedTokens.Remove(deviceId);
            PersistToDisk();
            ScrubDeviceFromBackupLocked(deviceId);
        }
    }

    /// <summary>
    /// Removes a forgotten device from the pre-migration backup (paired_devices.json.bak) so that no
    /// plaintext copy of its authentication token survives. Other devices in the backup are kept.
    /// </summary>
    private void ScrubDeviceFromBackupLocked(string deviceId)
    {
        string backupPath = _storagePath + ".bak";
        if (!File.Exists(backupPath))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(backupPath, Encoding.UTF8)) is not JsonArray array)
            {
                return;
            }

            bool removedAny = false;
            for (int i = array.Count - 1; i >= 0; i--)
            {
                if (array[i] is JsonObject obj &&
                    obj.Any(kv => kv.Key.Equals("DeviceId", StringComparison.OrdinalIgnoreCase) &&
                                  string.Equals(kv.Value?.ToString(), deviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    array.RemoveAt(i);
                    removedAny = true;
                }
            }

            if (!removedAny)
            {
                return;
            }

            if (array.Count == 0)
            {
                File.Delete(backupPath);
                OrbitLogger.Info(LogCategory, "Removed pre-migration backup: it contained only the forgotten device.");
                return;
            }

            string tempPath = $"{backupPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, array.ToJsonString(WriteJsonOptions), Encoding.UTF8);
                File.Move(tempPath, backupPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }

            OrbitLogger.Info(LogCategory, "Scrubbed forgotten device from pre-migration backup.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Could not scrub forgotten device from backup '{backupPath}': {ex.Message}");
        }
    }

    public void UpdateDeviceStatus(string deviceId, bool isOnline, string statusText)
    {
        lock (_lock)
        {
            var device = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (device != null)
            {
                device.IsOnline = isOnline;
                device.LastKnownStatus = statusText;
                if (isOnline)
                {
                    device.LastConnected = DateTime.UtcNow;
                }
                PersistToDisk();
            }
        }
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            _devices.Clear();
            _undecryptableProtectedTokens.Clear();
            _isWriteBlockedDueToCorruptFile = false;
            _hasUnmigratedLegacyDataOnDisk = false;

            if (!File.Exists(_storagePath))
            {
                return;
            }

            List<PersistedPairedDeviceRecord>? loadedRecords;
            try
            {
                string json = File.ReadAllText(_storagePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    QuarantineCorruptFile("Paired-device JSON file is empty or whitespace.");
                    return;
                }

                loadedRecords = JsonSerializer.Deserialize<List<PersistedPairedDeviceRecord>>(json, ReadJsonOptions);
                if (loadedRecords == null)
                {
                    QuarantineCorruptFile("Paired-device JSON deserialized to null.");
                    return;
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, $"Paired-device storage at '{_storagePath}' is corrupt or unreadable.", ex);
                QuarantineCorruptFile(ex.Message);
                return;
            }

            if (loadedRecords.Count == 0)
            {
                return;
            }

            // Filter out any legacy dummy mock device entries
            var cleanRecords = loadedRecords
                .Where(d => !string.Equals(d.DeviceId, "pixel-8-pratyush", StringComparison.Ordinal))
                .ToList();

            bool requiresMigration = false;

            foreach (var record in cleanRecords)
            {
                string? resolvedPlaintextToken = null;

                if (!string.IsNullOrWhiteSpace(record.ProtectedAuthToken))
                {
                    if (_credentialProtector.TryUnprotect(record.ProtectedAuthToken, out string? decrypted, out bool wasPlain))
                    {
                        resolvedPlaintextToken = decrypted;
                        if (wasPlain)
                        {
                            requiresMigration = true;
                        }
                    }
                    else
                    {
                        _undecryptableProtectedTokens[record.DeviceId] = record.ProtectedAuthToken;
                        OrbitLogger.Error(
                            LogCategory,
                            $"Failed to decrypt ProtectedAuthToken for paired device '{record.DeviceName}' (DeviceId: '{record.DeviceId}'). Preserving original ciphertext.");
                    }

                    // Scrub any co-existing legacy plaintext property if present alongside ProtectedAuthToken
                    if (!string.IsNullOrWhiteSpace(record.AuthToken))
                    {
                        requiresMigration = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(record.AuthToken))
                {
                    if (_credentialProtector.TryUnprotect(record.AuthToken, out string? legacyToken, out bool wasPlain))
                    {
                        resolvedPlaintextToken = legacyToken;
                        requiresMigration = true;
                        if (!wasPlain)
                        {
                            // DPAPI string stored in legacy AuthToken field: migrate to ProtectedAuthToken field
                            requiresMigration = true;
                        }
                    }
                    else
                    {
                        _undecryptableProtectedTokens[record.DeviceId] = record.AuthToken;
                        OrbitLogger.Error(
                            LogCategory,
                            $"Failed to unprotect credential in legacy AuthToken field for device '{record.DeviceName}' (DeviceId: '{record.DeviceId}'). Preserving original value.");
                    }
                }

                string? resolvedRemoteSecret = null;
                if (!string.IsNullOrWhiteSpace(record.ProtectedRemoteSecret) &&
                    _credentialProtector.TryUnprotect(record.ProtectedRemoteSecret, out string? decryptedSecret, out bool secretWasPlain) &&
                    !secretWasPlain)
                {
                    resolvedRemoteSecret = decryptedSecret;
                }

                _devices.Add(new MobileDevice
                {
                    DeviceId = record.DeviceId,
                    DeviceName = record.DeviceName,
                    DeviceModel = record.DeviceModel,
                    Manufacturer = record.Manufacturer,
                    OsVersion = record.OsVersion,
                    AppVersion = record.AppVersion,
                    IsOnline = record.IsOnline,
                    LastConnected = record.LastConnected,
                    LastKnownStatus = record.LastKnownStatus,
                    IpAddress = record.IpAddress,
                    ReceiverPort = record.ReceiverPort,
                    AuthToken = resolvedPlaintextToken,
                    RemoteLinkId = record.RemoteLinkId,
                    RemoteFirebaseUid = record.RemoteFirebaseUid,
                    RemoteSharedSecret = resolvedRemoteSecret
                });
            }

            if (requiresMigration)
            {
                _hasUnmigratedLegacyDataOnDisk = true;
                MigrateLegacyCredentialsLocked();
            }
        }
    }

    private void MigrateLegacyCredentialsLocked()
    {
        try
        {
            EnsureBackupBeforeMigration();
            WriteAndVerifyProtectedFileLocked(isMigration: true);
            _hasUnmigratedLegacyDataOnDisk = false;
            OrbitLogger.Info(LogCategory, $"Successfully migrated {_devices.Count} paired device record(s) to Windows DPAPI protection.");
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(
                LogCategory,
                $"Backward-compatible DPAPI credential migration failed for '{_storagePath}'. Original paired_devices.json has been preserved intact.",
                ex);
        }
    }

    private void EnsureBackupBeforeMigration()
    {
        if (!File.Exists(_storagePath))
        {
            return;
        }

        string backupPath = _storagePath + ".bak";
        if (!File.Exists(backupPath))
        {
            File.Copy(_storagePath, backupPath, overwrite: false);
            OrbitLogger.Info(LogCategory, $"Created pre-migration backup at '{backupPath}'.");
        }
    }

    private void QuarantineCorruptFile(string reason)
    {
        _isWriteBlockedDueToCorruptFile = true;

        try
        {
            if (File.Exists(_storagePath))
            {
                string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
                string suffix = Guid.NewGuid().ToString("N")[..8];
                string quarantinePath = $"{_storagePath}.corrupt_{timestamp}_{suffix}";
                File.Copy(_storagePath, quarantinePath, overwrite: false);
                OrbitLogger.Warn(
                    LogCategory,
                    $"Preserved quarantine copy of corrupt paired-device file at '{quarantinePath}' (Reason: {reason}). Repository writes are blocked to prevent data loss.");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to create quarantine copy of '{_storagePath}': {ex.Message}");
        }
    }

    private void PersistToDisk()
    {
        if (_isWriteBlockedDueToCorruptFile)
        {
            OrbitLogger.Error(
                LogCategory,
                $"Refusing to write to '{_storagePath}' because the existing file failed to load due to corruption. Original file remains untouched.");
            return;
        }

        try
        {
            if (_hasUnmigratedLegacyDataOnDisk)
            {
                EnsureBackupBeforeMigration();
            }

            WriteAndVerifyProtectedFileLocked(isMigration: _hasUnmigratedLegacyDataOnDisk);
            _hasUnmigratedLegacyDataOnDisk = false;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to persist paired devices to disk: {ex.Message}");
        }
    }

    private void WriteAndVerifyProtectedFileLocked(bool isMigration)
    {
        var recordsToWrite = new List<PersistedPairedDeviceRecord>(_devices.Count);
        var expectedPlaintextByIndex = new Dictionary<int, string>();
        var expectedPreservedCiphertextByIndex = new Dictionary<int, string>();

        for (int i = 0; i < _devices.Count; i++)
        {
            var dev = _devices[i];
            string? protectedToken = null;

            if (!string.IsNullOrWhiteSpace(dev.AuthToken))
            {
                protectedToken = _credentialProtector.Protect(dev.AuthToken);
                expectedPlaintextByIndex[i] = dev.AuthToken;
                _undecryptableProtectedTokens.Remove(dev.DeviceId);
            }
            else if (_undecryptableProtectedTokens.TryGetValue(dev.DeviceId, out string? preservedCiphertext) &&
                     !string.IsNullOrWhiteSpace(preservedCiphertext))
            {
                protectedToken = preservedCiphertext;
                expectedPreservedCiphertextByIndex[i] = preservedCiphertext;
            }

            string? protectedRemoteSecret = null;
            if (!string.IsNullOrWhiteSpace(dev.RemoteSharedSecret))
            {
                protectedRemoteSecret = _credentialProtector.Protect(dev.RemoteSharedSecret);
            }

            recordsToWrite.Add(new PersistedPairedDeviceRecord
            {
                SchemaVersion = CurrentRecordSchemaVersion,
                DeviceId = dev.DeviceId,
                DeviceName = dev.DeviceName,
                DeviceModel = dev.DeviceModel,
                Manufacturer = dev.Manufacturer,
                OsVersion = dev.OsVersion,
                AppVersion = dev.AppVersion,
                IsOnline = dev.IsOnline,
                LastConnected = dev.LastConnected,
                LastKnownStatus = dev.LastKnownStatus,
                IpAddress = dev.IpAddress,
                ReceiverPort = dev.ReceiverPort,
                ProtectedAuthToken = protectedToken,
                RemoteLinkId = dev.RemoteLinkId,
                RemoteFirebaseUid = dev.RemoteFirebaseUid,
                ProtectedRemoteSecret = protectedRemoteSecret,
                AuthToken = null
            });
        }

        string? directory = Path.GetDirectoryName(_storagePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_storagePath}.{Guid.NewGuid():N}.tmp";
        string serializedJson = JsonSerializer.Serialize(recordsToWrite, WriteJsonOptions);
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(serializedJson);

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                _beforeTempFileFlushHook?.Invoke(tempPath);
                fs.Flush(flushToDisk: true);
            }

            // Read back temporary file and verify every protected credential before atomic replacement
            string readBackJson = File.ReadAllText(tempPath, Encoding.UTF8);
            var verifiedRecords = JsonSerializer.Deserialize<List<PersistedPairedDeviceRecord>>(readBackJson, ReadJsonOptions);
            if (verifiedRecords == null || verifiedRecords.Count != recordsToWrite.Count)
            {
                throw new InvalidDataException("Temporary paired-device file verification failed: record count mismatch.");
            }

            for (int i = 0; i < verifiedRecords.Count; i++)
            {
                var verified = verifiedRecords[i];

                if (verified.AuthToken != null)
                {
                    throw new InvalidDataException("Temporary paired-device file verification failed: plaintext AuthToken field present.");
                }

                if (expectedPlaintextByIndex.TryGetValue(i, out string? expectedPlaintext))
                {
                    if (string.IsNullOrWhiteSpace(verified.ProtectedAuthToken) ||
                        !_credentialProtector.TryUnprotect(verified.ProtectedAuthToken, out string? actualPlaintext, out bool wasPlaintext) ||
                        wasPlaintext ||
                        !string.Equals(expectedPlaintext, actualPlaintext, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            isMigration
                                ? $"Migration verification failed for device '{verified.DeviceId}': decrypted token did not match original credential."
                                : $"Credential verification failed for device '{verified.DeviceId}'.");
                    }
                }
                else if (expectedPreservedCiphertextByIndex.TryGetValue(i, out string? expectedCiphertext))
                {
                    if (!string.Equals(expectedCiphertext, verified.ProtectedAuthToken, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            $"Verification failed for device '{verified.DeviceId}': undecryptable ciphertext was not preserved.");
                    }
                }
            }

            File.Move(tempPath, _storagePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch { }

            throw;
        }
    }
}
