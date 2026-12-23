using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32;
using Orbit.Core;
using Orbit.Platform.Windows;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public sealed record InstalledAppInfo(
    string AppId,
    string Name,
    string ExecutablePath,
    string Source);

public sealed record OpenWindowInfo(
    long WindowHandle,
    string Title,
    int ProcessId,
    string ProcessName,
    string ClassName,
    DesktopBoundingRect Bounds,
    bool IsMinimized,
    bool IsVisible);

public sealed record LaunchAppResult(
    bool Success,
    string AppName,
    int ProcessId,
    long WindowHandle,
    string WindowTitle,
    bool AlreadyRunning,
    string Message);

public sealed record FocusWindowResult(
    bool Success,
    long WindowHandle,
    string WindowTitle,
    string ProcessName,
    string Message);

public interface IDesktopAppService
{
    IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? query = null, int limit = 50);
    IReadOnlyList<OpenWindowInfo> ListOpenWindows(bool includeMinimized = true, bool excludeSelfProcess = true);
    Task<LaunchAppResult> LaunchAppAsync(string appNameOrId, CancellationToken cancellationToken = default);
    FocusWindowResult FocusWindow(long? windowHandle = null, string? titleOrProcessQuery = null);

    Task<LaunchAppResult> LaunchBestActualAppAsync(
        string primaryQuery,
        string? fallbackQuery = null,
        CancellationToken cancellationToken = default)
        => LaunchAppAsync(primaryQuery, cancellationToken);
}

/// <summary>
/// Native Windows application discovery, safe allowlisted launching, and window focusing.
/// Discovers apps from Start Menu shortcuts, Registry App Paths, and Windows system apps.
/// Never accepts arbitrary shell commands from the AI.
/// </summary>
public sealed class DesktopAppService : IDesktopAppService
{
    private const string LogCategory = "DESKTOP_APP_SERVICE";

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private static readonly (string Name, string Exe)[] BuiltInWindowsApps =
    [
        ("Notepad", "notepad.exe"),
        ("Calculator", "calc.exe"),
        ("Paint", "mspaint.exe"),
        ("File Explorer", "explorer.exe"),
        ("Command Prompt", "cmd.exe"),
        ("Task Manager", "taskmgr.exe"),
        ("Snipping Tool", "SnippingTool.exe"),
        ("Camera", "microsoft.windows.camera:"),
        ("Settings", "ms-settings:"),
        ("Photos", "ms-photos:")
    ];

    private readonly object _cacheLock = new();
    private List<InstalledAppInfo>? _cachedApps;
    private DateTime _cacheTimestampUtc;

    public IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? query = null, int limit = 50)
    {
        limit = Math.Clamp(limit, 1, 200);
        var all = GetOrBuildAppCatalog();

        IEnumerable<InstalledAppInfo> filtered = all;
        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            filtered = all.Where(a =>
                a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.AppId.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return filtered.Take(limit).ToList();
    }

    public IReadOnlyList<OpenWindowInfo> ListOpenWindows(bool includeMinimized = true, bool excludeSelfProcess = true)
    {
        var list = new List<OpenWindowInfo>();
        int selfPid = Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd)) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint rawPid);
            int pid = unchecked((int)rawPid);
            if (pid <= 0 || (excludeSelfProcess && pid == selfPid)) return true;

            bool isMinimized = NativeMethods.IsIconic(hwnd);
            if (!includeMinimized && isMinimized) return true;

            string title = ReadTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            string cls = ReadClass(hwnd);
            string procName = ReadProcessName(pid);
            var bounds = GetWindowRect(hwnd, out var r)
                ? new DesktopBoundingRect(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top))
                : new DesktopBoundingRect(0, 0, 0, 0);

            list.Add(new OpenWindowInfo(
                WindowHandle: hwnd.ToInt64(),
                Title: title,
                ProcessId: pid,
                ProcessName: procName,
                ClassName: cls,
                Bounds: bounds,
                IsMinimized: isMinimized,
                IsVisible: true));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public async Task<LaunchAppResult> LaunchAppAsync(string appNameOrId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(appNameOrId))
        {
            return new LaunchAppResult(false, "", 0, 0, "", false, "Application name is required.");
        }

        var app = ResolveApp(appNameOrId);
        if (app == null)
        {
            return new LaunchAppResult(false, appNameOrId, 0, 0, "", false, $"Application '{appNameOrId}' was not found in installed Windows applications.");
        }

        // Check if an instance is already open and focusable
        string exeBase = Path.GetFileNameWithoutExtension(app.ExecutablePath);
        var existing = ListOpenWindows(includeMinimized: true, excludeSelfProcess: true)
            .FirstOrDefault(w =>
                w.ProcessName.Equals(exeBase, StringComparison.OrdinalIgnoreCase) ||
                w.Title.Contains(app.Name, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            var focused = FocusWindow(existing.WindowHandle);
            if (focused.Success)
            {
                return new LaunchAppResult(
                    Success: true,
                    AppName: app.Name,
                    ProcessId: existing.ProcessId,
                    WindowHandle: existing.WindowHandle,
                    WindowTitle: existing.Title,
                    AlreadyRunning: true,
                    Message: $"Focused already-running '{app.Name}' window.");
            }
        }

        try
        {
            var beforeHandles = ListOpenWindows(includeMinimized: true, excludeSelfProcess: true)
                .Select(w => w.WindowHandle)
                .ToHashSet();

            ProcessStartInfo psi;
            if (app.ExecutablePath.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                psi = new ProcessStartInfo("explorer.exe", app.ExecutablePath) { UseShellExecute = true };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = app.ExecutablePath,
                    UseShellExecute = true
                };
            }

            using var proc = Process.Start(psi);
            int launchedPid = proc?.Id ?? 0;

            // Wait up to 4.5 seconds for the new window to appear (handles UWP/Store apps like Camera/Notepad/Calc too)
            OpenWindowInfo? newWindow = null;
            var deadline = DateTime.UtcNow.AddMilliseconds(4500);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var windows = ListOpenWindows(includeMinimized: true, excludeSelfProcess: true);
                newWindow = windows.FirstOrDefault(w =>
                    !beforeHandles.Contains(w.WindowHandle) ||
                    (launchedPid > 0 && w.ProcessId == launchedPid) ||
                    (!string.IsNullOrWhiteSpace(exeBase) && w.ProcessName.Equals(exeBase, StringComparison.OrdinalIgnoreCase)) ||
                    w.Title.Contains(app.Name, StringComparison.OrdinalIgnoreCase));

                if (newWindow != null) break;
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }

            if (newWindow == null && app.ExecutablePath.Contains(':'))
            {
                // Protocol/AppsFolder activation succeeded via Shell even if UWP frame took longer to enumerate
                return new LaunchAppResult(
                    Success: true,
                    AppName: app.Name,
                    ProcessId: launchedPid,
                    WindowHandle: 0,
                    WindowTitle: app.Name,
                    AlreadyRunning: false,
                    Message: $"Launched '{app.Name}'.");
            }

            if (newWindow == null)
            {
                return new LaunchAppResult(
                    Success: false,
                    AppName: app.Name,
                    ProcessId: launchedPid,
                    WindowHandle: 0,
                    WindowTitle: string.Empty,
                    AlreadyRunning: false,
                    Message: $"Launched '{app.Name}', but no visible window appeared within timeout.");
            }

            FocusWindow(newWindow.WindowHandle);
            if (ShouldApplyColdStartSettleDelay(app.Name, app.ExecutablePath, newWindow.ClassName))
            {
                OrbitLogger.Info(LogCategory, $"Applying 550ms cold-start settle delay for Electron/WebView2 app '{app.Name}'.");
                await Task.Delay(550, cancellationToken).ConfigureAwait(false);
            }
            OrbitLogger.Info(LogCategory, $"Launched '{app.Name}' (PID={newWindow.ProcessId}, HWND=0x{newWindow.WindowHandle:X}).");
            return new LaunchAppResult(
                Success: true,
                AppName: app.Name,
                ProcessId: newWindow.ProcessId,
                WindowHandle: newWindow.WindowHandle,
                WindowTitle: newWindow.Title,
                AlreadyRunning: false,
                Message: $"Launched '{app.Name}' and verified window '{newWindow.Title}'.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to launch '{app.Name}': {ex.Message}");
            return new LaunchAppResult(false, app.Name, 0, 0, "", false, $"Failed to launch '{app.Name}': {ex.Message}");
        }
    }

    internal static bool ShouldApplyColdStartSettleDelay(string appName, string executablePath, string? windowClassName = null)
    {
        string combined = $"{appName} {executablePath}".ToLowerInvariant();
        if (combined.Contains("shell:appsfolder\\", StringComparison.Ordinal))
        {
            return true;
        }

        string[] heavyApps =
        {
            "whatsapp", "discord", "slack", "teams", "ms-teams", "spotify",
            "vscode", "visual studio code", "\\code.exe", "cursor", "windsurf",
            "notion", "telegram", "signal", "chrome", "msedge"
        };
        foreach (var token in heavyApps)
        {
            if (combined.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(windowClassName))
        {
            string cls = windowClassName.ToLowerInvariant();
            if (cls.Contains("chrome_widgetwin") || cls.Contains("winuidesktopwin32") || cls.Contains("applicationframewindow"))
            {
                return true;
            }
        }

        return false;
    }

    public FocusWindowResult FocusWindow(long? windowHandle = null, string? titleOrProcessQuery = null)
    {
        OpenWindowInfo? target = null;
        var open = ListOpenWindows(includeMinimized: true, excludeSelfProcess: true);

        if (windowHandle.HasValue && windowHandle.Value != 0)
        {
            target = open.FirstOrDefault(w => w.WindowHandle == windowHandle.Value);
        }

        if (target == null && !string.IsNullOrWhiteSpace(titleOrProcessQuery))
        {
            string q = titleOrProcessQuery.Trim();
            target = open.FirstOrDefault(w =>
                w.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Equals(q, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        if (target == null)
        {
            return new FocusWindowResult(false, windowHandle ?? 0, "", "", "Target window was not found among open windows.");
        }

        var hwnd = new IntPtr(target.WindowHandle);
        if (NativeMethods.IsIconic(hwnd))
        {
            ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        uint curThread = GetCurrentThreadId();
        bool attached = false;

        try
        {
            if (fgThread != 0 && fgThread != curThread)
            {
                attached = AttachThreadInput(curThread, fgThread, true);
            }

            // Force window in front of Z-order on Windows 11 even whenForegroundLockTimeout blocks background focus
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(curThread, fgThread, false);
            }
        }

        bool isNowForeground = NativeMethods.GetForegroundWindow() == hwnd;
        return new FocusWindowResult(
            Success: isNowForeground,
            WindowHandle: target.WindowHandle,
            WindowTitle: target.Title,
            ProcessName: target.ProcessName,
            Message: isNowForeground
                ? $"Focused window '{target.Title}' ({target.ProcessName})."
                : $"Attempted to focus '{target.Title}', but Windows did not grant foreground focus.");
    }

    private InstalledAppInfo? ResolveApp(string query)
    {
        string q = query.Trim();
        var apps = GetOrBuildAppCatalog();

        return apps.FirstOrDefault(a => a.AppId.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? apps.FirstOrDefault(a => a.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? apps.FirstOrDefault(a => Path.GetFileNameWithoutExtension(a.ExecutablePath).Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? apps.FirstOrDefault(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private List<InstalledAppInfo> GetOrBuildAppCatalog()
    {
        lock (_cacheLock)
        {
            if (_cachedApps != null && (DateTime.UtcNow - _cacheTimestampUtc).TotalMinutes < 5)
            {
                return _cachedApps;
            }

            var results = new List<InstalledAppInfo>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Built-in Windows apps & UWP protocol targets
            string sysDir = Environment.SystemDirectory;
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (var (name, exe) in BuiltInWindowsApps)
            {
                if (exe.Contains(':') && !Path.IsPathRooted(exe))
                {
                    if (seenNames.Add(name))
                    {
                        results.Add(new InstalledAppInfo(
                            AppId: name.ToLowerInvariant().Replace(' ', '_'),
                            Name: name,
                            ExecutablePath: exe,
                            Source: "WindowsProtocol"));
                    }
                    continue;
                }

                string candidate = File.Exists(Path.Combine(sysDir, exe))
                    ? Path.Combine(sysDir, exe)
                    : Path.Combine(winDir, exe);
                if (File.Exists(candidate) && seenNames.Add(name))
                {
                    results.Add(new InstalledAppInfo(
                        AppId: Path.GetFileNameWithoutExtension(exe).ToLowerInvariant(),
                        Name: name,
                        ExecutablePath: candidate,
                        Source: "WindowsSystem"));
                }
            }

            // 2. Registry App Paths
            ScanAppPathsRegistry(Registry.LocalMachine, results, seenNames);
            ScanAppPathsRegistry(Registry.CurrentUser, results, seenNames);

            // 3. Start Menu .lnk shortcuts
            ScanStartMenuFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), results, seenNames);
            ScanStartMenuFolder(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), results, seenNames);

            // 4. Windows 11 shell:AppsFolder (discovers all Store / MSIX / UWP / Win32 apps)
            ScanShellAppsFolder(results, seenNames);

            _cachedApps = results.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _cacheTimestampUtc = DateTime.UtcNow;
            return _cachedApps;
        }
    }

    private static void ScanAppPathsRegistry(RegistryKey root, List<InstalledAppInfo> results, HashSet<string> seenNames)
    {
        try
        {
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
            if (key == null) return;
            foreach (string subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName);
                    string? rawPath = sub?.GetValue(null)?.ToString()?.Trim('"');
                    if (string.IsNullOrWhiteSpace(rawPath)) continue;
                    string expanded = Environment.ExpandEnvironmentVariables(rawPath);
                    if (!File.Exists(expanded)) continue;
                    string appName = Path.GetFileNameWithoutExtension(subName);
                    if (seenNames.Add(appName))
                    {
                        results.Add(new InstalledAppInfo(appName.ToLowerInvariant(), appName, expanded, "RegistryAppPaths"));
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ScanStartMenuFolder(string startMenuRoot, List<InstalledAppInfo> results, HashSet<string> seenNames)
    {
        if (string.IsNullOrWhiteSpace(startMenuRoot)) return;
        string programsDir = Path.Combine(startMenuRoot, "Programs");
        if (!Directory.Exists(programsDir)) return;

        try
        {
            foreach (string lnk in Directory.EnumerateFiles(programsDir, "*.lnk", SearchOption.AllDirectories))
            {
                string name = Path.GetFileNameWithoutExtension(lnk);
                if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                if (seenNames.Add(name))
                {
                    results.Add(new InstalledAppInfo(
                        AppId: name.ToLowerInvariant().Replace(' ', '_'),
                        Name: name,
                        ExecutablePath: lnk,
                        Source: "StartMenu"));
                }
            }
        }
        catch { }
    }

    private static void ScanShellAppsFolder(List<InstalledAppInfo> results, HashSet<string> seenNames)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return;

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return;

            dynamic? folder = shell.NameSpace("shell:AppsFolder");
            if (folder == null) return;

            foreach (dynamic item in folder.Items())
            {
                try
                {
                    string? name = (item?.Name as string)?.Trim();
                    string? path = (item?.Path as string)?.Trim();
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                    if (IsWebsiteOrUninstaller(name, path)) continue;

                    if (seenNames.Add(name))
                    {
                        results.Add(new InstalledAppInfo(
                            AppId: name.ToLowerInvariant().Replace(' ', '_'),
                            Name: name,
                            ExecutablePath: $"shell:AppsFolder\\{path}",
                            Source: "AppsFolder"));
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"shell:AppsFolder scan skipped: {ex.Message}");
        }
    }

    internal static bool IsWebsiteOrUninstaller(string name, string executableOrUri)
    {
        if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase)) return true;
        if (executableOrUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            executableOrUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            executableOrUri.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    public async Task<LaunchAppResult> LaunchBestActualAppAsync(
        string primaryQuery,
        string? fallbackQuery = null,
        CancellationToken cancellationToken = default)
    {
        string q1 = primaryQuery?.Trim() ?? string.Empty;
        string q2 = fallbackQuery?.Trim() ?? string.Empty;

        var best1 = FindHighestSimilarityActualApp(q1);
        var best2 = !string.IsNullOrWhiteSpace(q2) && !q2.Equals(q1, StringComparison.OrdinalIgnoreCase)
            ? FindHighestSimilarityActualApp(q2)
            : (App: null, Score: 0.0);

        var chosen = best1.Score >= best2.Score ? best1 : best2;
        if (chosen.App != null && chosen.Score >= 0.75)
        {
            OrbitLogger.Info(LogCategory, $"Highest-similarity actual app match: '{chosen.App.Name}' (score={chosen.Score:F2}, source={chosen.App.Source}).");
            return await LaunchAppAsync(chosen.App.Name, cancellationToken).ConfigureAwait(false);
        }

        // Fallback: open Windows Search, type the spell-checked app name, and launch the 1st actual App result (never a website!)
        string searchQuery = !string.IsNullOrWhiteSpace(q1) ? q1 : q2;
        if (string.IsNullOrWhiteSpace(searchQuery))
        {
            return new LaunchAppResult(false, string.Empty, 0, 0, string.Empty, false, "No app name provided.");
        }

        return await LaunchViaWindowsSearchAppOnlyAsync(searchQuery, cancellationToken).ConfigureAwait(false);
    }

    internal (InstalledAppInfo? App, double Score) FindHighestSimilarityActualApp(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return (null, 0.0);
        string clean = query.Trim().ToLowerInvariant();
        var catalog = GetOrBuildAppCatalog();

        InstalledAppInfo? best = null;
        double bestScore = 0.0;

        foreach (var app in catalog)
        {
            if (IsWebsiteOrUninstaller(app.Name, app.ExecutablePath)) continue;

            double sName = ComputeSimilarity(clean, app.Name.ToLowerInvariant());
            double sId = ComputeSimilarity(clean, app.AppId.Replace('_', ' ').ToLowerInvariant());
            double score = Math.Max(sName, sId);

            if (score > bestScore)
            {
                bestScore = score;
                best = app;
            }
        }

        return (best, bestScore);
    }

    internal static double ComputeSimilarity(string query, string candidate)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(candidate)) return 0.0;
        if (query == candidate) return 1.0;

        if (candidate.StartsWith(query + " ", StringComparison.Ordinal) ||
            candidate.EndsWith(" " + query, StringComparison.Ordinal))
        {
            return 0.92;
        }

        // Compare against full candidate AND individual words of multi-word app names (e.g. "chrome" vs "google chrome")
        int fullDist = EditDistance(query, candidate);
        double best = 1.0 - ((double)fullDist / Math.Max(query.Length, candidate.Length));

        if (candidate.Contains(' ') && !query.Contains(' '))
        {
            foreach (string word in candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Length < 3) continue;
                int wd = EditDistance(query, word);
                double ws = (1.0 - ((double)wd / Math.Max(query.Length, word.Length))) * 0.94;
                if (ws > best) best = ws;
            }
        }

        return Math.Clamp(best, 0.0, 1.0);
    }

    private static int EditDistance(string s, string t)
    {
        int n = s.Length, m = t.Length;
        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            }
        }
        return d[n, m];
    }

    private async Task<LaunchAppResult> LaunchViaWindowsSearchAppOnlyAsync(string searchQuery, CancellationToken ct)
    {
        OrbitLogger.Info(LogCategory, $"Opening Windows Search fallback for actual app: '{searchQuery}'");
        var sim = new WindowsInputSimulator();

        try
        {
            // Open Windows Search: Win + S
            UserTakeoverMonitor.RecordAllowedTriggerActivity();
            sim.KeyDown(0x5B);
            sim.KeyDown(0x53);
            sim.KeyUp(0x53);
            sim.KeyUp(0x5B);

            await Task.Delay(320, ct).ConfigureAwait(false);

            // Type app name
            foreach (char ch in searchQuery)
            {
                ct.ThrowIfCancellationRequested();
                UserTakeoverMonitor.RecordAllowedTriggerActivity();
                sim.TypeUnicodeChar(ch);
                await Task.Delay(14, ct).ConfigureAwait(false);
            }

            await Task.Delay(650, ct).ConfigureAwait(false);

            // Inspect Windows Search UIA tree on STA thread to find 1st ACTUAL APP (not a website!)
            string? invokedAppName = await InspectAndInvokeFirstSearchAppOnStaAsync(searchQuery, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(invokedAppName))
            {
                OrbitLogger.Info(LogCategory, $"Windows Search launched actual app: '{invokedAppName}'.");
                return new LaunchAppResult(true, invokedAppName, 0, 0, invokedAppName, false, $"Opened {invokedAppName}");
            }

            // No actual app matched (only web results or nothing) -> close Windows Search cleanly with Escape
            UserTakeoverMonitor.RecordAllowedTriggerActivity();
            sim.KeyDown(0x1B);
            sim.KeyUp(0x1B);
            return new LaunchAppResult(false, searchQuery, 0, 0, string.Empty, false, $"App '{searchQuery}' doesn't exist.");
        }
        finally
        {
            sim.ReleaseAllHeldInputs();
        }
    }

    private static Task<string?> InspectAndInvokeFirstSearchAppOnStaAsync(string query, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg == IntPtr.Zero)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                var root = AutomationElement.FromHandle(fg);
                if (root == null)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                var items = root.FindAll(
                    TreeScope.Descendants,
                    new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));

                string cleanQuery = query.Trim().ToLowerInvariant();
                foreach (AutomationElement el in items)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = (el.Current.Name ?? string.Empty).Trim();
                    string help = (el.Current.HelpText ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string combined = $"{name} {help}";

                    // Strictly reject websites / web search suggestions
                    if (combined.Contains("Search the web", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("See web results", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("Website", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("www.", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("Bing", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool explicitlyMarkedApp =
                        combined.Contains(", App", StringComparison.OrdinalIgnoreCase) ||
                        combined.EndsWith(" App", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("App,", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("Desktop app", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("Microsoft Store app", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains("System,", StringComparison.OrdinalIgnoreCase) ||
                        combined.Contains(", System", StringComparison.OrdinalIgnoreCase);

                    if (!explicitlyMarkedApp) continue;

                    // Extract clean display title before ", App"
                    string cleanTitle = name.Split(',', StringSplitOptions.TrimEntries)[0];
                    if (ComputeSimilarity(cleanQuery, cleanTitle.ToLowerInvariant()) < 0.45 &&
                        !cleanTitle.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                    {
                        inv.Invoke();
                        tcs.TrySetResult(cleanTitle);
                        return;
                    }

                    if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                    {
                        sel.Select();
                        var sim = new WindowsInputSimulator();
                        UserTakeoverMonitor.RecordAllowedTriggerActivity();
                        sim.KeyDown(0x0D); // Enter on verified App item
                        sim.KeyUp(0x0D);
                        tcs.TrySetResult(cleanTitle);
                        return;
                    }
                }

                tcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                OrbitLogger.Debug(LogCategory, $"Windows Search UIA inspection failed: {ex.Message}");
                tcs.TrySetResult(null);
            }
        })
        {
            IsBackground = true,
            Name = "OrbitWindowsSearchUIA-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static string ReadTitle(IntPtr hwnd)
    {
        int len = NativeMethods.GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        _ = NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ReadClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        _ = NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ReadProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
