using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.DesktopAwareness;

/// <summary>
/// Read-only desktop awareness service combining active window detection,
/// bounded UI Automation inspection, focused element lookup, and screenshot capture.
/// </summary>
public sealed class DesktopAwarenessService : IDesktopAwarenessService
{
    private const string LogCategory = "DESKTOP_AWARENESS";

    private readonly IUiAutomationProvider _uiAutomation;
    private readonly IScreenCaptureProvider _screenCapture;
    private readonly DesktopAwarenessOptions _defaultOptions;

    public DesktopAwarenessService(
        IUiAutomationProvider uiAutomation,
        IScreenCaptureProvider screenCapture,
        DesktopAwarenessOptions? defaultOptions = null)
    {
        _uiAutomation = uiAutomation ?? throw new ArgumentNullException(nameof(uiAutomation));
        _screenCapture = screenCapture ?? throw new ArgumentNullException(nameof(screenCapture));
        _defaultOptions = defaultOptions ?? new DesktopAwarenessOptions();
    }

    public Task<ActiveWindowInfo?> GetActiveWindowAsync(CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return _uiAutomation.GetActiveWindow(_defaultOptions.ExcludeSelfProcess);
            },
            _defaultOptions.TimeoutMs,
            cancellationToken);
    }

    public Task<UIElementInfo?> GetFocusedElementAsync(CancellationToken cancellationToken = default)
    {
        return RunStaWithTimeoutAsync(
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return _uiAutomation.GetFocusedElement(_defaultOptions.ExcludePasswordFields);
            },
            _defaultOptions.TimeoutMs,
            cancellationToken);
    }

    public Task<IReadOnlyList<UIElementInfo>> EnumerateActiveWindowElementsAsync(
        DesktopAwarenessOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? _defaultOptions;
        return RunStaWithTimeoutAsync<IReadOnlyList<UIElementInfo>>(
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                var active = _uiAutomation.GetActiveWindow(opts.ExcludeSelfProcess);
                if (active == null || active.IsProtectedOrInaccessible)
                {
                    return Array.Empty<UIElementInfo>();
                }
                return _uiAutomation.EnumerateElements(
                    active.WindowHandle,
                    opts.MaxDepth,
                    opts.MaxElements,
                    opts.ExcludePasswordFields,
                    ct,
                    out _);
            },
            opts.TimeoutMs,
            cancellationToken);
    }

    public Task<DesktopScreenshot?> CaptureScreenshotAsync(CancellationToken cancellationToken = default)
    {
        return RunWithTimeoutAsync(
            ct => _screenCapture.CapturePrimaryScreen(ct),
            _defaultOptions.TimeoutMs,
            cancellationToken);
    }

    public async Task<DesktopSnapshot> CaptureSnapshotAsync(
        DesktopAwarenessOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? _defaultOptions;
        var warnings = new List<string>();
        bool isPartial = false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (opts.TimeoutMs > 0)
        {
            timeoutCts.CancelAfter(opts.TimeoutMs);
        }

        CancellationToken effectiveCt = timeoutCts.Token;

        ActiveWindowInfo? activeWindow = null;
        UIElementInfo? focusedElement = null;
        IReadOnlyList<UIElementInfo> elements = Array.Empty<UIElementInfo>();
        DesktopScreenshot? screenshot = null;

        try
        {
            var uiaTask = RunStaAsync(effectiveCt, ct =>
            {
                ct.ThrowIfCancellationRequested();
                var win = _uiAutomation.GetActiveWindow(opts.ExcludeSelfProcess);
                UIElementInfo? focused = null;
                IReadOnlyList<UIElementInfo> tree = Array.Empty<UIElementInfo>();
                bool truncated = false;

                if (win != null && !win.IsProtectedOrInaccessible)
                {
                    focused = _uiAutomation.GetFocusedElement(opts.ExcludePasswordFields);
                    tree = _uiAutomation.EnumerateElements(
                        win.WindowHandle,
                        opts.MaxDepth,
                        opts.MaxElements,
                        opts.ExcludePasswordFields,
                        ct,
                        out truncated);
                }

                return (win, focused, tree, truncated);
            });

            Task<DesktopScreenshot?> screenshotTask = opts.IncludeScreenshot
                ? Task.Run(() => _screenCapture.CapturePrimaryScreen(effectiveCt), effectiveCt)
                : Task.FromResult<DesktopScreenshot?>(null);

            try
            {
                var uiaResult = await uiaTask.ConfigureAwait(false);
                activeWindow = uiaResult.win;
                focusedElement = uiaResult.focused;
                elements = uiaResult.tree;

                if (activeWindow == null)
                {
                    warnings.Add("No eligible active window detected.");
                }
                else if (activeWindow.IsProtectedOrInaccessible)
                {
                    isPartial = true;
                    warnings.Add($"Active window '{activeWindow.ProcessName}' is protected or UIA-inaccessible.");
                }
                else if (uiaResult.truncated)
                {
                    isPartial = true;
                    warnings.Add($"UI element tree truncated at depth={opts.MaxDepth}, maxElements={opts.MaxElements}.");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                isPartial = true;
                warnings.Add($"UI Automation timed out after {opts.TimeoutMs}ms.");
                OrbitLogger.Warn(LogCategory, $"UIA snapshot timed out after {opts.TimeoutMs}ms.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                isPartial = true;
                warnings.Add($"UI Automation failed: {ex.Message}");
                OrbitLogger.Warn(LogCategory, $"UIA snapshot failed: {ex.Message}");
            }

            if (opts.IncludeScreenshot)
            {
                try
                {
                    screenshot = await screenshotTask.ConfigureAwait(false);
                    if (screenshot == null)
                    {
                        isPartial = true;
                        warnings.Add("Screenshot capture returned null.");
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    isPartial = true;
                    warnings.Add($"Screenshot capture timed out after {opts.TimeoutMs}ms.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    isPartial = true;
                    warnings.Add($"Screenshot capture failed: {ex.Message}");
                    OrbitLogger.Warn(LogCategory, $"Screenshot capture failed: {ex.Message}");
                }
            }
        }
        finally
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        OrbitLogger.Debug(
            LogCategory,
            $"Snapshot captured (window={activeWindow?.ProcessName ?? "none"}, elements={elements.Count}, screenshot={screenshot != null}, partial={isPartial}).");

        return new DesktopSnapshot(
            CapturedAtUtc: DateTime.UtcNow,
            ActiveWindow: activeWindow,
            FocusedElement: focusedElement,
            Elements: elements,
            Screenshot: screenshot,
            IsPartial: isPartial,
            Warnings: warnings);
    }

    private static async Task<T> RunWithTimeoutAsync<T>(
        Func<CancellationToken, T> work,
        int timeoutMs,
        CancellationToken externalCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        if (timeoutMs > 0) cts.CancelAfter(timeoutMs);
        return await Task.Run(() => work(cts.Token), cts.Token).ConfigureAwait(false);
    }

    private static async Task<T> RunStaWithTimeoutAsync<T>(
        Func<CancellationToken, T> work,
        int timeoutMs,
        CancellationToken externalCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        if (timeoutMs > 0) cts.CancelAfter(timeoutMs);
        return await RunStaAsync(cts.Token, work).ConfigureAwait(false);
    }

    private static Task<T> RunStaAsync<T>(CancellationToken ct, Func<CancellationToken, T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                T result = work(ct);
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken.IsCancellationRequested ? oce.CancellationToken : ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "OrbitDesktopAwareness-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task;
    }
}
