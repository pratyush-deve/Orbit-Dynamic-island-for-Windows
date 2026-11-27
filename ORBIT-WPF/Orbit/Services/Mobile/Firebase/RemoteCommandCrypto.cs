using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Orbit.Services.Mobile.Firebase;

/// <summary>
/// Canonical HMAC-SHA256 signing/verification and bounded replay-protection cache
/// shared identically between ORBIT Windows and ORBIT Mobile.
/// </summary>
public static class RemoteCommandCrypto
{
    public static string BuildCanonicalMessage(
        string commandId,
        string linkId,
        string senderDeviceId,
        string targetDeviceId,
        string commandType,
        long issuedAtMs,
        long expiresAtMs,
        string nonce,
        string canonicalPayloadJson)
    {
        return $"{commandId}|{linkId}|{senderDeviceId}|{targetDeviceId}|{commandType}|{issuedAtMs}|{expiresAtMs}|{nonce}|{canonicalPayloadJson}";
    }

    public static string Sign(string sharedSecretBase64, string canonicalMessage)
    {
        byte[] key = Convert.FromBase64String(sharedSecretBase64);
        byte[] data = Encoding.UTF8.GetBytes(canonicalMessage);
        using var hmac = new HMACSHA256(key);
        byte[] hash = hmac.ComputeHash(data);
        return Convert.ToBase64String(hash);
    }

    public static bool Verify(string sharedSecretBase64, string canonicalMessage, string signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(sharedSecretBase64) ||
            string.IsNullOrWhiteSpace(canonicalMessage) ||
            string.IsNullOrWhiteSpace(signatureBase64))
        {
            return false;
        }

        try
        {
            byte[] key = Convert.FromBase64String(sharedSecretBase64);
            byte[] providedSig = Convert.FromBase64String(signatureBase64);
            byte[] data = Encoding.UTF8.GetBytes(canonicalMessage);
            using var hmac = new HMACSHA256(key);
            byte[] expectedSig = hmac.ComputeHash(data);
            return CryptographicOperations.FixedTimeEquals(expectedSig, providedSig);
        }
        catch
        {
            return false;
        }
    }
}

public sealed class BoundedReplayCache
{
    private readonly int _maxEntries;
    private readonly object _lock = new();
    private readonly Dictionary<string, long> _seenCommandIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seenNonces = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, bool IsNonce, long ExpiresAtMs)> _order = new();

    public BoundedReplayCache(int maxEntries = 512)
    {
        _maxEntries = Math.Max(32, maxEntries);
    }

    public bool TryRegister(string commandId, string nonce, long expiresAtMs, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(commandId) || string.IsNullOrWhiteSpace(nonce))
            return false;

        lock (_lock)
        {
            PruneExpiredLocked(nowMs);

            if (_seenCommandIds.ContainsKey(commandId) || _seenNonces.ContainsKey(nonce))
            {
                return false;
            }

            while (_seenCommandIds.Count + _seenNonces.Count >= _maxEntries && _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                if (oldest.IsNonce) _seenNonces.Remove(oldest.Key);
                else _seenCommandIds.Remove(oldest.Key);
            }

            _seenCommandIds[commandId] = expiresAtMs;
            _seenNonces[nonce] = expiresAtMs;
            _order.Enqueue((commandId, false, expiresAtMs));
            _order.Enqueue((nonce, true, expiresAtMs));
            return true;
        }
    }

    private void PruneExpiredLocked(long nowMs)
    {
        while (_order.Count > 0 && _order.Peek().ExpiresAtMs < nowMs)
        {
            var item = _order.Dequeue();
            if (item.IsNonce)
            {
                if (_seenNonces.TryGetValue(item.Key, out var exp) && exp < nowMs)
                    _seenNonces.Remove(item.Key);
            }
            else
            {
                if (_seenCommandIds.TryGetValue(item.Key, out var exp) && exp < nowMs)
                    _seenCommandIds.Remove(item.Key);
            }
        }
    }
}
