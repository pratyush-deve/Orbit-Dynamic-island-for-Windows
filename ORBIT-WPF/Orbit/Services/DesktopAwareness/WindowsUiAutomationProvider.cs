using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using Orbit.Core;
using Orbit.Platform.Windows;

namespace Orbit.Services.DesktopAwareness;

/// <summary>
/// Native Windows UI Automation provider using Win32 window inspection and
/// bounded TreeWalker.ControlViewWalker traversal.
/// </summary>
public sealed class WindowsUiAutomationProvider : IUiAutomationProvider
{
    private const string LogCategory = "DESKTOP_AWARENESS_UIA";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    public ActiveWindowInfo? GetActiveWindow(bool excludeSelfProcess)
    {
        IntPtr hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint rawPid);
        int pid = unchecked((int)rawPid);
        if (pid <= 0) return null;

        if (excludeSelfProcess && pid == Environment.ProcessId)
        {
            return null;
        }

        string title = ReadWindowTitle(hwnd);
        string className = ReadWindowClass(hwnd);
        string processName = ReadProcessName(pid);
        bool isVisible = NativeMethods.IsWindowVisible(hwnd);
        bool isEnabled = IsWindowEnabled(hwnd);
        bool isMinimized = NativeMethods.IsIconic(hwnd);

        var bounds = GetWindowRect(hwnd, out var rect)
            ? new DesktopBoundingRect(
                rect.Left,
                rect.Top,
                Math.Max(0, rect.Right - rect.Left),
                Math.Max(0, rect.Bottom - rect.Top))
            : new DesktopBoundingRect(0, 0, 0, 0);

        bool isProtected = false;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) isProtected = true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or ElementNotAvailableException)
        {
            isProtected = true;
            OrbitLogger.Debug(LogCategory, $"Active window handle 0x{hwnd.ToInt64():X} is UIA-restricted: {ex.Message}");
        }

        return new ActiveWindowInfo(
            WindowHandle: hwnd.ToInt64(),
            Title: title,
            ProcessId: pid,
            ProcessName: processName,
            ClassName: className,
            Bounds: bounds,
            IsVisible: isVisible,
            IsEnabled: isEnabled,
            IsMinimized: isMinimized,
            IsProtectedOrInaccessible: isProtected);
    }

    public UIElementInfo? GetFocusedElement(bool excludePasswordFields)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null) return null;

            var current = focused.Current;
            if (excludePasswordFields && current.IsPassword)
            {
                return null;
            }

            return MapElement(focused, current, depth: 0);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            OrbitLogger.Debug(LogCategory, $"Focused element inaccessible: {ex.Message}");
            return null;
        }
    }

    public IReadOnlyList<UIElementInfo> EnumerateElements(
        long windowHandle,
        int maxDepth,
        int maxElements,
        bool excludePasswordFields,
        CancellationToken cancellationToken,
        out bool truncated)
    {
        truncated = false;
        if (windowHandle == 0 || maxDepth <= 0 || maxElements <= 0)
        {
            return Array.Empty<UIElementInfo>();
        }

        var results = new List<UIElementInfo>(Math.Min(maxElements, 64));
        try
        {
            var root = AutomationElement.FromHandle(new IntPtr(windowHandle));
            if (root == null) return results;

            var cache = CreateCacheRequest();
            var walker = TreeWalker.ControlViewWalker;
            bool localTruncated = false;

            void Visit(AutomationElement parent, int depth)
            {
                if (cancellationToken.IsCancellationRequested || localTruncated)
                {
                    localTruncated = true;
                    return;
                }

                if (depth > maxDepth)
                {
                    localTruncated = true;
                    return;
                }

                AutomationElement? child;
                try
                {
                    child = walker.GetFirstChild(parent, cache);
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or UnauthorizedAccessException or COMException or InvalidOperationException)
                {
                    return;
                }

                while (child != null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        localTruncated = true;
                        return;
                    }

                    if (results.Count >= maxElements)
                    {
                        localTruncated = true;
                        return;
                    }

                    try
                    {
                        var info = child.Cached;
                        if (!(excludePasswordFields && info.IsPassword))
                        {
                            results.Add(MapElement(child, info, depth));
                            if (depth < maxDepth && results.Count < maxElements)
                            {
                                Visit(child, depth + 1);
                            }
                            else if (depth >= maxDepth)
                            {
                                // Check if there are deeper children so caller knows tree was depth-capped
                                try
                                {
                                    if (walker.GetFirstChild(child) != null)
                                    {
                                        localTruncated = true;
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is ElementNotAvailableException or UnauthorizedAccessException or COMException or InvalidOperationException)
                    {
                        // Skip transient or protected child elements
                    }

                    try
                    {
                        child = walker.GetNextSibling(child, cache);
                    }
                    catch (Exception ex) when (ex is ElementNotAvailableException or UnauthorizedAccessException or COMException or InvalidOperationException)
                    {
                        break;
                    }
                }
            }

            Visit(root, 1);
            truncated = localTruncated;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            OrbitLogger.Debug(LogCategory, $"UIA tree enumeration failed for handle 0x{windowHandle:X}: {ex.Message}");
        }

        return results;
    }

    private static CacheRequest CreateCacheRequest()
    {
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        return cache;
    }

    private static UIElementInfo MapElement(
        AutomationElement element,
        AutomationElement.AutomationElementInformation info,
        int depth)
    {
        Rect rect = info.BoundingRectangle;
        var bounds = rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height)
            ? new DesktopBoundingRect(0, 0, 0, 0)
            : new DesktopBoundingRect(rect.X, rect.Y, rect.Width, rect.Height);

        var patterns = new List<string>();
        try
        {
            foreach (var p in element.GetSupportedPatterns())
            {
                if (!string.IsNullOrWhiteSpace(p.ProgrammaticName))
                {
                    patterns.Add(p.ProgrammaticName);
                }
            }
        }
        catch { }

        return new UIElementInfo(
            Name: info.Name ?? string.Empty,
            AutomationId: info.AutomationId ?? string.Empty,
            ControlType: info.ControlType?.ProgrammaticName ?? "ControlType.Unknown",
            ClassName: info.ClassName ?? string.Empty,
            BoundingRectangle: bounds,
            IsEnabled: info.IsEnabled,
            IsOffscreen: info.IsOffscreen,
            SupportedPatterns: patterns,
            Depth: depth);
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        int len = NativeMethods.GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        _ = NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ReadWindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        _ = NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ReadProcessName(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
