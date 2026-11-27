using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Models;
using Orbit.Services.Mobile;
using Orbit.Services.Mobile.Firebase;
using Xunit;

namespace Orbit.Tests;

public class RemoteFileTransferTests
{
    private const string SharedSecretBase64 = "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY="; // 32 bytes

    [Fact]
    public void FileTransferCrypto_DeriveKeys_IsDomainSeparatedFromClipboard()
    {
        var (fileEnc, fileMac) = FileTransferCrypto.DeriveKeys(SharedSecretBase64);
        var (clipEnc, clipMac) = ClipboardCrypto.DeriveKeys(SharedSecretBase64);

        Assert.NotEqual(fileEnc, clipEnc);
        Assert.NotEqual(fileMac, clipMac);
        Assert.NotEqual(fileEnc, fileMac);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(600 * 1024)] // Multi-chunk (> 512 KB)
    public void FileTransferCrypto_EncryptDecrypt_RoundTripSucceeds(int size)
    {
        byte[] plain = new byte[size];
        if (size > 0) RandomNumberGenerator.Fill(plain);

        string transferId = "tx-" + Guid.NewGuid().ToString("N");
        using var plainIn = new MemoryStream(plain);
        using var encOut = new MemoryStream();

        var (encSize, shaHex) = FileTransferCrypto.EncryptStream(
            plainIn, encOut, SharedSecretBase64, transferId, plain.Length);

        Assert.Equal(encOut.Length, encSize);

        encOut.Position = 0;
        using var decOut = new MemoryStream();
        var decResult = FileTransferCrypto.DecryptStream(
            encOut, decOut, SharedSecretBase64, transferId, plain.Length, shaHex);

        Assert.True(decResult.Success, decResult.ErrorMessage);
        Assert.Equal(plain.Length, decResult.PlaintextBytesWritten);
        Assert.Equal(shaHex, decResult.ComputedPlaintextSha256);
        Assert.Equal(plain, decOut.ToArray());
    }

    [Fact]
    public void FileTransferCrypto_CorruptedChunk_IsRejected()
    {
        byte[] plain = Encoding.UTF8.GetBytes("Sensitive ORBIT remote transfer payload");
        string transferId = "tx-corrupt";
        using var plainIn = new MemoryStream(plain);
        using var encOut = new MemoryStream();

        var (_, shaHex) = FileTransferCrypto.EncryptStream(plainIn, encOut, SharedSecretBase64, transferId, plain.Length);
        byte[] corrupted = encOut.ToArray();
        corrupted[^5] ^= 0xFF; // Flip bit in GCM tag/ciphertext

        using var decIn = new MemoryStream(corrupted);
        using var decOut = new MemoryStream();
        var res = FileTransferCrypto.DecryptStream(decIn, decOut, SharedSecretBase64, transferId, plain.Length, shaHex);

        Assert.False(res.Success);
        Assert.Equal(TransferValidationError.CorruptedChunk, res.Error);
    }

    [Fact]
    public void FileTransferCrypto_WrongKey_IsRejected()
    {
        byte[] plain = Encoding.UTF8.GetBytes("Wrong key test");
        string transferId = "tx-wrongkey";
        using var plainIn = new MemoryStream(plain);
        using var encOut = new MemoryStream();

        var (_, shaHex) = FileTransferCrypto.EncryptStream(plainIn, encOut, SharedSecretBase64, transferId, plain.Length);
        string wrongSecret = Convert.ToBase64String(new byte[32]);

        encOut.Position = 0;
        using var decOut = new MemoryStream();
        var res = FileTransferCrypto.DecryptStream(encOut, decOut, wrongSecret, transferId, plain.Length, shaHex);

        Assert.False(res.Success);
        Assert.Equal(TransferValidationError.CorruptedChunk, res.Error);
    }

    [Fact]
    public void FileTransferCrypto_SwappedChunkOrder_IsRejected()
    {
        byte[] plain = new byte[128 * 1024];
        RandomNumberGenerator.Fill(plain);
        string transferId = "tx-reorder";
        using var plainIn = new MemoryStream(plain);
        using var encOut = new MemoryStream();

        // Use 64 KB chunks -> 2 chunks
        var (_, shaHex) = FileTransferCrypto.EncryptStream(plainIn, encOut, SharedSecretBase64, transferId, plain.Length, chunkSize: 64 * 1024);
        byte[] bytes = encOut.ToArray();

        // Header size = 7 + transferId.Length + 12
        int headerLen = 7 + Encoding.UTF8.GetByteCount(transferId) + 12;
        int chunk0Size = 9 + 12 + (64 * 1024) + 16;
        int chunk1Size = 9 + 12 + (64 * 1024) + 16;

        byte[] reordered = new byte[bytes.Length];
        Buffer.BlockCopy(bytes, 0, reordered, 0, headerLen);
        Buffer.BlockCopy(bytes, headerLen + chunk0Size, reordered, headerLen, chunk1Size);
        Buffer.BlockCopy(bytes, headerLen, reordered, headerLen + chunk1Size, chunk0Size);

        using var decIn = new MemoryStream(reordered);
        using var decOut = new MemoryStream();
        var res = FileTransferCrypto.DecryptStream(decIn, decOut, SharedSecretBase64, transferId, plain.Length, shaHex);

        Assert.False(res.Success);
        Assert.Equal(TransferValidationError.ChunkOrderMismatch, res.Error);
    }

    [Fact]
    public void FileTransferCrypto_CrossPlatformVector_ProducesExpectedMacAndAad()
    {
        // Deterministic canonical string & signature vector verified identically in FileTransferCryptoTest.kt
        var env = new RemoteTransferEnvelope
        {
            TransferId = "vec-tx-001",
            LinkId = "link-abc",
            SenderUid = "android-uid-1",
            TargetUid = "win-uid-1",
            SenderDeviceId = "android-dev-1",
            TargetDeviceId = "win-dev-1",
            FileName = "hello.txt",
            FileSize = 5,
            MimeType = "text/plain",
            PlaintextSha256 = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824",
            EncryptedSize = 62,
            StoragePath = "links/link-abc/transfers/vec-tx-001/android-uid-1/win-uid-1/payload.bin",
            EncryptionVersion = 1,
            IssuedAtMs = 1700000000000L,
            ExpiresAtMs = 1700003600000L
        };

        string sig = FileTransferCrypto.SignEnvelope(SharedSecretBase64, env);
        env.Signature = sig;

        Assert.True(FileTransferCrypto.VerifyEnvelopeSignature(SharedSecretBase64, env));
        Assert.Equal("v1|vec-tx-001|0|1|5|5",
            Encoding.UTF8.GetString(FileTransferCrypto.BuildChunkAad(1, "vec-tx-001", 0, true, 5, 5)));
        Assert.Equal("ZC+2TkMB1J6AMbem9q7zLIwq/3K6AqNAyixTkck7u88=", sig);
    }

    [Fact]
    public void FirebaseFileTransferSyncService_RejectsUnauthorizedTargetUidAndOversized()
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dev = new MobileDevice
        {
            DeviceId = "android-dev-1",
            RemoteLinkId = "link-1",
            RemoteFirebaseUid = "android-uid-1",
            RemoteSharedSecret = SharedSecretBase64
        };

        var wrongTargetEnv = new RemoteTransferEnvelope
        {
            TransferId = "tx-1",
            LinkId = "link-1",
            SenderUid = "android-uid-1",
            TargetUid = "attacker-uid",
            SenderDeviceId = "android-dev-1",
            TargetDeviceId = "win-dev-1",
            FileName = "a.txt",
            FileSize = 10,
            EncryptedSize = 60,
            StoragePath = "links/link-1/transfers/tx-1/android-uid-1/attacker-uid/payload.bin",
            IssuedAtMs = nowMs,
            ExpiresAtMs = nowMs + 60_000
        };
        wrongTargetEnv.Signature = FileTransferCrypto.SignEnvelope(SharedSecretBase64, wrongTargetEnv);

        Assert.Equal(
            TransferValidationError.InvalidTargetUid,
            FirebaseFileTransferSyncService.ValidateEnvelope("link-1", wrongTargetEnv, dev, "win-dev-1", "win-uid-1", nowMs));

        var oversizedEnv = new RemoteTransferEnvelope
        {
            TransferId = "tx-2",
            LinkId = "link-1",
            SenderUid = "android-uid-1",
            TargetUid = "win-uid-1",
            SenderDeviceId = "android-dev-1",
            TargetDeviceId = "win-dev-1",
            FileName = "huge.bin",
            FileSize = FileTransferCrypto.MaxRemoteFileSizeBytes + 1,
            EncryptedSize = FileTransferCrypto.MaxRemoteFileSizeBytes + 1024,
            StoragePath = "links/link-1/transfers/tx-2/android-uid-1/win-uid-1/payload.bin",
            IssuedAtMs = nowMs,
            ExpiresAtMs = nowMs + 60_000
        };
        oversizedEnv.Signature = FileTransferCrypto.SignEnvelope(SharedSecretBase64, oversizedEnv);

        Assert.Equal(
            TransferValidationError.FileTooLarge,
            FirebaseFileTransferSyncService.ValidateEnvelope("link-1", oversizedEnv, dev, "win-dev-1", "win-uid-1", nowMs));
    }

    [Fact]
    public async Task FirebaseFileTransferSyncService_DownloadsDecryptsCommitsAndCleansUp()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "orbit_remote_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            byte[] payload = Encoding.UTF8.GetBytes("Hello from Android via Firebase Storage!");
            string transferId = "remote-tx-101";
            string linkId = "link-101";
            string winUid = "win-uid-101";
            string androidUid = "android-uid-101";
            string winDeviceId = "win-dev-101";
            string androidDeviceId = "android-dev-101";
            string storagePath = $"links/{linkId}/transfers/{transferId}/{androidUid}/{winUid}/payload.bin";

            using var plainIn = new MemoryStream(payload);
            using var encOut = new MemoryStream();
            var (encSize, shaHex) = FileTransferCrypto.EncryptStream(plainIn, encOut, SharedSecretBase64, transferId, payload.Length);
            byte[] encryptedBlob = encOut.ToArray();

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var env = new RemoteTransferEnvelope
            {
                TransferId = transferId,
                LinkId = linkId,
                SenderUid = androidUid,
                TargetUid = winUid,
                SenderDeviceId = androidDeviceId,
                TargetDeviceId = winDeviceId,
                FileName = "remote_note.txt",
                FileSize = payload.Length,
                MimeType = "text/plain",
                PlaintextSha256 = shaHex,
                EncryptedSize = encSize,
                StoragePath = storagePath,
                EncryptionVersion = 1,
                IssuedAtMs = nowMs,
                ExpiresAtMs = nowMs + 600_000,
                Status = "Available"
            };
            env.Signature = FileTransferCrypto.SignEnvelope(SharedSecretBase64, env);

            var eventsJson = JsonSerializer.Serialize(new Dictionary<string, RemoteTransferEnvelope> { [transferId] = env });
            var ackStatuses = new List<string>();
            bool eventDeleted = false;
            bool storageDeleted = false;

            using var server = new MockFirebaseHttpServer(req =>
            {
                string path = req.Url!.AbsolutePath;
                if (req.HttpMethod == "GET" && path.EndsWith($"/links/{linkId}/transfers/events.json"))
                    return (200, Encoding.UTF8.GetBytes(eventsJson));
                if (req.HttpMethod == "PUT" && path.Contains($"/links/{linkId}/transfers/acks/{transferId}.json"))
                {
                    using var sr = new StreamReader(req.InputStream);
                    ackStatuses.Add(sr.ReadToEnd());
                    return (200, Encoding.UTF8.GetBytes("{}"));
                }
                if (req.HttpMethod == "PUT" && path.Contains($"/links/{linkId}/transfers/events/{transferId}/status.json"))
                    return (200, Encoding.UTF8.GetBytes("\"Downloading\""));
                if (req.HttpMethod == "DELETE" && path.Contains($"/links/{linkId}/transfers/events/{transferId}.json"))
                {
                    eventDeleted = true;
                    return (200, Encoding.UTF8.GetBytes("null"));
                }
                if (req.HttpMethod == "GET" && path.Contains("/storage/o/"))
                    return (200, encryptedBlob);
                if (req.HttpMethod == "DELETE" && path.Contains("/storage/o/"))
                {
                    storageDeleted = true;
                    return (200, Encoding.UTF8.GetBytes("{}"));
                }
                return (404, Encoding.UTF8.GetBytes("{}"));
            });

            var fileService = new MobileFileTransferService(tempDir);
            ReceivedFileItem? receivedItem = null;
            fileService.FileReceived += item => receivedItem = item;

            var repo = new StubDeviceRepo(new MobileDevice
            {
                DeviceId = androidDeviceId,
                RemoteLinkId = linkId,
                RemoteFirebaseUid = androidUid,
                RemoteSharedSecret = SharedSecretBase64
            });

            using var syncService = new FirebaseFileTransferSyncService(
                authService: new StubAuthService(winUid, "fake-id-token"),
                deviceRepository: repo,
                fileTransferService: fileService,
                deviceIdentity: new StubDeviceIdentity(winDeviceId),
                databaseUrl: server.BaseUrl,
                storageApiBaseUrl: $"{server.BaseUrl}/storage/o",
                getAvailableFreeSpaceBytes: _ => 1024L * 1024 * 1024);

            await syncService.ProcessPendingTransfersAsync(linkId);

            Assert.NotNull(receivedItem);
            Assert.Equal("remote_note.txt", receivedItem!.FileName);
            Assert.Equal(payload, File.ReadAllBytes(receivedItem.StoredFilePath));
            Assert.True(eventDeleted);
            Assert.True(storageDeleted);
            Assert.Contains(ackStatuses, s => s.Contains("\"Completed\""));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class StubAuthService(string uid, string token) : IFirebaseAuthService
    {
        public string? CurrentUid => uid;
        public bool IsAuthenticated => true;
        public Task<string?> EnsureAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult<string?>(uid);
        public Task<string?> GetValidIdTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>(token);
        public void Dispose() { }
    }

    private sealed class StubDeviceRepo(MobileDevice dev) : IPairedDeviceRepository
    {
        public IReadOnlyList<MobileDevice> GetPairedDevices() => new[] { dev };
        public MobileDevice? GetDevice(string deviceId) => dev.DeviceId == deviceId ? dev : null;
        public void SaveDevice(MobileDevice device) { }
        public void RemoveDevice(string deviceId) { }
        public void UpdateDeviceStatus(string deviceId, bool isOnline, string status) { }
    }

    private sealed class StubDeviceIdentity(string deviceId) : IWindowsDeviceIdentityService
    {
        public WindowsDeviceIdentity GetIdentity() => new() { DeviceId = deviceId, DeviceName = "TEST-PC" };
        public byte[] GetPublicKeySpki() => Array.Empty<byte>();
        public byte[] SignData(ReadOnlySpan<byte> data, DSASignatureFormat format = DSASignatureFormat.Rfc3279DerSequence) => Array.Empty<byte>();
        public bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, DSASignatureFormat format = DSASignatureFormat.Rfc3279DerSequence) => false;
    }

    private sealed class MockFirebaseHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        public string BaseUrl { get; }

        public MockFirebaseHttpServer(Func<HttpListenerRequest, (int Status, byte[] Body)> handler)
        {
            int port = GetFreePort();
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

        private static int GetFreePort()
        {
            using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }
}
