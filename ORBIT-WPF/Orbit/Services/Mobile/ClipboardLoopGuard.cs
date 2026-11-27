using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orbit.Services.Mobile;

/// <summary>
/// Persistent, bounded replay-protection cache for clipboard events (eventId + nonce).
/// </summary>
public sealed class PersistentClipboardReplayCache
{
    private sealed record Entry(string EventId, string Nonce, long ExpiresAtMs);

    private readonly int _maxEntries;
    private readonly string? _persistencePath;
    private readonly object _lock = new();
    private readonly Dictionary<string, long> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seenNonces = new(StringComparer.Ordinal);
    private readonly List<Entry> _entries = new();

    public PersistentClipboardReplayCache(string? persistencePath = null, int maxEntries = 512)
    {
        _persistencePath = persistencePath;
        _maxEntries = Math.Clamp(maxEntries, 64, 1024);
        LoadFromDisk();
    }

    public static string GetDefaultPath()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "clipboard_replay_cache.json");
    }

    public bool TryRegister(string eventId, string nonce, long expiresAtMs, long? nowMs = null)
    {
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(nonce))
            return false;

        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            PruneExpiredLocked(now);

            if (_seenEventIds.ContainsKey(eventId) || _seenNonces.ContainsKey(nonce))
                return false;

            while (_entries.Count >= _maxEntries)
            {
                var oldest = _entries[0];
                _entries.RemoveAt(0);
                _seenEventIds.Remove(oldest.EventId);
                _seenNonces.Remove(oldest.Nonce);
            }

            _seenEventIds[eventId] = expiresAtMs;
            _seenNonces[nonce] = expiresAtMs;
            _entries.Add(new Entry(eventId, nonce, expiresAtMs));
            SaveToDiskLocked();
            return true;
        }
    }

    private void PruneExpiredLocked(long nowMs)
    {
        if (_entries.Count == 0) return;

        int removed = 0;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].ExpiresAtMs <= nowMs)
            {
                var e = _entries[i];
                _entries.RemoveAt(i);
                _seenEventIds.Remove(e.EventId);
                _seenNonces.Remove(e.Nonce);
                removed++;
            }
        }

        if (removed > 0)
        {
            SaveToDiskLocked();
        }
    }

    private void LoadFromDisk()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath) || !File.Exists(_persistencePath)) return;
        try
        {
            string json = File.ReadAllText(_persistencePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<Entry>>(json);
            if (loaded == null) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_lock)
            {
                foreach (var e in loaded)
                {
                    if (e.ExpiresAtMs <= now || string.IsNullOrWhiteSpace(e.EventId) || string.IsNullOrWhiteSpace(e.Nonce))
                        continue;
                    if (_seenEventIds.ContainsKey(e.EventId) || _seenNonces.ContainsKey(e.Nonce))
                        continue;
                    if (_entries.Count >= _maxEntries) break;

                    _seenEventIds[e.EventId] = e.ExpiresAtMs;
                    _seenNonces[e.Nonce] = e.ExpiresAtMs;
                    _entries.Add(e);
                }
            }
        }
        catch
        {
            // Ignore corrupt cache file; start clean.
        }
    }

    private void SaveToDiskLocked()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_entries);
            File.WriteAllText(_persistencePath, json, Encoding.UTF8);
        }
        catch
        {
            // Best-effort persistence.
        }
    }
}

/// <summary>
/// Bounded, time-limited cache preventing bidirectional clipboard echo loops and cross-transport duplicates.
/// </summary>
public sealed class ClipboardLoopGuard
{
    private sealed record AppliedEntry(string EventId, string ContentHash, long ExpiresAtMs);

    private readonly long _dedupWindowMs;
    private readonly int _maxEntries;
    private readonly string? _persistencePath;
    private readonly object _lock = new();
    private readonly List<AppliedEntry> _appliedRemote = new();
    private readonly Dictionary<string, long> _recentSentHashes = new(StringComparer.Ordinal);

    public ClipboardLoopGuard(long dedupWindowMs = 5_000, int maxEntries = 64, string? persistencePath = null)
    {
        _dedupWindowMs = Math.Max(500, dedupWindowMs);
        _maxEntries = Math.Clamp(maxEntries, 16, 256);
        _persistencePath = persistencePath;
        LoadFromDisk();
    }

    public static string ComputeSha256(string text)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Registers an incoming remote event BEFORE applying it to the OS clipboard.
    /// Returns false if this eventId or contentHash was already recently applied (duplicate across transports).
    /// </summary>
    public bool TryBeginRemoteApply(string eventId, string text, long? nowMs = null)
    {
        if (string.IsNullOrEmpty(text)) return false;
        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string hash = ComputeSha256(text);

        lock (_lock)
        {
            PruneLocked(now);

            if (_appliedRemote.Exists(e =>
                    (!string.IsNullOrWhiteSpace(eventId) && string.Equals(e.EventId, eventId, StringComparison.Ordinal)) ||
                    string.Equals(e.ContentHash, hash, StringComparison.Ordinal)))
            {
                return false;
            }

            while (_appliedRemote.Count >= _maxEntries)
            {
                _appliedRemote.RemoveAt(0);
            }

            _appliedRemote.Add(new AppliedEntry(eventId ?? string.Empty, hash, now + _dedupWindowMs));
            SaveToDiskLocked();
            return true;
        }
    }

    public bool ShouldSuppressOutgoing(string text, long? nowMs = null)
    {
        if (string.IsNullOrEmpty(text)) return true;
        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string hash = ComputeSha256(text);

        lock (_lock)
        {
            PruneLocked(now);

            if (_appliedRemote.Exists(e => string.Equals(e.ContentHash, hash, StringComparison.Ordinal)))
                return true;

            if (_recentSentHashes.TryGetValue(hash, out long exp) && exp > now)
                return true;

            return false;
        }
    }

    public void RecordOutgoingSent(string text, long? nowMs = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string hash = ComputeSha256(text);

        lock (_lock)
        {
            PruneLocked(now);
            _recentSentHashes[hash] = now + _dedupWindowMs;
        }
    }

    private void PruneLocked(long nowMs)
    {
        _appliedRemote.RemoveAll(e => e.ExpiresAtMs <= nowMs);
        var expiredSent = new List<string>();
        foreach (var kv in _recentSentHashes)
        {
            if (kv.Value <= nowMs) expiredSent.Add(kv.Key);
        }
        foreach (var k in expiredSent) _recentSentHashes.Remove(k);
    }

    private void LoadFromDisk()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath) || !File.Exists(_persistencePath)) return;
        try
        {
            string json = File.ReadAllText(_persistencePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<List<AppliedEntry>>(json);
            if (loaded == null) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_lock)
            {
                foreach (var e in loaded)
                {
                    if (e.ExpiresAtMs > now && !string.IsNullOrWhiteSpace(e.ContentHash))
                    {
                        _appliedRemote.Add(e);
                    }
                }
            }
        }
        catch { }
    }

    private void SaveToDiskLocked()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_persistencePath, JsonSerializer.Serialize(_appliedRemote), Encoding.UTF8);
        }
        catch { }
    }
}
