using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Orbit.Services.Mobile.Firebase;

/// <summary>
/// Signed RTDB transfer event metadata for Phase 4.1 Android -> Windows remote file transfer.
/// </summary>
public sealed class RemoteTransferEnvelope
{
    [JsonPropertyName("transferId")]
    public string TransferId { get; set; } = string.Empty;

    [JsonPropertyName("linkId")]
    public string LinkId { get; set; } = string.Empty;

    [JsonPropertyName("senderUid")]
    public string SenderUid { get; set; } = string.Empty;

    [JsonPropertyName("targetUid")]
    public string TargetUid { get; set; } = string.Empty;

    [JsonPropertyName("senderDeviceId")]
    public string SenderDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("targetDeviceId")]
    public string TargetDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("fileSize")]
    public long FileSize { get; set; }

    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "application/octet-stream";

    [JsonPropertyName("plaintextSha256")]
    public string PlaintextSha256 { get; set; } = string.Empty;

    [JsonPropertyName("encryptedSize")]
    public long EncryptedSize { get; set; }

    [JsonPropertyName("storagePath")]
    public string StoragePath { get; set; } = string.Empty;

    [JsonPropertyName("encryptionVersion")]
    public int EncryptionVersion { get; set; } = FileTransferCrypto.ProtocolVersion;

    [JsonPropertyName("issuedAtMs")]
    public long IssuedAtMs { get; set; }

    [JsonPropertyName("expiresAtMs")]
    public long ExpiresAtMs { get; set; }

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "Available";
}

public enum TransferValidationError
{
    None,
    MalformedEnvelope,
    InvalidLinkId,
    UnauthorizedSender,
    InvalidTargetDevice,
    InvalidTargetUid,
    ExpiredEvent,
    FutureTimestamp,
    FileTooLarge,
    UnsupportedVersion,
    InvalidSignature,
    ReplayedEvent,
    CorruptedHeader,
    CorruptedChunk,
    ChunkOrderMismatch,
    TruncatedStream,
    ChecksumMismatch
}

public sealed record FileDecryptResult(
    bool Success,
    long PlaintextBytesWritten,
    string? ComputedPlaintextSha256,
    TransferValidationError Error,
    string? ErrorMessage = null);

/// <summary>
/// Interoperable HKDF-SHA256 + chunked AES-256-GCM + HMAC-SHA256 file-transfer protocol (v1).
/// Domain-separated from clipboard encryption via "orbit-file-transfer-enc-v1" and "orbit-file-transfer-mac-v1".
/// </summary>
public static class FileTransferCrypto
{
    public const int ProtocolVersion = 1;
    public const long MaxRemoteFileSizeBytes = 50L * 1024 * 1024; // 50 MB centralized limit
    public const int DefaultChunkSize = 512 * 1024; // 512 KB
    public const int MaxAllowedChunkSize = 4 * 1024 * 1024; // 4 MB upper bound
    public const int GcmNonceBytes = 12;
    public const int GcmTagBytes = 16;
    public const long TransferTtlMs = 3_600_000; // 1 hour
    public const long MaxClockSkewMs = 60_000; // 60s

    public const string EncKeyInfo = "orbit-file-transfer-enc-v1";
    public const string MacKeyInfo = "orbit-file-transfer-mac-v1";

    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("ORFT");

    public static (byte[] EncKey, byte[] MacKey) DeriveKeys(string sharedSecretBase64)
    {
        if (string.IsNullOrWhiteSpace(sharedSecretBase64))
            throw new ArgumentException("Shared secret is required.", nameof(sharedSecretBase64));

        byte[] ikm = Convert.FromBase64String(sharedSecretBase64);
        byte[] encKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Array.Empty<byte>(), Encoding.UTF8.GetBytes(EncKeyInfo));
        byte[] macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Array.Empty<byte>(), Encoding.UTF8.GetBytes(MacKeyInfo));
        return (encKey, macKey);
    }

    public static string BuildCanonicalMetadataString(RemoteTransferEnvelope env)
    {
        return string.Join("|",
            env.TransferId,
            env.LinkId,
            env.SenderUid,
            env.TargetUid,
            env.SenderDeviceId,
            env.TargetDeviceId,
            env.FileName,
            env.FileSize,
            env.MimeType,
            env.PlaintextSha256,
            env.EncryptedSize,
            env.StoragePath,
            env.EncryptionVersion,
            env.IssuedAtMs,
            env.ExpiresAtMs);
    }

    public static string SignEnvelope(string sharedSecretBase64, RemoteTransferEnvelope env)
    {
        var (_, macKey) = DeriveKeys(sharedSecretBase64);
        string canonical = BuildCanonicalMetadataString(env);
        using var hmac = new HMACSHA256(macKey);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool VerifyEnvelopeSignature(string sharedSecretBase64, RemoteTransferEnvelope env)
    {
        if (string.IsNullOrWhiteSpace(sharedSecretBase64) || string.IsNullOrWhiteSpace(env.Signature))
            return false;

        try
        {
            var (_, macKey) = DeriveKeys(sharedSecretBase64);
            string canonical = BuildCanonicalMetadataString(env);
            byte[] provided = Convert.FromBase64String(env.Signature);
            using var hmac = new HMACSHA256(macKey);
            byte[] expected = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
            return CryptographicOperations.FixedTimeEquals(expected, provided);
        }
        catch
        {
            return false;
        }
    }

    public static byte[] BuildChunkAad(
        int version,
        string transferId,
        int chunkIndex,
        bool isFinal,
        int plaintextLength,
        long plaintextFileSize)
    {
        byte finalFlag = isFinal ? (byte)1 : (byte)0;
        return Encoding.UTF8.GetBytes($"v{version}|{transferId}|{chunkIndex}|{finalFlag}|{plaintextLength}|{plaintextFileSize}");
    }

    /// <summary>
    /// Encrypts a plaintext stream into the ORFT v1 chunked AES-256-GCM format and returns (encryptedSize, plaintextSha256Hex).
    /// </summary>
    public static (long EncryptedSize, string PlaintextSha256) EncryptStream(
        Stream plaintextInput,
        Stream encryptedOutput,
        string sharedSecretBase64,
        string transferId,
        long plaintextFileSize,
        int chunkSize = DefaultChunkSize)
    {
        if (plaintextFileSize < 0 || plaintextFileSize > MaxRemoteFileSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(plaintextFileSize));
        if (chunkSize <= 0 || chunkSize > MaxAllowedChunkSize)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));

        var (encKey, _) = DeriveKeys(sharedSecretBase64);
        byte[] transferIdBytes = Encoding.UTF8.GetBytes(transferId);
        if (transferIdBytes.Length == 0 || transferIdBytes.Length > 256)
            throw new ArgumentException("Invalid transferId length.", nameof(transferId));

        long startPos = encryptedOutput.CanSeek ? encryptedOutput.Position : 0;
        long bytesWritten = 0;

        // Header: Magic(4) + Version(1) + TransferIdLen(2 BE) + TransferId + FileSize(8 BE) + MaxChunkSize(4 BE)
        Span<byte> headerPrefix = stackalloc byte[7];
        MagicBytes.CopyTo(headerPrefix[..4]);
        headerPrefix[4] = ProtocolVersion;
        BinaryPrimitives.WriteUInt16BigEndian(headerPrefix[5..7], (ushort)transferIdBytes.Length);
        encryptedOutput.Write(headerPrefix);
        encryptedOutput.Write(transferIdBytes);
        bytesWritten += 7 + transferIdBytes.Length;

        Span<byte> headerSuffix = stackalloc byte[12];
        BinaryPrimitives.WriteInt64BigEndian(headerSuffix[..8], plaintextFileSize);
        BinaryPrimitives.WriteInt32BigEndian(headerSuffix[8..12], chunkSize);
        encryptedOutput.Write(headerSuffix);
        bytesWritten += 12;

        using var aesGcm = new AesGcm(encKey, GcmTagBytes);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] plainBuf = new byte[chunkSize];
        byte[] cipherBuf = new byte[chunkSize];
        byte[] nonce = new byte[GcmNonceBytes];
        byte[] tag = new byte[GcmTagBytes];
        Span<byte> chunkHeader = stackalloc byte[9]; // chunkIndex(4) + flags(1) + plainLen(4)

        long remaining = plaintextFileSize;
        int chunkIndex = 0;

        do
        {
            int toRead = (int)Math.Min(chunkSize, remaining);
            int readTotal = 0;
            while (readTotal < toRead)
            {
                int r = plaintextInput.Read(plainBuf, readTotal, toRead - readTotal);
                if (r <= 0) throw new EndOfStreamException("Unexpected end of plaintext stream.");
                readTotal += r;
            }

            remaining -= readTotal;
            bool isFinal = remaining == 0;

            if (readTotal > 0)
            {
                sha256.AppendData(plainBuf, 0, readTotal);
            }

            RandomNumberGenerator.Fill(nonce);
            byte[] aad = BuildChunkAad(ProtocolVersion, transferId, chunkIndex, isFinal, readTotal, plaintextFileSize);

            aesGcm.Encrypt(
                nonce,
                plainBuf.AsSpan(0, readTotal),
                cipherBuf.AsSpan(0, readTotal),
                tag,
                aad);

            BinaryPrimitives.WriteInt32BigEndian(chunkHeader[..4], chunkIndex);
            chunkHeader[4] = isFinal ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32BigEndian(chunkHeader[5..9], readTotal);

            encryptedOutput.Write(chunkHeader);
            encryptedOutput.Write(nonce);
            if (readTotal > 0)
                encryptedOutput.Write(cipherBuf, 0, readTotal);
            encryptedOutput.Write(tag);

            bytesWritten += 9 + GcmNonceBytes + readTotal + GcmTagBytes;
            chunkIndex++;
        }
        while (remaining > 0);

        string shaHex = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
        long totalEncrypted = encryptedOutput.CanSeek ? encryptedOutput.Position - startPos : bytesWritten;
        return (totalEncrypted, shaHex);
    }

    /// <summary>
    /// Decrypts an ORFT v1 stream chunk-by-chunk, verifying header, chunk order, GCM auth tags, truncation, and plaintext SHA-256.
    /// </summary>
    public static FileDecryptResult DecryptStream(
        Stream encryptedInput,
        Stream plaintextOutput,
        string sharedSecretBase64,
        string expectedTransferId,
        long expectedFileSize,
        string expectedPlaintextSha256)
    {
        try
        {
            var (encKey, _) = DeriveKeys(sharedSecretBase64);

            byte[] prefix = new byte[7];
            if (!ReadExact(encryptedInput, prefix))
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "Truncated header prefix.");

            if (!prefix.AsSpan(0, 4).SequenceEqual(MagicBytes))
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "Invalid magic bytes.");

            int version = prefix[4];
            if (version != ProtocolVersion)
                return new FileDecryptResult(false, 0, null, TransferValidationError.UnsupportedVersion, $"Unsupported version {version}.");

            int transferIdLen = BinaryPrimitives.ReadUInt16BigEndian(prefix.AsSpan(5, 2));
            if (transferIdLen <= 0 || transferIdLen > 256)
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "Invalid transferId length.");

            byte[] transferIdBytes = new byte[transferIdLen];
            if (!ReadExact(encryptedInput, transferIdBytes))
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "Truncated transferId.");

            string headerTransferId = Encoding.UTF8.GetString(transferIdBytes);
            if (!string.Equals(headerTransferId, expectedTransferId, StringComparison.Ordinal))
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "TransferId mismatch in header.");

            byte[] suffix = new byte[12];
            if (!ReadExact(encryptedInput, suffix))
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "Truncated header suffix.");

            long headerFileSize = BinaryPrimitives.ReadInt64BigEndian(suffix.AsSpan(0, 8));
            int maxChunkSize = BinaryPrimitives.ReadInt32BigEndian(suffix.AsSpan(8, 4));

            if (headerFileSize != expectedFileSize || headerFileSize < 0 || headerFileSize > MaxRemoteFileSizeBytes)
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "File size mismatch or out of bounds.");

            if (maxChunkSize <= 0 || maxChunkSize > MaxAllowedChunkSize)
                return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedHeader, "Chunk size out of bounds.");

            using var aesGcm = new AesGcm(encKey, GcmTagBytes);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            byte[] chunkHeader = new byte[9];
            byte[] nonce = new byte[GcmNonceBytes];
            byte[] tag = new byte[GcmTagBytes];
            byte[] cipherBuf = new byte[maxChunkSize];
            byte[] plainBuf = new byte[maxChunkSize];

            int expectedChunkIndex = 0;
            long totalPlaintextBytes = 0;
            bool sawFinalChunk = false;

            while (!sawFinalChunk)
            {
                if (!ReadExact(encryptedInput, chunkHeader))
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.TruncatedStream, "Unexpected EOF before final chunk.");

                int chunkIndex = BinaryPrimitives.ReadInt32BigEndian(chunkHeader.AsSpan(0, 4));
                byte flags = chunkHeader[4];
                int plainLen = BinaryPrimitives.ReadInt32BigEndian(chunkHeader.AsSpan(5, 4));

                if (chunkIndex != expectedChunkIndex)
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.ChunkOrderMismatch, $"Expected chunk {expectedChunkIndex}, got {chunkIndex}.");

                if (plainLen < 0 || plainLen > maxChunkSize)
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.CorruptedChunk, "Chunk length out of bounds.");

                if (flags != 0 && flags != 1)
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.CorruptedChunk, "Invalid chunk flags.");

                bool isFinal = flags == 1;

                if (!ReadExact(encryptedInput, nonce))
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.TruncatedStream, "Truncated chunk nonce.");

                if (plainLen > 0 && !ReadExact(encryptedInput, cipherBuf.AsSpan(0, plainLen)))
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.TruncatedStream, "Truncated chunk ciphertext.");

                if (!ReadExact(encryptedInput, tag))
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.TruncatedStream, "Truncated chunk auth tag.");

                byte[] aad = BuildChunkAad(version, expectedTransferId, chunkIndex, isFinal, plainLen, expectedFileSize);

                try
                {
                    aesGcm.Decrypt(
                        nonce,
                        cipherBuf.AsSpan(0, plainLen),
                        tag,
                        plainBuf.AsSpan(0, plainLen),
                        aad);
                }
                catch (CryptographicException)
                {
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.CorruptedChunk, $"GCM authentication failed on chunk {chunkIndex}.");
                }

                if (plainLen > 0)
                {
                    plaintextOutput.Write(plainBuf, 0, plainLen);
                    sha256.AppendData(plainBuf, 0, plainLen);
                    totalPlaintextBytes += plainLen;
                }

                if (totalPlaintextBytes > expectedFileSize)
                    return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.CorruptedChunk, "Decrypted bytes exceed declared file size.");

                sawFinalChunk = isFinal;
                expectedChunkIndex++;
            }

            // Ensure no trailing garbage bytes after final chunk
            if (encryptedInput.ReadByte() != -1)
                return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.CorruptedChunk, "Unexpected trailing bytes after final chunk.");

            if (totalPlaintextBytes != expectedFileSize)
                return new FileDecryptResult(false, totalPlaintextBytes, null, TransferValidationError.TruncatedStream, $"Size mismatch: expected {expectedFileSize}, got {totalPlaintextBytes}.");

            string computedSha = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedPlaintextSha256) &&
                !string.Equals(computedSha, expectedPlaintextSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new FileDecryptResult(false, totalPlaintextBytes, computedSha, TransferValidationError.ChecksumMismatch, "Plaintext SHA-256 mismatch.");
            }

            return new FileDecryptResult(true, totalPlaintextBytes, computedSha, TransferValidationError.None);
        }
        catch (Exception ex)
        {
            return new FileDecryptResult(false, 0, null, TransferValidationError.CorruptedChunk, ex.Message);
        }
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int r = stream.Read(buffer[totalRead..]);
            if (r <= 0) return false;
            totalRead += r;
        }
        return true;
    }
}
