using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orbit.Services.Mobile;
using Xunit;

namespace Orbit.Tests;

public sealed class WindowsDeviceIdentityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _identityFilePath;
    private readonly string _testKeyPrefix;
    private readonly HashSet<string> _createdKeyNames = new(StringComparer.Ordinal);

    public WindowsDeviceIdentityTests()
    {
        string uniqueId = Guid.NewGuid().ToString("N")[..12];
        _tempDir = Path.Combine(Path.GetTempPath(), $"OrbitIdentityTests_{uniqueId}");
        _identityFilePath = Path.Combine(_tempDir, "device_identity.json");
        _testKeyPrefix = $"ORBIT_UnitTest_P256_{uniqueId}";
    }

    private WindowsDeviceIdentityService CreateService()
    {
        return new WindowsDeviceIdentityService(_identityFilePath, _testKeyPrefix);
    }

    private void TrackKeyForCleanup(string? cngKeyName)
    {
        if (!string.IsNullOrWhiteSpace(cngKeyName))
        {
            _createdKeyNames.Add(cngKeyName);
        }
    }

    [Fact]
    public void Constructor_UsesLazyInitialization_DoesNotTouchDiskUntilRequested()
    {
        var service = CreateService();

        Assert.False(Directory.Exists(_tempDir));
        Assert.False(File.Exists(_identityFilePath));

        var identity = service.GetIdentity();
        TrackKeyForCleanup(identity.CngKeyName);

        Assert.True(File.Exists(_identityFilePath));
    }

    [Fact]
    public void FirstTimeCreation_GeneratesValidUuidV4_SpkiPublicKey_AndDeterministicSha256Fingerprint()
    {
        var service = CreateService();
        var identity = service.GetIdentity();
        TrackKeyForCleanup(identity.CngKeyName);

        Assert.Equal(WindowsDeviceIdentityService.CurrentSchemaVersion, identity.SchemaVersion);
        Assert.Equal(WindowsDeviceIdentityService.AlgorithmName, identity.KeyAlgorithm);
        Assert.Equal(1, identity.KeyVersion);
        Assert.Null(identity.LastKeyRotatedAtUtc);
        Assert.False(string.IsNullOrWhiteSpace(identity.DeviceName));
        Assert.StartsWith(_testKeyPrefix, identity.CngKeyName, StringComparison.Ordinal);

        // Verify strict RFC 9562 UUIDv4 format and version/variant bits
        Assert.True(Guid.TryParseExact(identity.DeviceId, "D", out var parsedGuid));
        Assert.Equal(identity.DeviceId, identity.DeviceId.ToLowerInvariant());
        Span<byte> uuidBytes = stackalloc byte[16];
        parsedGuid.TryWriteBytes(uuidBytes, bigEndian: true, out _);
        Assert.Equal(4, (uuidBytes[6] >> 4) & 0x0F);
        Assert.Equal(0b10, (uuidBytes[8] >> 6) & 0x03);

        // Verify SPKI public key imports cleanly as NIST P-256 ECDSA
        byte[] spkiBytes = service.GetPublicKeySpki();
        Assert.Equal(Convert.FromBase64String(identity.PublicKeySpkiBase64), spkiBytes);

        using var importedEcdsa = ECDsa.Create();
        importedEcdsa.ImportSubjectPublicKeyInfo(spkiBytes, out int bytesRead);
        Assert.Equal(spkiBytes.Length, bytesRead);
        Assert.Equal(256, importedEcdsa.KeySize);

        // Verify deterministic SHA-256 fingerprint matches SPKI DER bytes
        string expectedFingerprint = Convert.ToHexStringLower(SHA256.HashData(spkiBytes));
        Assert.Equal(64, identity.FingerprintSha256.Length);
        Assert.Equal(expectedFingerprint, identity.FingerprintSha256);

        // Ensure JSON on disk contains zero private key material
        string persistedJson = File.ReadAllText(_identityFilePath, Encoding.UTF8);
        Assert.DoesNotContain("privateKey", persistedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pkcs8", persistedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"d\":", persistedJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Persistence_AcrossServiceInstances_PreservesUuid_Key_PublicKey_AndFingerprint()
    {
        var firstService = CreateService();
        var firstIdentity = firstService.GetIdentity();
        TrackKeyForCleanup(firstIdentity.CngKeyName);

        byte[] challenge = Encoding.UTF8.GetBytes("orbit-persistence-challenge-payload");
        byte[] signatureFromFirst = firstService.SignData(challenge);

        // Instantiate a brand-new service instance pointing to the same storage
        var secondService = CreateService();
        var secondIdentity = secondService.GetIdentity();
        TrackKeyForCleanup(secondIdentity.CngKeyName);

        Assert.Equal(firstIdentity.DeviceId, secondIdentity.DeviceId);
        Assert.Equal(firstIdentity.CngKeyName, secondIdentity.CngKeyName);
        Assert.Equal(firstIdentity.KeyVersion, secondIdentity.KeyVersion);
        Assert.Equal(firstIdentity.PublicKeySpkiBase64, secondIdentity.PublicKeySpkiBase64);
        Assert.Equal(firstIdentity.FingerprintSha256, secondIdentity.FingerprintSha256);

        // Second instance verifies signature created by first instance, and vice versa
        Assert.True(secondService.VerifyData(challenge, signatureFromFirst));

        byte[] signatureFromSecond = secondService.SignData(challenge);
        Assert.True(firstService.VerifyData(challenge, signatureFromSecond));
    }

    [Fact]
    public void SignatureGenerationAndVerification_IndependentSpkiImport_VerifiesDerAndP1363AndRejectsTampering()
    {
        var service = CreateService();
        var identity = service.GetIdentity();
        TrackKeyForCleanup(identity.CngKeyName);

        byte[] payload = Encoding.UTF8.GetBytes("ORBIT_CHALLENGE|v1|nonce=9f8e7d6c5b4a3210|ts=1795572000");

        // 1. Default RFC 3279 ASN.1 DER signature (Android SHA256withECDSA standard)
        byte[] derSignature = service.SignData(payload, DSASignatureFormat.Rfc3279DerSequence);
        Assert.NotEmpty(derSignature);

        // Import SPKI into a completely independent ECDsa instance with zero CNG container access
        byte[] exportedSpki = Convert.FromBase64String(identity.PublicKeySpkiBase64);
        using var independentVerifier = ECDsa.Create();
        independentVerifier.ImportSubjectPublicKeyInfo(exportedSpki, out _);

        Assert.True(independentVerifier.VerifyData(payload, derSignature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.True(service.VerifyData(payload, derSignature, DSASignatureFormat.Rfc3279DerSequence));

        // 2. IEEE P1363 fixed-width signature format
        byte[] p1363Signature = service.SignData(payload, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.Equal(64, p1363Signature.Length);
        Assert.True(independentVerifier.VerifyData(payload, p1363Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // 3. Tampered payload must fail verification
        byte[] tamperedPayload = Encoding.UTF8.GetBytes("ORBIT_CHALLENGE|v1|nonce=9f8e7d6c5b4a3210|ts=1795572001");
        Assert.False(independentVerifier.VerifyData(tamperedPayload, derSignature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.False(service.VerifyData(tamperedPayload, derSignature, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public void PrivateKey_IsStrictlyNonExportable_InWindowsCng()
    {
        var service = CreateService();
        var identity = service.GetIdentity();
        TrackKeyForCleanup(identity.CngKeyName);

        Assert.True(CngKey.Exists(identity.CngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider));

        using var cngKey = CngKey.Open(identity.CngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        Assert.Equal(CngAlgorithm.ECDsaP256, cngKey.Algorithm);
        Assert.Equal(CngExportPolicies.None, cngKey.ExportPolicy);

        using var ecdsa = new ECDsaCng(cngKey);

        // Exporting private parameters or PKCS#8 private key must be blocked by Windows CNG KSP
        Assert.ThrowsAny<CryptographicException>(() => ecdsa.ExportParameters(includePrivateParameters: true));
        Assert.ThrowsAny<CryptographicException>(() => ecdsa.ExportPkcs8PrivateKey());

        // Public parameters export remains permitted
        var publicParams = ecdsa.ExportParameters(includePrivateParameters: false);
        Assert.NotNull(publicParams.Q.X);
        Assert.NotNull(publicParams.Q.Y);
        Assert.Null(publicParams.D);
    }

    [Fact]
    public void CorruptMetadata_QuarantinesOriginalFile_AndCreatesValidReplacementIdentity()
    {
        Directory.CreateDirectory(_tempDir);
        const string malformedContent = "{ \"schemaVersion\": 1, \"deviceId\": \"not-valid-json";
        File.WriteAllText(_identityFilePath, malformedContent, Encoding.UTF8);

        var service = CreateService();
        var recoveredIdentity = service.GetIdentity();
        TrackKeyForCleanup(recoveredIdentity.CngKeyName);

        Assert.True(Guid.TryParseExact(recoveredIdentity.DeviceId, "D", out _));
        Assert.True(File.Exists(_identityFilePath));

        // Verify corrupt file was quarantined rather than silently lost
        var quarantinedFiles = Directory.GetFiles(_tempDir, "device_identity.json.corrupt_*");
        Assert.Single(quarantinedFiles);
        Assert.Equal(malformedContent, File.ReadAllText(quarantinedFiles[0], Encoding.UTF8));
    }

    [Fact]
    public void MissingCngKey_OnReload_PreservesOriginalUuid_AndRotatesKeyExplicitly()
    {
        var initialService = CreateService();
        var initialIdentity = initialService.GetIdentity();
        TrackKeyForCleanup(initialIdentity.CngKeyName);

        // Simulate OS CNG key loss by deleting the underlying CNG container while keeping device_identity.json
        using (var existingKey = CngKey.Open(initialIdentity.CngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
        {
            existingKey.Delete();
        }
        Assert.False(CngKey.Exists(initialIdentity.CngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider));

        // Reload identity in a new service instance
        var reloadedService = CreateService();
        var rotatedIdentity = reloadedService.GetIdentity();
        TrackKeyForCleanup(rotatedIdentity.CngKeyName);

        // UUID MUST be preserved!
        Assert.Equal(initialIdentity.DeviceId, rotatedIdentity.DeviceId);
        Assert.Equal(initialIdentity.CreatedAtUtc, rotatedIdentity.CreatedAtUtc);

        // Key version increments and new non-exportable CNG key is operational
        Assert.Equal(2, rotatedIdentity.KeyVersion);
        Assert.NotNull(rotatedIdentity.LastKeyRotatedAtUtc);
        Assert.NotEqual(initialIdentity.CngKeyName, rotatedIdentity.CngKeyName);
        Assert.NotEqual(initialIdentity.PublicKeySpkiBase64, rotatedIdentity.PublicKeySpkiBase64);
        Assert.NotEqual(initialIdentity.FingerprintSha256, rotatedIdentity.FingerprintSha256);

        byte[] testData = Encoding.UTF8.GetBytes("verify-rotated-key-signing");
        byte[] sig = reloadedService.SignData(testData);
        Assert.True(reloadedService.VerifyData(testData, sig));
    }

    [Fact]
    public void MissingCngKey_DuringRuntimeSignData_PreservesOriginalUuid_AndRecoversSigning()
    {
        var service = CreateService();
        var initialIdentity = service.GetIdentity();
        TrackKeyForCleanup(initialIdentity.CngKeyName);

        // Delete CNG key while service already has cached identity in memory
        using (var existingKey = CngKey.Open(initialIdentity.CngKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
        {
            existingKey.Delete();
        }

        byte[] data = Encoding.UTF8.GetBytes("runtime-recovery-sign-test");
        byte[] signature = service.SignData(data);

        var updatedIdentity = service.GetIdentity();
        TrackKeyForCleanup(updatedIdentity.CngKeyName);

        Assert.Equal(initialIdentity.DeviceId, updatedIdentity.DeviceId);
        Assert.Equal(2, updatedIdentity.KeyVersion);
        Assert.True(service.VerifyData(data, signature));
    }

    [Fact]
    public void DriftedMetadataFingerprint_WithIntactCngKey_ReconcilesFromAuthoritativeKeyWithoutChangingUuidOrKey()
    {
        var service = CreateService();
        var original = service.GetIdentity();
        TrackKeyForCleanup(original.CngKeyName);

        // Corrupt only the public fingerprint in JSON while keeping UUID and CNG key intact
        var tampered = original with { FingerprintSha256 = new string('0', 64) };
        File.WriteAllText(_identityFilePath, JsonSerializer.Serialize(tampered), Encoding.UTF8);

        var reloadedService = CreateService();
        var reconciled = reloadedService.GetIdentity();
        TrackKeyForCleanup(reconciled.CngKeyName);

        Assert.Equal(original.DeviceId, reconciled.DeviceId);
        Assert.Equal(original.CngKeyName, reconciled.CngKeyName);
        Assert.Equal(original.KeyVersion, reconciled.KeyVersion);
        Assert.Equal(original.PublicKeySpkiBase64, reconciled.PublicKeySpkiBase64);
        Assert.Equal(original.FingerprintSha256, reconciled.FingerprintSha256);
    }

    public void Dispose()
    {
        foreach (string keyName in _createdKeyNames)
        {
            try
            {
                if (CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider))
                {
                    using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
                    key.Delete();
                }
            }
            catch { }
        }

        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
