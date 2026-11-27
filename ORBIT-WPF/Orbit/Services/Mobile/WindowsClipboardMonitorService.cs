using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.Mobile.Firebase;

namespace Orbit.Services.Mobile;

public interface IWindowsClipboardMonitorService : IDisposable
{
    void Initialize(IntPtr hwnd);
    void OnClipboardUpdate();
    Task ProcessClipboardUpdateAsync(CancellationToken ct = default);
    Task PushToConnectedMobileAsync(MobileClipboardItem item);
}

public sealed class WindowsClipboardMonitorService : IWindowsClipboardMonitorService
{
    private const string LogCategory = "WINDOWS_CLIPBOARD_MONITOR";
    public const int WM_CLIPBOARDUPDATE = 0x031D;
    public const int MaxReadRetries = 3;
    public const int RetryDelayMs = 50;
    public const int DefaultDebounceMs = 250;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private readonly IMobileClipboardService _clipboardService;
    private readonly IMobileConnectionManager _connectionManager;
    private readonly IFirebaseRemoteSyncService? _firebaseRemoteSyncService;
    private readonly IPairedDeviceRepository? _deviceRepository;
    private readonly IWindowsDeviceIdentityService? _deviceIdentity;
    private readonly HttpClient _httpClient;
    private readonly Func<string?>? _clipboardTextReader;
    private readonly Func<MobileClipboardItem, Task>? _pushHandler;
    private readonly int _debounceMs;
    private readonly object _debounceLock = new();

    private CancellationTokenSource? _debounceCts;
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isListening;
    private bool _disposed;

    public WindowsClipboardMonitorService(
        IMobileClipboardService clipboardService,
        IMobileConnectionManager connectionManager,
        IFirebaseRemoteSyncService? firebaseRemoteSyncService = null,
        IPairedDeviceRepository? deviceRepository = null,
        IWindowsDeviceIdentityService? deviceIdentity = null,
        Func<string?>? clipboardTextReader = null,
        Func<MobileClipboardItem, Task>? pushHandler = null,
        int debounceMs = DefaultDebounceMs)
    {
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _firebaseRemoteSyncService = firebaseRemoteSyncService;
        _deviceRepository = deviceRepository;
        _deviceIdentity = deviceIdentity;
        _clipboardTextReader = clipboardTextReader;
        _pushHandler = pushHandler;
        _debounceMs = Math.Max(0, debounceMs);
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    }

    public void Initialize(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        _hwnd = hwnd;

        try
        {
            if (!_isListening)
            {
                bool success = AddClipboardFormatListener(_hwnd);
                _isListening = success;
                OrbitLogger.Info(LogCategory, $"AddClipboardFormatListener registered on HWND 0x{_hwnd.ToInt64():X}. Success = {success}");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to register AddClipboardFormatListener: {ex.Message}");
        }
    }

    /// <summary>
    /// Non-blocking WM_CLIPBOARDUPDATE handler. Debounces rapid updates on a background task.
    /// </summary>
    public void OnClipboardUpdate()
    {
        if (_disposed || !_clipboardService.IsSyncEnabled)
            return;

        CancellationToken ct;
        lock (_debounceLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            ct = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (_debounceMs > 0)
                {
                    await Task.Delay(_debounceMs, ct).ConfigureAwait(false);
                }
                await ProcessClipboardUpdateAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Coalesced by a newer clipboard update or disposed.
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error in debounced clipboard update: {ex.Message}");
            }
        }, ct);
    }

    public async Task ProcessClipboardUpdateAsync(CancellationToken ct = default)
    {
        if (_disposed || ct.IsCancellationRequested || !_clipboardService.IsSyncEnabled)
            return;

        string? text = await ReadClipboardTextWithRetryAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(text))
            return;

        if (!ClipboardCrypto.IsValidPlaintextSize(text, out int byteCount))
        {
            OrbitLogger.Warn(LogCategory, $"Ignored Windows clipboard update: payload size {byteCount} bytes exceeds {ClipboardCrypto.MaxPayloadBytes}-byte limit.");
            return;
        }

        if (_clipboardService.ShouldSuppressOutgoing(text) ||
            _clipboardService.IsLastReceivedFromPhone(text) ||
            _clipboardService.IsLastSentToPhone(text))
        {
            OrbitLogger.Debug(LogCategory, "Suppressed outgoing Windows clipboard update (echo/duplicate prevention).");
            return;
        }

        _clipboardService.RecordSentToPhone(text);

        bool isUrl = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        var item = new MobileClipboardItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = isUrl ? MobileClipboardType.Url : MobileClipboardType.Text,
            TextContent = text,
            UrlContent = isUrl ? text : null,
            Timestamp = DateTime.UtcNow,
            DeviceOrigin = "Windows",
            ContentHash = MobileClipboardItem.ComputeHash(text)
        };

        _clipboardService.AddItem(item);
        OrbitLogger.Info(LogCategory, $"Windows clipboard event ready: id={item.Id}, bytes={byteCount}");

        if (_pushHandler != null)
        {
            await _pushHandler(item).ConfigureAwait(false);
        }
        else if (_connectionManager.ConnectionState == MobileConnectionState.Connected &&
                 _connectionManager.ActiveDevice?.IsOnline == true)
        {
            await PushToConnectedMobileAsync(item).ConfigureAwait(false);
        }
        else
        {
            await PushViaFirebaseFallbackAsync(item, ct).ConfigureAwait(false);
        }
    }

    private async Task PushViaFirebaseFallbackAsync(MobileClipboardItem item, CancellationToken ct)
    {
        if (_firebaseRemoteSyncService == null) return;

        var device = _connectionManager.ActiveDevice ?? _deviceRepository?.GetPairedDevices().FirstOrDefault();
        if (device == null ||
            string.IsNullOrWhiteSpace(device.RemoteLinkId) ||
            string.IsNullOrWhiteSpace(device.RemoteSharedSecret) ||
            string.IsNullOrWhiteSpace(item.TextContent))
        {
            return;
        }

        string winDeviceId = _deviceIdentity?.GetIdentity().DeviceId ?? Environment.MachineName;
        var envelope = ClipboardCrypto.EncryptAndSign(
            device.RemoteSharedSecret,
            device.RemoteLinkId,
            winDeviceId,
            device.DeviceId,
            item.TextContent,
            eventId: item.Id,
            issuedAtMs: new DateTimeOffset(item.Timestamp).ToUnixTimeMilliseconds());
        envelope.TargetUid = device.RemoteFirebaseUid ?? string.Empty;

        await _firebaseRemoteSyncService.SendClipboardEnvelopeAsync(envelope, ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadClipboardTextWithRetryAsync(CancellationToken ct = default)
    {
        for (int attempt = 0; attempt <= MaxReadRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (_clipboardTextReader != null)
                {
                    return _clipboardTextReader();
                }

                var app = Application.Current;
                if (app != null && !app.Dispatcher.CheckAccess())
                {
                    return await app.Dispatcher.InvokeAsync(ReadSystemClipboardText).Task.ConfigureAwait(false);
                }

                return ReadSystemClipboardText();
            }
            catch (COMException ex) when (attempt < MaxReadRetries)
            {
                OrbitLogger.Debug(LogCategory, $"Clipboard read locked (HRESULT=0x{ex.HResult:X8}), retry {attempt + 1}/{MaxReadRetries}...");
                await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Clipboard read failed: {ex.Message}");
                return null;
            }
        }

        return null;
    }

    private static string? ReadSystemClipboardText()
    {
        if (!System.Windows.Clipboard.ContainsText())
            return null;
        return System.Windows.Clipboard.GetText();
    }

    public async Task PushToConnectedMobileAsync(MobileClipboardItem item)
    {
        try
        {
            var device = _connectionManager.ActiveDevice;
            if (device == null || !device.IsOnline || string.IsNullOrWhiteSpace(device.IpAddress))
            {
                OrbitLogger.Debug(LogCategory, "No active/online mobile device with IP to receive clipboard push.");
                return;
            }

            int port = device.ReceiverPort > 0 ? device.ReceiverPort : 8768;
            string url = $"http://{device.IpAddress}:{port}/api/mobile/clipboard/from-windows";

            var payload = new
            {
                id = item.Id,
                type = item.Type.ToString(),
                textContent = item.TextContent,
                urlContent = item.UrlContent,
                timestamp = new DateTimeOffset(item.Timestamp).ToUnixTimeMilliseconds(),
                deviceOrigin = "Windows",
                contentHash = item.ContentHash
            };

            string json = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrWhiteSpace(device.AuthToken))
            {
                request.Headers.Add("Authorization", $"Bearer {device.AuthToken}");
            }

            var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                OrbitLogger.Info(LogCategory, $"Pushed clipboard event id={item.Id} to phone (HTTP {response.StatusCode})");
            }
            else
            {
                OrbitLogger.Warn(LogCategory, $"Phone returned HTTP {response.StatusCode} on clipboard push id={item.Id}");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to push clipboard event id={item.Id}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_debounceLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }

        if (_isListening && _hwnd != IntPtr.Zero)
        {
            try
            {
                RemoveClipboardFormatListener(_hwnd);
                _isListening = false;
                OrbitLogger.Info(LogCategory, "RemoveClipboardFormatListener unhooked successfully.");
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error in RemoveClipboardFormatListener: {ex.Message}");
            }
        }
        _httpClient.Dispose();
    }
}
