using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;
using Clipboard = System.Windows.Clipboard;

namespace Orbit.Services.Mobile;

public interface IMobileClipboardService
{
    IReadOnlyList<MobileClipboardItem> GetHistory();
    event Action<MobileClipboardItem>? ItemReceived;
    event Action? HistoryCleared;
    event Action<bool>? SyncStateChanged;

    bool IsSyncEnabled { get; set; }
    void SetSyncEnabled(bool enabled);
    void AddItem(MobileClipboardItem item);
    void ClearHistory();
    bool CopyToWindowsClipboard(MobileClipboardItem item);

    void RecordIncomingFromPhone(string? text, string? eventId = null);
    bool IsLastReceivedFromPhone(string? text);
    void RecordSentToPhone(string? text);
    bool IsLastSentToPhone(string? text);
    bool ShouldSuppressOutgoing(string? text);
}

public sealed class MobileClipboardService : IMobileClipboardService
{
    private const string LogCategory = "MOBILE_CLIPBOARD";
    private const int ClipboardOpenRetryCount = 3;
    private const int ClipboardOpenRetryDelayMs = 50;

    private readonly List<MobileClipboardItem> _history = new();
    private readonly object _lock = new();
    private readonly ISettingsService? _settingsService;
    private readonly ClipboardLoopGuard _loopGuard;
    private bool _isSyncEnabled;
    private string? _lastReceivedFromPhoneText;
    private string? _lastSentToPhoneText;

    public event Action<MobileClipboardItem>? ItemReceived;
    public event Action? HistoryCleared;
    public event Action<bool>? SyncStateChanged;

    public bool IsSyncEnabled
    {
        get
        {
            lock (_lock) return _isSyncEnabled;
        }
        set
        {
            SetSyncEnabled(value);
        }
    }

    public void SetSyncEnabled(bool enabled)
    {
        bool changed = false;
        lock (_lock)
        {
            if (_isSyncEnabled != enabled)
            {
                _isSyncEnabled = enabled;
                changed = true;
            }
        }

        if (changed)
        {
            _settingsService?.UpdateMobileClipboardSync(enabled);
            OrbitLogger.Info(LogCategory, $"Mobile clipboard sync state updated: Enabled = {enabled}");
            SyncStateChanged?.Invoke(enabled);
        }
    }

    public MobileClipboardService(ISettingsService? settingsService = null, ClipboardLoopGuard? loopGuard = null)
    {
        _settingsService = settingsService;
        _loopGuard = loopGuard ?? new ClipboardLoopGuard(
            persistencePath: System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ORBIT",
                "clipboard_loop_guard.json"));
        _isSyncEnabled = _settingsService?.CurrentSettings.MobileClipboardSyncEnabled ?? false;
        LoadHistoryFromDisk();
    }

    private static string GetHistoryFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = System.IO.Path.Combine(localAppData, "ORBIT");
        System.IO.Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, "clipboard_history.json");
    }

    private void LoadHistoryFromDisk()
    {
        try
        {
            var path = GetHistoryFilePath();
            if (!System.IO.File.Exists(path)) return;
            var json = System.IO.File.ReadAllText(path, System.Text.Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json)) return;
            var items = System.Text.Json.JsonSerializer.Deserialize<List<MobileClipboardItem>>(json);
            if (items != null)
            {
                lock (_lock)
                {
                    _history.Clear();
                    _history.AddRange(items.Take(50));
                }
                OrbitLogger.Info(LogCategory, $"Loaded {_history.Count} clipboard items from disk persistence.");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to load clipboard history from disk: {ex.Message}");
        }
    }

    private void SaveHistoryToDisk()
    {
        try
        {
            List<MobileClipboardItem> snapshot;
            lock (_lock)
            {
                snapshot = _history.ToList();
            }
            var path = GetHistoryFilePath();
            var json = System.Text.Json.JsonSerializer.Serialize(snapshot, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            System.IO.File.WriteAllText(path, json, System.Text.Encoding.UTF8);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to persist clipboard history to disk: {ex.Message}");
        }
    }

    public IReadOnlyList<MobileClipboardItem> GetHistory()
    {
        lock (_lock)
        {
            return _history.ToList();
        }
    }

    public void AddItem(MobileClipboardItem item)
    {
        if (item == null) return;
        if (string.IsNullOrEmpty(item.ContentHash))
        {
            item.ContentHash = MobileClipboardItem.ComputeHash(item.PreviewText);
        }

        lock (_lock)
        {
            // Deduplicate: check if item with identical ID or identical contentHash within 3s already exists
            var existingIdx = _history.FindIndex(h => h.Id == item.Id || (h.ContentHash == item.ContentHash && Math.Abs((h.Timestamp - item.Timestamp).TotalSeconds) < 3.0));
            if (existingIdx >= 0)
            {
                _history[existingIdx].Timestamp = item.Timestamp;
                SaveHistoryToDisk();
                return;
            }

            _history.Insert(0, item);
            if (_history.Count > 50)
            {
                _history.RemoveAt(_history.Count - 1);
            }
            SaveHistoryToDisk();
        }

        OrbitLogger.Info(LogCategory, $"Added clipboard item: {item.Type} (origin: {item.DeviceOrigin}, length: {item.PreviewText.Length})");
        ItemReceived?.Invoke(item);
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            _history.Clear();
            SaveHistoryToDisk();
        }

        OrbitLogger.Info(LogCategory, "Mobile clipboard history cleared.");
        HistoryCleared?.Invoke();
    }

    public void RecordIncomingFromPhone(string? text, string? eventId = null)
    {
        if (!string.IsNullOrEmpty(text))
        {
            _loopGuard.TryBeginRemoteApply(eventId ?? string.Empty, text);
        }
        lock (_lock)
        {
            _lastReceivedFromPhoneText = text;
        }
    }

    public bool IsLastReceivedFromPhone(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (_loopGuard.ShouldSuppressOutgoing(text)) return true;
        lock (_lock)
        {
            return string.Equals(_lastReceivedFromPhoneText, text, StringComparison.Ordinal);
        }
    }

    public void RecordSentToPhone(string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            _loopGuard.RecordOutgoingSent(text);
        }
        lock (_lock)
        {
            _lastSentToPhoneText = text;
        }
    }

    public bool IsLastSentToPhone(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (_loopGuard.ShouldSuppressOutgoing(text)) return true;
        lock (_lock)
        {
            return string.Equals(_lastSentToPhoneText, text, StringComparison.Ordinal);
        }
    }

    public bool ShouldSuppressOutgoing(string? text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        return _loopGuard.ShouldSuppressOutgoing(text);
    }

    public bool CopyToWindowsClipboard(MobileClipboardItem item)
    {
        if (item == null) return false;

        try
        {
            var app = Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                return app.Dispatcher.Invoke(() => SetClipboardInternal(item));
            }

            return SetClipboardInternal(item);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to copy item to Windows clipboard: {ex.Message}");
            return false;
        }
    }

    private bool SetClipboardInternal(MobileClipboardItem item)
    {
        string? textToSet = item.Type == MobileClipboardType.Url && !string.IsNullOrWhiteSpace(item.UrlContent)
            ? item.UrlContent
            : item.TextContent;

        if (string.IsNullOrWhiteSpace(textToSet))
            return false;

        for (int attempt = 0; attempt <= ClipboardOpenRetryCount; attempt++)
        {
            try
            {
                Clipboard.SetText(textToSet);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < ClipboardOpenRetryCount)
            {
                System.Threading.Thread.Sleep(ClipboardOpenRetryDelayMs);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Clipboard.SetText failed: {ex.Message}");
                return false;
            }
        }

        return false;
    }
}
