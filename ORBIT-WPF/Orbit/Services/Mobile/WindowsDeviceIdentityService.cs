using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orbit.Core;

namespace Orbit.Services.Mobile;

/// <summary>
/// Immutable snapshot of this Windows installation's persistent device identity and public cryptographic metadata.
/// Contains zero private-key material; the private key resides exclusively in Windows CNG Key Storage Provider.
/// </summary>
public sealed record WindowsDeviceIdentity
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("deviceId")]
    public string DeviceId { get; init; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; init; } = string.Empty;

    [JsonPropertyName("keyAlgorithm")]
    public string KeyAlgorithm { get; init; } = WindowsDeviceIdentityService.AlgorithmName;

    [JsonPropertyName("cngKeyName")]
    public string CngKeyName { get; init; } = string.Empty;

    [JsonPropertyName("keyVersion")]
    public int KeyVersion { get; init; } = 1;

    [JsonPropertyName("publicKeySpkiBase64")]
    public string PublicKeySpkiBase64 { get; init; } = string.Empty;

    [JsonPropertyName("fingerprintSha256")]
    public string FingerprintSha256 { get; init; } = string.Empty;

    [JsonPropertyName("createdAtUtc")]
    public DateTime CreatedAtUtc { get; init; }

    [JsonPropertyName("lastKeyRotatedAtUtc")]
    public DateTime? LastKeyRotatedAtUtc { get; init; }
}

/// <summary>
/// Provides lazy-initialized persistent Windows device identity backed by Windows CNG (ECDSA P-256).
/// </summary>
public interface IWindowsDeviceIdentityService
{
    /// <summary>
    /// Gets the persistent Windows device identity, lazily creating or recovering it on first access.
    /// </summary>
    WindowsDeviceIdentity GetIdentity();

    /// <summary>
    /// Exports the device's public key in X.509 SubjectPublicKeyInfo (SPKI) DER format.
    /// </summary>
    byte[] GetPublicKeySpki();

    /// <summary>
    /// Signs arbitrary data with the non-exportable Windows CNG ECDSA P-256 private key using SHA-256.
    /// Defaults to RFC 3279 ASN.1 DER signature encoding for direct Android JCA (SHA256withECDSA) interoperability.
    /// </summary>
    byte[] SignData(
        ReadOnlySpan<byte> data,
        DSASignatureFormat signatureFormat = DSASignatureFormat.Rfc3279DerSequence);

    /// <summary>
    /// Verifies a SHA-256 ECDSA signature against this device's SPKI public key.
    /// </summary>
    bool VerifyData(
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> signature,
        DSASignatureFormat signatureFormat = DSASignatureFormat.Rfc3279DerSequence);
}

/// <summary>
/// Persistent Windows device identity implementation storing public metadata atomically in
/// %LOCALAPPDATA%\ORBIT\device_identity.json and protecting the ECDSA P-256 private key as
/// non-exportable inside the Windows CNG Software Key Storage Provider.
/// </summary>
public sealed class WindowsDeviceIdentityService : IWindowsDeviceIdentityService
{
    private const string LogCategory = "DEVICE_IDENTITY";
    public const int CurrentSchemaVersion = 1;
    public const string AlgorithmName = "ECDSA_P256";
    public const string DefaultCngKeyPrefix = "ORBIT_Windows_Identity_P256";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _storageFilePath;
    private readonly string _cngKeyNamePrefix;
    private readonly object _syncLock = new();
    private WindowsDeviceIdentity? _cachedIdentity;

    public string StorageFilePath => _storageFilePath;

    public WindowsDeviceIdentityService(
        string? storageFilePath = null,
        string? cngKeyNamePrefix = null)
    {
        if (!string.IsNullOrWhiteSpace(storageFilePath))
        {
            _storageFilePath = Path.GetFullPath(storageFilePath);
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _storageFilePath = Path.Combine(localAppData, "ORBIT", "device_identity.json");
        }

        _cngKeyNamePrefix = !string.IsNullOrWhiteSpace(cngKeyNamePrefix)
            ? cngKeyNamePrefix.Trim()
            : DefaultCngKeyPrefix;
    }

    public WindowsDeviceIdentity GetIdentity()
    {
        lock (_syncLock)
        {
            if (_cachedIdentity != null)
            {
                return _cachedIdentity;
            }

            _cachedIdentity = LoadOrCreateIdentityLocked();
            return _cachedIdentity;
        }
    }

    public byte[] GetPublicKeySpki()
    {
        var identity = GetIdentity();
        return Convert.FromBase64String(identity.PublicKeySpkiBase64);
    }

    public byte[] SignData(
        ReadOnlySpan<byte> data,
        DSASignatureFormat signatureFormat = DSASignatureFormat.Rfc3279DerSequence)
    {
        lock (_syncLock)
        {
            var identity = _cachedIdentity ??= LoadOrCreateIdentityLocked();

            if (!TryOpenValidatedCngKey(identity.CngKeyName, out var cngKey, out var failureReason))
            {
                OrbitLogger.Warn(
                    LogCategory,
                    $"CNG key '{identity.CngKeyName}' unavailable during SignData ({failureReason}). Recovering keypair while preserving DeviceId '{identity.DeviceId}'.");

                identity = RecoverKeyForExistingIdentityLocked(identity);
                _cachedIdentity = identity;

                if (!TryOpenValidatedCngKey(identity.CngKeyName, out cngKey, out var retryReason))
                {
                    throw new CryptographicException($"Unable to open recovered Windows CNG key '{identity.CngKeyName}': {retryReason}");
                }
            }

            using (cngKey!)
            using (var ecdsa = new ECDsaCng(cngKey!))
            {
                return ecdsa.SignData(data, HashAlgorithmName.SHA256, signatureFormat);
            }
        }
    }

    public bool VerifyData(
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> signature,
        DSASignatureFormat signatureFormat = DSASignatureFormat.Rfc3279DerSequence)
    {
        byte[] spkiBytes = GetPublicKeySpki();
        using var publicEcdsa = ECDsa.Create();
        publicEcdsa.ImportSubjectPublicKeyInfo(spkiBytes, out _);
        return publicEcdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, signatureFormat);
    }

    private WindowsDeviceIdentity LoadOrCreateIdentityLocked()
    {
        if (!File.Exists(_storageFilePath))
        {
            return CreateFreshIdentityLocked();
        }

        WindowsDeviceIdentity? stored = null;
        try
        {
            string rawJson = File.ReadAllText(_storageFilePath, Encoding.UTF8);
            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                stored = JsonSerializer.Deserialize<WindowsDeviceIdentity>(rawJson, JsonOptions);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to parse identity metadata at '{_storageFilePath}': {ex.Message}");
            QuarantineCorruptMetadataFile();
            return CreateFreshIdentityLocked();
        }

        if (stored == null || !TryNormalizeUuidV4(stored.DeviceId, out string normalizedDeviceId))
        {
            OrbitLogger.Warn(LogCategory, $"Identity metadata at '{_storageFilePath}' is missing a valid UUIDv4 DeviceId. Quarantining corrupt file.");
            QuarantineCorruptMetadataFile();
            return CreateFreshIdentityLocked();
        }

        // Valid UUID exists: verify the associated Windows CNG keypair.
        string keyError = "CNG key name is empty in persisted metadata";
        if (!string.IsNullOrWhiteSpace(stored.CngKeyName) &&
            TryOpenValidatedCngKey(stored.CngKeyName, out var cngKey, out keyError))
        {
            byte[] actualSpkiBytes;
            using (cngKey!)
            using (var ecdsa = new ECDsaCng(cngKey!))
            {
                actualSpkiBytes = ecdsa.ExportSubjectPublicKeyInfo();
            }

            string actualSpkiBase64 = Convert.ToBase64String(actualSpkiBytes);
            string actualFingerprint = ComputeSha256Hex(actualSpkiBytes);
            string resolvedName = ResolveDeviceName(stored.DeviceName);
            DateTime createdAt = stored.CreatedAtUtc == default ? DateTime.UtcNow : stored.CreatedAtUtc;
            int version = stored.KeyVersion > 0 ? stored.KeyVersion : 1;

            bool needsMetadataReconcile =
                stored.SchemaVersion != CurrentSchemaVersion ||
                !string.Equals(stored.DeviceId, normalizedDeviceId, StringComparison.Ordinal) ||
                !string.Equals(stored.DeviceName, resolvedName, StringComparison.Ordinal) ||
                !string.Equals(stored.KeyAlgorithm, AlgorithmName, StringComparison.Ordinal) ||
                stored.KeyVersion != version ||
                !string.Equals(stored.PublicKeySpkiBase64, actualSpkiBase64, StringComparison.Ordinal) ||
                !string.Equals(stored.FingerprintSha256, actualFingerprint, StringComparison.Ordinal);

            var verifiedIdentity = new WindowsDeviceIdentity
            {
                SchemaVersion = CurrentSchemaVersion,
                DeviceId = normalizedDeviceId,
                DeviceName = resolvedName,
                KeyAlgorithm = AlgorithmName,
                CngKeyName = stored.CngKeyName,
                KeyVersion = version,
                PublicKeySpkiBase64 = actualSpkiBase64,
                FingerprintSha256 = actualFingerprint,
                CreatedAtUtc = createdAt,
                LastKeyRotatedAtUtc = stored.LastKeyRotatedAtUtc
            };

            if (needsMetadataReconcile)
            {
                OrbitLogger.Warn(LogCategory, $"Reconciling drifted public metadata in '{_storageFilePath}' from authoritative CNG key '{stored.CngKeyName}'.");
                PersistIdentityAtomically(verifiedIdentity);
            }
            else
            {
                OrbitLogger.Info(LogCategory, $"Loaded persistent Windows identity '{verifiedIdentity.DeviceId}' (Fingerprint: {verifiedIdentity.FingerprintSha256[..16]}...).");
            }

            return verifiedIdentity;
        }

        // CNG key is missing, unreadable, wrong algorithm, or exportable: preserve the UUID and rotate keypair explicitly.
        OrbitLogger.Warn(
            LogCategory,
            $"Cryptographic key '{stored.CngKeyName}' is unavailable ({keyError}) for existing Windows DeviceId '{normalizedDeviceId}'. Preserving UUID and generating replacement non-exportable CNG keypair.");

        var normalizedExisting = stored with
        {
            DeviceId = normalizedDeviceId,
            DeviceName = ResolveDeviceName(stored.DeviceName),
            CreatedAtUtc = stored.CreatedAtUtc == default ? DateTime.UtcNow : stored.CreatedAtUtc
        };

        return RecoverKeyForExistingIdentityLocked(normalizedExisting);
    }

    private WindowsDeviceIdentity CreateFreshIdentityLocked()
    {
        string deviceId = GenerateUuidV4();
        int keyVersion = 1;
        string cngKeyName = BuildCngKeyName(deviceId, keyVersion);

        byte[] spkiBytes = CreateNonExportableCngKeyAndExportSpki(cngKeyName);
        string spkiBase64 = Convert.ToBase64String(spkiBytes);
        string fingerprint = ComputeSha256Hex(spkiBytes);

        var identity = new WindowsDeviceIdentity
        {
            SchemaVersion = CurrentSchemaVersion,
            DeviceId = deviceId,
            DeviceName = ResolveDeviceName(null),
            KeyAlgorithm = AlgorithmName,
            CngKeyName = cngKeyName,
            KeyVersion = keyVersion,
            PublicKeySpkiBase64 = spkiBase64,
            FingerprintSha256 = fingerprint,
            CreatedAtUtc = DateTime.UtcNow,
            LastKeyRotatedAtUtc = null
        };

        PersistIdentityAtomically(identity);
        OrbitLogger.Info(LogCategory, $"Created new persistent Windows identity '{identity.DeviceId}' (CNG Key: '{cngKeyName}', Fingerprint: {fingerprint[..16]}...).");
        return identity;
    }

    private WindowsDeviceIdentity RecoverKeyForExistingIdentityLocked(WindowsDeviceIdentity existing)
    {
        // Best-effort cleanup if old CNG container exists in an invalid/exportable state
        if (!string.IsNullOrWhiteSpace(existing.CngKeyName))
        {
            TryDeleteCngKeyBestEffort(existing.CngKeyName);
        }

        int nextVersion = Math.Max(1, existing.KeyVersion) + 1;
        string newCngKeyName = BuildCngKeyName(existing.DeviceId, nextVersion);

        byte[] spkiBytes = CreateNonExportableCngKeyAndExportSpki(newCngKeyName);
        string spkiBase64 = Convert.ToBase64String(spkiBytes);
        string fingerprint = ComputeSha256Hex(spkiBytes);

        var recovered = new WindowsDeviceIdentity
        {
            SchemaVersion = CurrentSchemaVersion,
            DeviceId = existing.DeviceId,
            DeviceName = ResolveDeviceName(existing.DeviceName),
            KeyAlgorithm = AlgorithmName,
            CngKeyName = newCngKeyName,
            KeyVersion = nextVersion,
            PublicKeySpkiBase64 = spkiBase64,
            FingerprintSha256 = fingerprint,
            CreatedAtUtc = existing.CreatedAtUtc == default ? DateTime.UtcNow : existing.CreatedAtUtc,
            LastKeyRotatedAtUtc = DateTime.UtcNow
        };

        PersistIdentityAtomically(recovered);
        OrbitLogger.Info(LogCategory, $"Recovered CNG keypair (v{nextVersion}) for existing Windows identity '{recovered.DeviceId}' (New Fingerprint: {fingerprint[..16]}...).");
        return recovered;
    }

    private string BuildCngKeyName(string deviceId, int keyVersion)
    {
        string compactId = deviceId.Replace("-", string.Empty, StringComparison.Ordinal);
        return $"{_cngKeyNamePrefix}_{compactId}_v{keyVersion}";
    }

    private static byte[] CreateNonExportableCngKeyAndExportSpki(string cngKeyName)
    {
        if (CngKey.Exists(cngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
        {
            TryDeleteCngKeyBestEffort(cngKeyName);
        }

        var creationParameters = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.None,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        };

        using var cngKey = CngKey.Create(CngAlgorithm.ECDsaP256, cngKeyName, creationParameters);
        using var ecdsa = new ECDsaCng(cngKey);
        return ecdsa.ExportSubjectPublicKeyInfo();
    }

    private static bool TryOpenValidatedCngKey(string cngKeyName, out CngKey? cngKey, out string errorReason)
    {
        cngKey = null;

        try
        {
            if (!CngKey.Exists(cngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
            {
                errorReason = "Key container does not exist in Microsoft Software Key Storage Provider";
                return false;
            }

            var opened = CngKey.Open(cngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
            if (opened.Algorithm != CngAlgorithm.ECDsaP256)
            {
                string actualAlg = opened.Algorithm.Algorithm;
                opened.Dispose();
                errorReason = $"Unexpected CNG key algorithm '{actualAlg}' (expected ECDsaP256)";
                return false;
            }

            const CngExportPolicies forbiddenPolicies = CngExportPolicies.AllowExport |
                                                        CngExportPolicies.AllowPlaintextExport |
                                                        CngExportPolicies.AllowArchiving |
                                                        CngExportPolicies.AllowPlaintextArchiving;

            if ((opened.ExportPolicy & forbiddenPolicies) != 0)
            {
                var policy = opened.ExportPolicy;
                opened.Dispose();
                errorReason = $"CNG key has exportable policy '{policy}' (expected None)";
                return false;
            }

            cngKey = opened;
            errorReason = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            cngKey?.Dispose();
            cngKey = null;
            errorReason = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static void TryDeleteCngKeyBestEffort(string cngKeyName)
    {
        try
        {
            if (CngKey.Exists(cngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
            {
                using var existing = CngKey.Open(cngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                existing.Delete();
            }
        }
        catch
        {
            // Ignore cleanup errors for inaccessible or already-deleted containers
        }
    }

    private void PersistIdentityAtomically(WindowsDeviceIdentity identity)
    {
        string? directory = Path.GetDirectoryName(_storageFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_storageFilePath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(identity, JsonOptions);
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(json);

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _storageFilePath, overwrite: true);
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

    private void QuarantineCorruptMetadataFile()
    {
        try
        {
            if (File.Exists(_storageFilePath))
            {
                string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
                string suffix = Guid.NewGuid().ToString("N")[..8];
                string corruptPath = $"{_storageFilePath}.corrupt_{timestamp}_{suffix}";
                File.Move(_storageFilePath, corruptPath);
                OrbitLogger.Warn(LogCategory, $"Preserved corrupt identity metadata at '{corruptPath}'.");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Could not quarantine corrupt identity file '{_storageFilePath}': {ex.Message}");
        }
    }

    private static string GenerateUuidV4()
    {
        Span<byte> randomBytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(randomBytes);

        // RFC 9562 Section 5.4 (UUIDv4): set version (bits 48..51 = 0b0100) and variant (bits 64..65 = 0b10)
        // In big-endian UUID octet order, byte 6 holds version high nibble and byte 8 holds variant top 2 bits.
        randomBytes[6] = (byte)((randomBytes[6] & 0x0F) | 0x40);
        randomBytes[8] = (byte)((randomBytes[8] & 0x3F) | 0x80);

        var guid = new Guid(randomBytes, bigEndian: true);
        return guid.ToString("D").ToLowerInvariant();
    }

    private static bool TryNormalizeUuidV4(string? candidate, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (!Guid.TryParseExact(candidate.Trim(), "D", out var guid) || guid == Guid.Empty)
        {
            return false;
        }

        Span<byte> bigEndianBytes = stackalloc byte[16];
        guid.TryWriteBytes(bigEndianBytes, bigEndian: true, out _);

        int version = (bigEndianBytes[6] >> 4) & 0x0F;
        int variant = (bigEndianBytes[8] >> 6) & 0x03;

        if (version != 4 || variant != 0b10)
        {
            return false;
        }

        normalized = guid.ToString("D").ToLowerInvariant();
        return true;
    }

    private static string ResolveDeviceName(string? persistedName)
    {
        if (!string.IsNullOrWhiteSpace(persistedName))
        {
            return persistedName.Trim();
        }

        string machineName = Environment.MachineName;
        return !string.IsNullOrWhiteSpace(machineName) ? machineName.Trim() : "ORBIT-Windows";
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }
}
