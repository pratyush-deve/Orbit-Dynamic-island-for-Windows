using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Ai.Acp;

/// <summary>
/// Manages the process lifecycle of `agy acp --stdio`.
/// Locates agy.exe across standard paths, monitors process health, redirects standard I/O,
/// and guarantees clean shutdown to prevent orphan processes.
/// </summary>
public sealed class AcpProcessManager : IDisposable
{
    private const string LogCategory = "ACP_PROCESS";

    private readonly object _lock = new();
    private Process? _process;
    private StreamWriter? _stdinWriter;
    private StreamReader? _stdoutReader;
    private StreamReader? _stderrReader;
    private bool _disposed;
    private string? _resolvedCliPath;

    public AcpProcessManager(string? explicitCliPath = null)
    {
        _resolvedCliPath = explicitCliPath;
    }

    public event Action<string>? StderrLineReceived;
    public event Action<int>? ProcessExited;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _process != null && !_process.HasExited;
            }
        }
    }

    public string? CliPath => _resolvedCliPath ??= LocateAgyExecutable();

    /// <summary>
    /// Searches for `agy.exe` in known locations:
    /// 1. PATH environment variable
    /// 2. %LOCALAPPDATA%\agy\bin\agy.exe
    /// 3. %USERPROFILE%\.gemini\bin\agy.exe
    /// </summary>
    public static string? LocateAgyExecutable()
    {
        // 1. Check verified default installation directories
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string candidateA = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(candidateA)) return candidateA;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string candidateB = Path.Combine(userProfile, ".gemini", "bin", "agy.exe");
            if (File.Exists(candidateB)) return candidateB;
        }

        // 2. Check PATH environment variable
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), "agy.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    /// <summary>
    /// Queries the installed Antigravity CLI version.
    /// </summary>
    public async Task<string?> GetCliVersionAsync(CancellationToken cancellationToken = default)
    {
        string? path = CliPath;
        if (string.IsNullOrEmpty(path)) return null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) return null;

            string output = await p.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await p.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return output.Trim();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to query agy version: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Starts the persistent `agy acp --stdio` process.
    /// </summary>
    public (StreamWriter In, StreamReader Out, StreamReader Err) StartProcess(string? workingDirectory = null)
    {
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AcpProcessManager));

            if (IsRunning && _stdinWriter != null && _stdoutReader != null && _stderrReader != null)
            {
                return (_stdinWriter, _stdoutReader, _stderrReader);
            }

            string? exePath = CliPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                throw new FileNotFoundException("Antigravity CLI (agy.exe) could not be located on this machine.");
            }

            string workDir = workingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "acp --stdio",
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };

            OrbitLogger.Info(LogCategory, $"Spawning ACP process: '{exePath} acp --stdio' in '{workDir}'");

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Exited += (s, e) =>
            {
                int exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }
                OrbitLogger.Warn(LogCategory, $"ACP process exited unexpectedly with code {exitCode}.");
                ProcessExited?.Invoke(exitCode);
            };

            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start agy acp process.");
            }

            _process = process;
            _stdinWriter = process.StandardInput;
            _stdoutReader = process.StandardOutput;
            _stderrReader = process.StandardError;

            // Start background stderr drain
            _ = Task.Run(async () =>
            {
                try
                {
                    string? line;
                    while ((line = await _stderrReader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            StderrLineReceived?.Invoke(line);
                        }
                    }
                }
                catch { }
            });

            return (_stdinWriter, _stdoutReader, _stderrReader);
        }
    }

    /// <summary>
    /// Kills the active ACP process cleanly and disposes resources.
    /// </summary>
    public void StopProcess()
    {
        lock (_lock)
        {
            if (_process != null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        OrbitLogger.Info(LogCategory, "Terminating ACP process tree...");
                        _process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex)
                {
                    OrbitLogger.Warn(LogCategory, $"Error stopping ACP process: {ex.Message}");
                }
                finally
                {
                    _process.Dispose();
                    _process = null;
                    _stdinWriter = null;
                    _stdoutReader = null;
                    _stderrReader = null;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopProcess();
    }
}
