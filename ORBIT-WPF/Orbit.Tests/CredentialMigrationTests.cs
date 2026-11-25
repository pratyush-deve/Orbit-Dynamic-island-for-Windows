using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Models;
using Orbit.Services.Mobile;
using Xunit;

namespace Orbit.Tests;

public sealed class CredentialMigrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storagePath;
    private readonly string _backupPath;

    public CredentialMigrationTests()
    {
        string uniqueId = Guid.NewGuid().ToString("N")[..12];
        _tempDir = Path.Combine(Path.GetTempPath(), $"OrbitCredentialTests_{uniqueId}");
        Directory.CreateDirectory(_tempDir);
        _storagePath = Path.Combine(_tempDir, "paired_devices.json");
        _backupPath = _storagePath + ".bak";
    }

    private sealed class FakeCredentialProtector : ICredentialProtectionService
    {
        private const string Prefix = "dpapi:v1:";
        private const byte XorMask = 0x5A;

        public bool FailOnProtect { get; set; }
        public HashSet<string> UndecryptableCiphertexts { get; } = new(StringComparer.Ordinal);
        public int ProtectCallCount { get; private set; }

        public string Protect(string plaintext)
        {
            ProtectCallCount++;
            if (FailOnProtect)
            {
                throw new CryptographicException("Simulated DPAPI Protect failure.");
            }

            byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= XorMask;
            }

            return Prefix + Convert.ToBase64String(bytes);
        }

        public bool TryUnprotect(string protectedOrPlain, out string? plaintext, out bool wasPlaintext)
        {
            plaintext = null;
            wasPlaintext = false;

            if (string.IsNullOrWhiteSpace(protectedOrPlain))
            {
                return false;
            }

            if (protectedOrPlain.StartsWith("dpapi:", StringComparison.OrdinalIgnoreCase))
            {
                if (!protectedOrPlain.StartsWith(Prefix, StringComparison.Ordinal) ||
                    UndecryptableCiphertexts.Contains(protectedOrPlain))
                {
                    return false;
                }

                try
                {
                    byte[] bytes = Convert.FromBase64String(protectedOrPlain[Prefix.Length..]);
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        bytes[i] ^= XorMask;
                    }

                    plaintext = Encoding.UTF8.GetString(bytes);
                    wasPlaintext = false;
                    return !string.IsNullOrWhiteSpace(plaintext);
                }
                catch
                {
                    return false;
                }
            }

            plaintext = protectedOrPlain;
            wasPlaintext = true;
            return true;
        }
    }

    private string WriteLegacyPlaintextFile(params (string DeviceId, string DeviceName, string AuthToken)[] devices)
    {
        var payload = devices.Select(d => new
        {
            DeviceId = d.DeviceId,
            DeviceName = d.DeviceName,
            DeviceModel = "CPH2519",
            Manufacturer = "OPPO",
            OsVersion = "Android 15",
            AppVersion = "ORBIT Mobile v2.0",
            IsOnline = false,
            LastConnected = new DateTime(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc),
            LastKnownStatus = "Offline",
            IpAddress = "192.168.1.42",
            ReceiverPort = 8768,
            AuthToken = d.AuthToken
        }).ToList();

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_storagePath, json, Encoding.UTF8);
        return json;
    }

    [Fact]
    public void RealDpapiService_RoundTripsToken_ValidatesVersionPrefix_AndRejectsInvalidInputs()
    {
        var dpapi = new DpapiCredentialProtectionService();
        const string secretToken = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

        string protectedValue = dpapi.Protect(secretToken);
        Assert.StartsWith(DpapiCredentialProtectionService.VersionPrefix, protectedValue, StringComparison.Ordinal);
        Assert.DoesNotContain(secretToken, protectedValue, StringComparison.OrdinalIgnoreCase);

        Assert.True(dpapi.TryUnprotect(protectedValue, out string? decrypted, out bool wasPlaintext));
        Assert.False(wasPlaintext);
        Assert.Equal(secretToken, decrypted);

        // Legacy plaintext recognition
        Assert.True(dpapi.TryUnprotect("legacy-plaintext-token", out string? legacyOut, out bool legacyWasPlain));
        Assert.True(legacyWasPlain);
        Assert.Equal("legacy-plaintext-token", legacyOut);

        // Unsupported version prefix must fail closed and NEVER return ciphertext as plaintext
        Assert.False(dpapi.TryUnprotect("dpapi:v2:AAAA", out string? badVerOut, out bool badVerPlain));
        Assert.Null(badVerOut);
        Assert.False(badVerPlain);

        // Invalid Base64 must fail closed
        Assert.False(dpapi.TryUnprotect("dpapi:v1:%%%not-valid-base64%%%", out string? badB64Out, out bool badB64Plain));
        Assert.Null(badB64Out);
        Assert.False(badB64Plain);

        // Tampered DPAPI ciphertext must fail closed
        byte[] validCipher = Convert.FromBase64String(protectedValue[DpapiCredentialProtectionService.VersionPrefix.Length..]);
        validCipher[^1] ^= 0xFF;
        string tampered = DpapiCredentialProtectionService.VersionPrefix + Convert.ToBase64String(validCipher);
        Assert.False(dpapi.TryUnprotect(tampered, out string? tamperedOut, out bool tamperedPlain));
        Assert.Null(tamperedOut);
        Assert.False(tamperedPlain);
    }

    [Fact]
    public void Scenario_1_2_4_5_12_13_PlaintextLegacyToken_MigratesToRealWindowsDpapi_CreatesBackup_ScrubsPlaintext_AndReloadsIdentically()
    {
        const string originalToken = "8f4e2c1a9b7d6e5f4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c9d8e7f6a5b4c3d2e1f";
        string originalJson = WriteLegacyPlaintextFile(("phone-real-1", "Pratyush Phone", originalToken));

        var dpapi = new DpapiCredentialProtectionService();

        // Trigger migration on load
        var repo1 = new PairedDeviceRepository(_storagePath, dpapi);

        // Scenario 2: Backup created with exact pre-migration content
        Assert.True(File.Exists(_backupPath));
        Assert.Equal(originalJson, File.ReadAllText(_backupPath, Encoding.UTF8));

        // Scenario 4 & 12: Loaded token is identical to original (no replacement token generated)
        var loadedDev1 = repo1.GetDevice("phone-real-1");
        Assert.NotNull(loadedDev1);
        Assert.Equal(originalToken, loadedDev1!.AuthToken);
        Assert.Equal("OPPO", loadedDev1.Manufacturer);
        Assert.Equal(8768, loadedDev1.ReceiverPort);

        // Scenario 1 & 5: Disk JSON contains dpapi:v1: ciphertext and zero occurrences of plaintext token or AuthToken property
        string migratedJson = File.ReadAllText(_storagePath, Encoding.UTF8);
        Assert.DoesNotContain(originalToken, migratedJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"AuthToken\"", migratedJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"ProtectedAuthToken\": \"dpapi:v1:", migratedJson, StringComparison.Ordinal);

        // Scenario 13: A fresh repository instance loads and decrypts the migrated DPAPI credentials
        var repo2 = new PairedDeviceRepository(_storagePath, dpapi);
        var loadedDev2 = repo2.GetDevice("phone-real-1");
        Assert.NotNull(loadedDev2);
        Assert.Equal(originalToken, loadedDev2!.AuthToken);
        Assert.Equal("Pratyush Phone", loadedDev2.DeviceName);
    }

    [Fact]
    public void Scenario_3_ExistingBackup_IsNeverOverwritten()
    {
        const string sentinelBackupContent = "[{\"sentinel\":\"preserve-existing-backup\"}]";
        File.WriteAllText(_backupPath, sentinelBackupContent, Encoding.UTF8);

        WriteLegacyPlaintextFile(("dev-bak-test", "Pixel 9", "plaintext-token-keep-bak"));

        var protector = new FakeCredentialProtector();
        _ = new PairedDeviceRepository(_storagePath, protector);

        // Existing .bak must remain untouched
        Assert.Equal(sentinelBackupContent, File.ReadAllText(_backupPath, Encoding.UTF8));
    }

    [Fact]
    public void Scenario_6_AlreadyProtectedTokens_RemainProtectedOnSubsequentLoads_WithoutRedundantMigration()
    {
        WriteLegacyPlaintextFile(("dev-already-1", "Galaxy S25", "tok-initial-999"));
        var protector = new FakeCredentialProtector();

        // First load migrates
        _ = new PairedDeviceRepository(_storagePath, protector);
        int protectCallsAfterMigration = protector.ProtectCallCount;
        Assert.Equal(1, protectCallsAfterMigration);
        string migratedDiskSnapshot = File.ReadAllText(_storagePath, Encoding.UTF8);

        // Second load sees ProtectedAuthToken -> zero Protect() calls and zero disk rewrites
        var secondRepo = new PairedDeviceRepository(_storagePath, protector);
        Assert.Equal(protectCallsAfterMigration, protector.ProtectCallCount);
        Assert.Equal(migratedDiskSnapshot, File.ReadAllText(_storagePath, Encoding.UTF8));
        Assert.Equal("tok-initial-999", secondRepo.GetDevice("dev-already-1")?.AuthToken);
    }

    [Fact]
    public void Scenario_7_MultiplePairedDevices_MigrateSuccessfully()
    {
        WriteLegacyPlaintextFile(
            ("dev-m1", "Phone One", "token-alpha-111"),
            ("dev-m2", "Phone Two", "token-beta-222"),
            ("dev-m3", "Tablet Three", "token-gamma-333"));

        var dpapi = new DpapiCredentialProtectionService();
        _ = new PairedDeviceRepository(_storagePath, dpapi);

        string migratedJson = File.ReadAllText(_storagePath, Encoding.UTF8);
        Assert.DoesNotContain("token-alpha-111", migratedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("token-beta-222", migratedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("token-gamma-333", migratedJson, StringComparison.Ordinal);

        var reloaded = new PairedDeviceRepository(_storagePath, dpapi);
        Assert.Equal(3, reloaded.GetPairedDevices().Count);
        Assert.Equal("token-alpha-111", reloaded.GetDevice("dev-m1")?.AuthToken);
        Assert.Equal("token-beta-222", reloaded.GetDevice("dev-m2")?.AuthToken);
        Assert.Equal("token-gamma-333", reloaded.GetDevice("dev-m3")?.AuthToken);
    }

    [Fact]
    public void Scenario_8_OneUndecryptableToken_DoesNotDestroyOtherRecords_AndPreservesOriginalCiphertextAcrossSaves()
    {
        var protector = new FakeCredentialProtector();
        string validProtectedA = protector.Protect("valid-secret-a");
        const string foreignUndecryptableB = "dpapi:v1:ForeignUserBlobThatCannotDecrypt==";
        protector.UndecryptableCiphertexts.Add(foreignUndecryptableB);

        var mixedRecords = new object[]
        {
            new
            {
                SchemaVersion = 2,
                DeviceId = "dev-good",
                DeviceName = "Good Phone",
                DeviceModel = "Pixel",
                OsVersion = "Android 15",
                AppVersion = "ORBIT Mobile",
                IsOnline = false,
                LastConnected = DateTime.UtcNow,
                LastKnownStatus = "Offline",
                ReceiverPort = 8768,
                ProtectedAuthToken = validProtectedA
            },
            new
            {
                SchemaVersion = 2,
                DeviceId = "dev-foreign",
                DeviceName = "Foreign Profile Phone",
                DeviceModel = "Galaxy",
                OsVersion = "Android 15",
                AppVersion = "ORBIT Mobile",
                IsOnline = false,
                LastConnected = DateTime.UtcNow,
                LastKnownStatus = "Offline",
                ReceiverPort = 8768,
                ProtectedAuthToken = foreignUndecryptableB
            },
            new
            {
                DeviceId = "dev-legacy",
                DeviceName = "Legacy Phone",
                DeviceModel = "OnePlus",
                OsVersion = "Android 14",
                AppVersion = "ORBIT Mobile",
                IsOnline = false,
                LastConnected = DateTime.UtcNow,
                LastKnownStatus = "Offline",
                ReceiverPort = 8768,
                AuthToken = "legacy-plain-c"
            }
        };

        File.WriteAllText(_storagePath, JsonSerializer.Serialize(mixedRecords, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

        var repo = new PairedDeviceRepository(_storagePath, protector);
        Assert.Equal(3, repo.GetPairedDevices().Count);
        Assert.Equal("valid-secret-a", repo.GetDevice("dev-good")?.AuthToken);
        Assert.Equal("legacy-plain-c", repo.GetDevice("dev-legacy")?.AuthToken);

        // Undecryptable device still appears in repository, and ciphertext is NOT exposed as AuthToken
        var foreignDev = repo.GetDevice("dev-foreign");
        Assert.NotNull(foreignDev);
        Assert.Null(foreignDev!.AuthToken);

        // Trigger an ordinary status update to ensure PersistToDisk() also preserves the undecryptable ciphertext
        repo.UpdateDeviceStatus("dev-good", true, "Online");

        string diskJson = File.ReadAllText(_storagePath, Encoding.UTF8);
        Assert.Contains(foreignUndecryptableB, diskJson, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy-plain-c", diskJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Scenario_9_SimulatedDpapiFailure_LeavesOriginalJsonIntact_AndPreservesInMemoryCredentials()
    {
        string originalJson = WriteLegacyPlaintextFile(("dev-fail-dpapi", "OPPO Find", "original-token-intact"));

        var failingProtector = new FakeCredentialProtector { FailOnProtect = true };
        var repo = new PairedDeviceRepository(_storagePath, failingProtector);

        // Original JSON on disk MUST be byte-for-byte untouched
        Assert.Equal(originalJson, File.ReadAllText(_storagePath, Encoding.UTF8));

        // In-memory device and its valid plaintext token remain usable for the active session
        var dev = repo.GetDevice("dev-fail-dpapi");
        Assert.NotNull(dev);
        Assert.Equal("original-token-intact", dev!.AuthToken);

        // Even if a subsequent status update fails DPAPI protection, original JSON remains intact
        repo.UpdateDeviceStatus("dev-fail-dpapi", true, "Online");
        Assert.Equal(originalJson, File.ReadAllText(_storagePath, Encoding.UTF8));
    }

    [Fact]
    public void Scenario_10_SimulatedTempFileWriteFailure_LeavesOriginalJsonIntact_AndCleansUpTempFiles()
    {
        string originalJson = WriteLegacyPlaintextFile(("dev-io-fail", "Xiaomi 14", "token-survives-io-crash"));
        var protector = new FakeCredentialProtector();

        var repo = new PairedDeviceRepository(
            _storagePath,
            protector,
            beforeTempFileFlushHook: _ => throw new IOException("Simulated disk write failure before flush."));

        // Original paired_devices.json is completely intact
        Assert.Equal(originalJson, File.ReadAllText(_storagePath, Encoding.UTF8));

        // Backup was created before write attempt
        Assert.True(File.Exists(_backupPath));
        Assert.Equal(originalJson, File.ReadAllText(_backupPath, Encoding.UTF8));

        // No leftover .tmp files remain in directory
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        // In-memory credentials remain intact
        Assert.Equal("token-survives-io-crash", repo.GetDevice("dev-io-fail")?.AuthToken);
    }

    [Fact]
    public void Scenario_11_CorruptJson_IsQuarantined_AndSubsequentStatusUpdatesDoNotDestroyOriginalFile()
    {
        const string corruptPayload = "[ { \"DeviceId\": \"broken-json\", \"AuthToken\": ";
        File.WriteAllText(_storagePath, corruptPayload, Encoding.UTF8);

        var protector = new FakeCredentialProtector();
        var repo = new PairedDeviceRepository(_storagePath, protector);

        Assert.Empty(repo.GetPairedDevices());

        // 1. Quarantine copy created
        var quarantineFiles = Directory.GetFiles(_tempDir, "paired_devices.json.corrupt_*");
        Assert.Single(quarantineFiles);
        Assert.Equal(corruptPayload, File.ReadAllText(quarantineFiles[0], Encoding.UTF8));

        // 2. Original file NOT overwritten with empty list "[]"
        Assert.Equal(corruptPayload, File.ReadAllText(_storagePath, Encoding.UTF8));

        // 3. Subsequent SaveDevice / UpdateDeviceStatus calls are blocked from destroying original data
        repo.SaveDevice(new MobileDevice
        {
            DeviceId = "new-transient",
            DeviceName = "Should Not Overwrite Disk",
            AuthToken = "tok-123"
        });
        repo.UpdateDeviceStatus("new-transient", true, "Online");

        Assert.Equal(corruptPayload, File.ReadAllText(_storagePath, Encoding.UTF8));
    }

    [Fact]
    public void DependencyInjection_ActivatesParameterlessConstructor_WithoutContainerChanges()
    {
        // ValidateOnBuild verifies Microsoft.Extensions.DependencyInjection resolves PairedDeviceRepository's
        // parameterless constructor unambiguously without instantiating it against the real user profile.
        var services = new ServiceCollection();
        services.AddSingleton<IPairedDeviceRepository, PairedDeviceRepository>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        Assert.NotNull(provider);
    }

    public void Dispose()
    {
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
