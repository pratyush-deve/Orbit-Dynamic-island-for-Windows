using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Orbit.Services.Mobile.Firebase;

/// <summary>
/// Cross-platform encrypted plain-text clipboard event envelope (Phase 3.2).
/// </summary>
public sealed class ClipboardEventEnvelope
{
    [JsonPropertyName("eventId")]
    public string EventId { get; set; } = string.Empty;

    [JsonPropertyName("linkId")]
    public string LinkId { get; set; } = string.Empty;

    [JsonPropertyName("senderDeviceId")]
    public string SenderDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("targetDeviceId")]
    public string TargetDeviceId { get; set; } = string.Empty;

    [JsonPropertyName("senderUid")]
    public string SenderUid { get; set; } = string.Empty;

    [JsonPropertyName("targetUid")]
    public string TargetUid { get; set; } = string.Empty;

    [JsonPropertyName("issuedAtMs")]
    public long IssuedAtMs { get; set; }

    [JsonPropertyName("expiresAtMs")]
    public long ExpiresAtMs { get; set; }

    [JsonPropertyName("contentType")]
    public string ContentType { get; set; } = ClipboardCrypto.ContentTypePlainText;

    [JsonPropertyName("nonce")]
    public string Nonce { get; set; } = string.Empty;

    [JsonPropertyName("encryptedPayload")]
    public string EncryptedPayload { get; set; } = string.Empty;

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;
}

public enum ClipboardValidationError
{
    None,
    EmptyPayload,
    PayloadTooLarge,
    UnsupportedContentType,
    MalformedEnvelope,
    InvalidLinkId,
    UnauthorizedSender,
    InvalidTargetDevice,
    ExpiredEvent,
    FutureTimestamp,
    InvalidNonce,
    InvalidSignature,
    DecryptionFailed,
    ReplayedEvent
}

public sealed record ClipboardDecryptResult(
    bool Success,
    string? Plaintext,
    ClipboardValidationError Error,
    string? ErrorMessage = null);

/// <summary>
/// Interoperable HKDF-SHA256 + AES-256-GCM + HMAC-SHA256 clipboard protocol.
/// </summary>
public static class ClipboardCrypto
{
    public const int MaxPayloadBytes = 65_536;
    public const long EventTtlMs = 60_000;
    public const long MaxClockSkewMs = 30_000;
    public const int GcmNonceBytes = 12;
    public const int GcmTagBytes = 16;
    public const string ContentTypePlainText = "text/plain";
    public const string EncKeyInfo = "orbit-clipboard-enc-v1";
    public const string MacKeyInfo = "orbit-clipboard-mac-v1";

    public static (byte[] EncKey, byte[] MacKey) DeriveKeys(string sharedSecretBase64)
    {
        if (string.IsNullOrWhiteSpace(sharedSecretBase64))
            throw new ArgumentException("Shared secret is required.", nameof(sharedSecretBase64));

        byte[] ikm = Convert.FromBase64String(sharedSecretBase64);
        byte[] encKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Array.Empty<byte>(), Encoding.UTF8.GetBytes(EncKeyInfo));
        byte[] macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Array.Empty<byte>(), Encoding.UTF8.GetBytes(MacKeyInfo));
        return (encKey, macKey);
    }

    public static string BuildAadString(
        string eventId,
        string linkId,
        string senderDeviceId,
        string targetDeviceId,
        long issuedAtMs,
        long expiresAtMs,
        string contentType)
    {
        return $"{eventId}|{linkId}|{senderDeviceId}|{targetDeviceId}|{issuedAtMs}|{expiresAtMs}|{contentType}";
    }

    public static string BuildCanonicalMacString(
        string eventId,
        string linkId,
        string senderDeviceId,
        string targetDeviceId,
        long issuedAtMs,
        long expiresAtMs,
        string contentType,
        string nonceBase64,
        string encryptedPayloadBase64)
    {
        return $"{eventId}|{linkId}|{senderDeviceId}|{targetDeviceId}|{issuedAtMs}|{expiresAtMs}|{contentType}|{nonceBase64}|{encryptedPayloadBase64}";
    }

    public static bool IsValidPlaintextSize(string? text, out int utf8ByteCount)
    {
        if (string.IsNullOrEmpty(text))
        {
            utf8ByteCount = 0;
            return false;
        }

        utf8ByteCount = Encoding.UTF8.GetByteCount(text);
        return utf8ByteCount > 0 && utf8ByteCount <= MaxPayloadBytes;
    }

    public static ClipboardEventEnvelope EncryptAndSign(
        string sharedSecretBase64,
        string linkId,
        string senderDeviceId,
        string targetDeviceId,
        string plaintext,
        string? eventId = null,
        long? issuedAtMs = null,
        byte[]? deterministicNonce = null)
    {
        if (!IsValidPlaintextSize(plaintext, out int byteCount))
        {
            throw new ArgumentException(
                byteCount == 0
                    ? "Clipboard text cannot be empty."
                    : $"Clipboard text exceeds {MaxPayloadBytes} UTF-8 bytes ({byteCount} bytes).",
                nameof(plaintext));
        }

        var (encKey, macKey) = DeriveKeys(sharedSecretBase64);
        long now = issuedAtMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long expires = now + EventTtlMs;
        string id = string.IsNullOrWhiteSpace(eventId) ? Guid.NewGuid().ToString("N") : eventId;

        byte[] nonce = new byte[GcmNonceBytes];
        if (deterministicNonce != null)
        {
            if (deterministicNonce.Length != GcmNonceBytes)
                throw new ArgumentException($"Nonce must be {GcmNonceBytes} bytes.", nameof(deterministicNonce));
            Buffer.BlockCopy(deterministicNonce, 0, nonce, 0, GcmNonceBytes);
        }
        else
        {
            RandomNumberGenerator.Fill(nonce);
        }

        byte[] plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] aadBytes = Encoding.UTF8.GetBytes(BuildAadString(id, linkId, senderDeviceId, targetDeviceId, now, expires, ContentTypePlainText));
        byte[] ciphertext = new byte[plaintextBytes.Length];
        byte[] tag = new byte[GcmTagBytes];

        using (var aes = new AesGcm(encKey, GcmTagBytes))
        {
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, aadBytes);
        }

        byte[] combinedPayload = new byte[ciphertext.Length + tag.Length];
        Buffer.BlockCopy(ciphertext, 0, combinedPayload, 0, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, combinedPayload, ciphertext.Length, tag.Length);

        string nonceB64 = Convert.ToBase64String(nonce);
        string payloadB64 = Convert.ToBase64String(combinedPayload);
        string macInput = BuildCanonicalMacString(id, linkId, senderDeviceId, targetDeviceId, now, expires, ContentTypePlainText, nonceB64, payloadB64);

        using var hmac = new HMACSHA256(macKey);
        string sigB64 = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(macInput)));

        return new ClipboardEventEnvelope
        {
            EventId = id,
            LinkId = linkId,
            SenderDeviceId = senderDeviceId,
            TargetDeviceId = targetDeviceId,
            IssuedAtMs = now,
            ExpiresAtMs = expires,
            ContentType = ContentTypePlainText,
            Nonce = nonceB64,
            EncryptedPayload = payloadB64,
            Signature = sigB64
        };
    }

    public static ClipboardDecryptResult VerifyAndDecrypt(
        ClipboardEventEnvelope? envelope,
        string sharedSecretBase64,
        string expectedLinkId,
        string expectedLocalDeviceId,
        string? expectedPeerDeviceId = null,
        PersistentClipboardReplayCache? replayCache = null,
        long? nowMs = null)
    {
        if (envelope == null ||
            string.IsNullOrWhiteSpace(envelope.EventId) ||
            string.IsNullOrWhiteSpace(envelope.LinkId) ||
            string.IsNullOrWhiteSpace(envelope.SenderDeviceId) ||
            string.IsNullOrWhiteSpace(envelope.TargetDeviceId) ||
            string.IsNullOrWhiteSpace(envelope.Nonce) ||
            string.IsNullOrWhiteSpace(envelope.EncryptedPayload) ||
            string.IsNullOrWhiteSpace(envelope.Signature))
        {
            return new(false, null, ClipboardValidationError.MalformedEnvelope, "Missing required envelope fields.");
        }

        if (!string.Equals(envelope.ContentType, ContentTypePlainText, StringComparison.Ordinal))
        {
            return new(false, null, ClipboardValidationError.UnsupportedContentType, "Unsupported content type.");
        }

        if (!string.Equals(envelope.LinkId, expectedLinkId, StringComparison.Ordinal))
        {
            return new(false, null, ClipboardValidationError.InvalidLinkId, "Link ID mismatch.");
        }

        if (!string.Equals(envelope.TargetDeviceId, expectedLocalDeviceId, StringComparison.Ordinal))
        {
            return new(false, null, ClipboardValidationError.InvalidTargetDevice, "Target device mismatch.");
        }

        if (string.Equals(envelope.SenderDeviceId, expectedLocalDeviceId, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(expectedPeerDeviceId) &&
             !string.Equals(envelope.SenderDeviceId, expectedPeerDeviceId, StringComparison.Ordinal)))
        {
            return new(false, null, ClipboardValidationError.UnauthorizedSender, "Sender device mismatch.");
        }

        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (envelope.IssuedAtMs > now + MaxClockSkewMs)
        {
            return new(false, null, ClipboardValidationError.FutureTimestamp, "Issued timestamp exceeds allowed clock skew.");
        }

        if (envelope.ExpiresAtMs < envelope.IssuedAtMs || now > envelope.ExpiresAtMs + MaxClockSkewMs)
        {
            return new(false, null, ClipboardValidationError.ExpiredEvent, "Clipboard event has expired.");
        }

        byte[] nonce;
        byte[] combinedPayload;
        byte[] providedSig;
        try
        {
            nonce = Convert.FromBase64String(envelope.Nonce);
            combinedPayload = Convert.FromBase64String(envelope.EncryptedPayload);
            providedSig = Convert.FromBase64String(envelope.Signature);
        }
        catch
        {
            return new(false, null, ClipboardValidationError.MalformedEnvelope, "Invalid Base64 encoding.");
        }

        if (nonce.Length != GcmNonceBytes)
        {
            return new(false, null, ClipboardValidationError.InvalidNonce, "Invalid GCM nonce length.");
        }

        if (combinedPayload.Length <= GcmTagBytes || combinedPayload.Length > MaxPayloadBytes + GcmTagBytes)
        {
            return new(false, null, ClipboardValidationError.PayloadTooLarge, "Encrypted payload size out of bounds.");
        }

        byte[] encKey;
        byte[] macKey;
        try
        {
            (encKey, macKey) = DeriveKeys(sharedSecretBase64);
        }
        catch
        {
            return new(false, null, ClipboardValidationError.InvalidSignature, "Invalid shared secret.");
        }

        string macInput = BuildCanonicalMacString(
            envelope.EventId,
            envelope.LinkId,
            envelope.SenderDeviceId,
            envelope.TargetDeviceId,
            envelope.IssuedAtMs,
            envelope.ExpiresAtMs,
            envelope.ContentType,
            envelope.Nonce,
            envelope.EncryptedPayload);

        using (var hmac = new HMACSHA256(macKey))
        {
            byte[] expectedSig = hmac.ComputeHash(Encoding.UTF8.GetBytes(macInput));
            if (providedSig.Length != expectedSig.Length || !CryptographicOperations.FixedTimeEquals(expectedSig, providedSig))
            {
                return new(false, null, ClipboardValidationError.InvalidSignature, "HMAC signature verification failed.");
            }
        }

        if (replayCache != null && !replayCache.TryRegister(envelope.EventId, envelope.Nonce, envelope.ExpiresAtMs, now))
        {
            return new(false, null, ClipboardValidationError.ReplayedEvent, "Duplicate or replayed clipboard event.");
        }

        try
        {
            int cipherLen = combinedPayload.Length - GcmTagBytes;
            byte[] ciphertext = new byte[cipherLen];
            byte[] tag = new byte[GcmTagBytes];
            Buffer.BlockCopy(combinedPayload, 0, ciphertext, 0, cipherLen);
            Buffer.BlockCopy(combinedPayload, cipherLen, tag, 0, GcmTagBytes);

            byte[] plaintextBytes = new byte[cipherLen];
            byte[] aadBytes = Encoding.UTF8.GetBytes(BuildAadString(
                envelope.EventId,
                envelope.LinkId,
                envelope.SenderDeviceId,
                envelope.TargetDeviceId,
                envelope.IssuedAtMs,
                envelope.ExpiresAtMs,
                envelope.ContentType));

            using var aes = new AesGcm(encKey, GcmTagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintextBytes, aadBytes);

            string plaintext = Encoding.UTF8.GetString(plaintextBytes);
            if (!IsValidPlaintextSize(plaintext, out _))
            {
                return new(false, null, ClipboardValidationError.PayloadTooLarge, "Decrypted payload empty or exceeds 64 KB.");
            }

            return new(true, plaintext, ClipboardValidationError.None);
        }
        catch
        {
            return new(false, null, ClipboardValidationError.DecryptionFailed, "AES-GCM decryption or authentication failed.");
        }
    }
}
