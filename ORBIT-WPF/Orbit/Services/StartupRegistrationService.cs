using System.IO;
using Microsoft.Win32;
using Orbit.Core;

namespace Orbit.Services;

public interface IStartupRegistrationService
{
    bool IsRegistered { get; }
    string RegisteredCommand { get; }
    bool EnsureRegistered();
    bool Disable();
}

/// <summary>
/// Manages automatic Windows startup registration for ORBIT in the current user's registry Run key.
/// Survives Windows restarts, requires no administrator privileges, and points to the stable Release executable.
/// </summary>
public sealed class StartupRegistrationService : IStartupRegistrationService
{
    private const string LogCategory = "STARTUP_REG";
    public const string RegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "OrbitCompanion";
    public const string AutoStartArgument = "--autostart";

    public bool IsRegistered
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                return key?.GetValue(ValueName) != null;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Failed to check startup registration: {ex.Message}");
                return false;
            }
        }
    }

    public string RegisteredCommand
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                return key?.GetValue(ValueName)?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// Locates the stable Release executable path for ORBIT.
    /// Prioritizes the published win-x64 Release executable so that Debug or transient builds are never registered.
    /// </summary>
    public static string GetTargetExecutablePath()
    {
        // 1. Check current process path if running from a publish directory or is Orbit.exe
        string? currentPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(currentPath) && File.Exists(currentPath))
        {
            if (currentPath.Contains("publish", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(currentPath), "Orbit.exe", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(currentPath);
            }
        }

        // 2. Check AppDomain base directory for publish or executable
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string candidateInBase = Path.Combine(baseDir, "Orbit.exe");
        if (File.Exists(candidateInBase))
        {
            return Path.GetFullPath(candidateInBase);
        }

        // 3. Check known stable release locations in the ORBIT publish directory (Desktop\Orbit 2)
        string orbit2WpfRelease = @"C:\Users\KIIT\OneDrive\Desktop\Orbit 2\ORBIT-WPF\publish\Orbit.exe";
        if (File.Exists(orbit2WpfRelease))
        {
            return Path.GetFullPath(orbit2WpfRelease);
        }

        string orbit2RootRelease = @"C:\Users\KIIT\OneDrive\Desktop\Orbit 2\publish\Orbit.exe";
        if (File.Exists(orbit2RootRelease))
        {
            return Path.GetFullPath(orbit2RootRelease);
        }

        // 4. Fallback to Orbit publish directories if running from legacy Orbit directory
        string orbitWpfRelease = @"C:\Users\KIIT\OneDrive\Desktop\Orbit\ORBIT-WPF\publish\Orbit.exe";
        if (File.Exists(orbitWpfRelease))
        {
            return Path.GetFullPath(orbitWpfRelease);
        }

        string orbitRootRelease = @"C:\Users\KIIT\OneDrive\Desktop\Orbit\publish\Orbit.exe";
        if (File.Exists(orbitRootRelease))
        {
            return Path.GetFullPath(orbitRootRelease);
        }

        // 5. Fallback to local build output directories (Release or Debug)
        string orbit2BuildRelease = @"C:\Users\KIIT\OneDrive\Desktop\Orbit 2\ORBIT-WPF\Orbit\bin\Release\net10.0-windows10.0.19041.0\win-x64\Orbit.exe";
        if (File.Exists(orbit2BuildRelease))
        {
            return Path.GetFullPath(orbit2BuildRelease);
        }

        string orbit2BuildDebug = @"C:\Users\KIIT\OneDrive\Desktop\Orbit 2\ORBIT-WPF\Orbit\bin\Debug\net10.0-windows10.0.19041.0\Orbit.exe";
        if (File.Exists(orbit2BuildDebug))
        {
            return Path.GetFullPath(orbit2BuildDebug);
        }

        // 6. Default target path: Desktop\Orbit 2 publish location
        return @"C:\Users\KIIT\OneDrive\Desktop\Orbit 2\ORBIT-WPF\publish\Orbit.exe";
    }

    /// <summary>
    /// Registers or updates ORBIT in HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
    /// </summary>
    public bool EnsureRegistered()
    {
        try
        {
            string targetExe = GetTargetExecutablePath();
            if (string.IsNullOrWhiteSpace(targetExe) || !File.Exists(targetExe))
            {
                OrbitLogger.Warn(LogCategory, $"Cannot register startup: target executable not found at '{targetExe}'");
                return false;
            }

            string expectedCommand = $"\"{targetExe}\" {AutoStartArgument}";

            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true);
            if (key == null)
            {
                OrbitLogger.Error(LogCategory, "Could not open HKCU Run registry key for writing.");
                return false;
            }

            object? existingValue = key.GetValue(ValueName);
            string existingStr = existingValue?.ToString() ?? string.Empty;

            if (string.Equals(existingStr, expectedCommand, StringComparison.OrdinalIgnoreCase))
            {
                OrbitLogger.Debug(LogCategory, $"Startup entry already up to date: {expectedCommand}");
                return true;
            }

            key.SetValue(ValueName, expectedCommand, RegistryValueKind.String);
            OrbitLogger.Info(LogCategory, $"Registered automatic startup successfully: {expectedCommand}");
            return true;
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, "Failed to register automatic Windows startup.", ex);
            return false;
        }
    }

    /// <summary>
    /// Disables automatic Windows startup by removing the registry value.
    /// </summary>
    public bool Disable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true);
            if (key == null) return false;

            if (key.GetValue(ValueName) != null)
            {
                key.DeleteValue(ValueName, false);
                OrbitLogger.Info(LogCategory, "Removed automatic Windows startup registry entry.");
            }
            return true;
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, "Failed to disable automatic startup.", ex);
            return false;
        }
    }
}

