using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.FileSystem;

/// <summary>
/// Default implementation of IFileSystemService providing controlled, validated filesystem operations.
/// </summary>
public class FileSystemService : IFileSystemService
{
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".ps1", ".psm1", ".vbs", ".vbe",
        ".wsf", ".wsh", ".reg", ".msi", ".dll", ".sys", ".scr", ".pif",
        ".hta", ".cpl", ".msc", ".jar", ".lnk"
    };

    private readonly List<string> _allowedRoots;

    public FileSystemService(IReadOnlyList<string>? customAllowedRoots = null)
    {
        _allowedRoots = new List<string>();

        if (customAllowedRoots != null && customAllowedRoots.Count > 0)
        {
            foreach (var root in customAllowedRoots)
            {
                if (!string.IsNullOrWhiteSpace(root))
                {
                    _allowedRoots.Add(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }
            }
        }
        else
        {
            // By default allow Desktop and Documents (including OneDrive-redirected locations)
            AddRootIfValid(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            AddRootIfValid(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

            // Also check standard user profile Desktop and Documents in case OneDrive moved them
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                AddRootIfValid(Path.Combine(userProfile, "Desktop"));
                AddRootIfValid(Path.Combine(userProfile, "Documents"));
            }
        }
    }

    private void AddRootIfValid(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!_allowedRoots.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                _allowedRoots.Add(full);
            }
        }
        catch
        {
            // Ignore invalid environment paths
        }
    }

    public IReadOnlyList<string> GetAllowedRootFolders() => _allowedRoots.AsReadOnly();

    public (bool IsAllowed, string CanonicalPath, string? Error) ValidateAndResolvePath(string? location, string? path)
    {
        string rawPath = (path ?? string.Empty).Trim('\"', '\'', ' ', '\t');
        rawPath = rawPath.Replace('/', Path.DirectorySeparatorChar);

        string rawLoc = (location ?? string.Empty).Trim('\"', '\'', ' ', '\t');
        rawLoc = rawLoc.Replace('/', Path.DirectorySeparatorChar);

        // Disallow dangerous traversal sequences
        if (rawPath.Contains("..") || rawPath.Contains("/..") || rawPath.Contains("\\..") ||
            rawLoc.Contains("..") || rawLoc.Contains("/..") || rawLoc.Contains("\\.."))
        {
            return (false, string.Empty, "Path traversal ('..') is strictly prohibited.");
        }

        // If path is empty, check if location specifies a valid target
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (string.IsNullOrWhiteSpace(rawLoc))
            {
                return (false, string.Empty, "Path cannot be empty.");
            }
            // Swap location into rawPath and clear location
            rawPath = rawLoc;
            rawLoc = string.Empty;
        }

        string resolvedBase;

        // Check if rawPath is an alias for a well-known special folder
        string rawPathLower = rawPath.ToLowerInvariant();
        if (rawPathLower.Equals("desktop", StringComparison.OrdinalIgnoreCase) ||
            rawPathLower.Equals("바탕 화면", StringComparison.OrdinalIgnoreCase))
        {
            resolvedBase = ResolveAllowedRoot("desktop", Environment.SpecialFolder.Desktop);
        }
        else if (rawPathLower.Equals("documents", StringComparison.OrdinalIgnoreCase) ||
                 rawPathLower.Equals("document", StringComparison.OrdinalIgnoreCase) ||
                 rawPathLower.Equals("docs", StringComparison.OrdinalIgnoreCase) ||
                 rawPathLower.Equals("문서", StringComparison.OrdinalIgnoreCase))
        {
            resolvedBase = ResolveAllowedRoot("documents", Environment.SpecialFolder.MyDocuments);
        }
        else if (rawPathLower.StartsWith($"desktop{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            string root = ResolveAllowedRoot("desktop", Environment.SpecialFolder.Desktop);
            string remainder = rawPath.Substring(8).TrimStart(Path.DirectorySeparatorChar);
            resolvedBase = Path.Combine(root, remainder);
        }
        else if (rawPathLower.StartsWith($"documents{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            string root = ResolveAllowedRoot("documents", Environment.SpecialFolder.MyDocuments);
            string remainder = rawPath.Substring(10).TrimStart(Path.DirectorySeparatorChar);
            resolvedBase = Path.Combine(root, remainder);
        }
        else if (rawPathLower.StartsWith($"docs{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            string root = ResolveAllowedRoot("documents", Environment.SpecialFolder.MyDocuments);
            string remainder = rawPath.Substring(5).TrimStart(Path.DirectorySeparatorChar);
            resolvedBase = Path.Combine(root, remainder);
        }
        else if (Path.IsPathRooted(rawPath))
        {
            resolvedBase = rawPath;
        }
        else
        {
            string locLower = rawLoc.ToLowerInvariant();
            string rootBase;
            string subDir = string.Empty;

            if (locLower.StartsWith("doc") || locLower.Contains("document") || locLower.Contains("문서"))
            {
                rootBase = ResolveAllowedRoot("documents", Environment.SpecialFolder.MyDocuments);

                int idx = rawLoc.IndexOf(Path.DirectorySeparatorChar);
                if (idx >= 0 && idx < rawLoc.Length - 1)
                {
                    subDir = rawLoc.Substring(idx + 1).Trim(Path.DirectorySeparatorChar);
                }
            }
            else
            {
                rootBase = ResolveAllowedRoot("desktop", Environment.SpecialFolder.Desktop);

                int idx = rawLoc.IndexOf(Path.DirectorySeparatorChar);
                if (idx >= 0 && idx < rawLoc.Length - 1)
                {
                    subDir = rawLoc.Substring(idx + 1).Trim(Path.DirectorySeparatorChar);
                }
                else if (!locLower.Equals("desktop", StringComparison.OrdinalIgnoreCase) &&
                         !locLower.Equals("바탕 화면", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrWhiteSpace(rawLoc))
                {
                    subDir = rawLoc;
                }
            }

            if (!string.IsNullOrWhiteSpace(subDir))
            {
                if (rawPath.StartsWith(subDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || rawPath.Equals(subDir, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedBase = Path.Combine(rootBase, rawPath);
                }
                else
                {
                    resolvedBase = Path.Combine(rootBase, subDir, rawPath);
                }
            }
            else
            {
                resolvedBase = Path.Combine(rootBase, rawPath);
            }
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(resolvedBase);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"Invalid path format: {ex.Message}");
        }

        // Check if canonical path falls under any allowed root
        bool isUnderAllowedRoot = false;
        foreach (var root in _allowedRoots)
        {
            if (canonical.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                canonical.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                isUnderAllowedRoot = true;
                break;
            }
        }

        if (!isUnderAllowedRoot)
        {
            return (false, canonical, $"Access denied. Target path '{canonical}' is outside permitted directories (Desktop, Documents).");
        }

        // Check blocked extension
        string ext = Path.GetExtension(canonical);
        if (!string.IsNullOrEmpty(ext) && BlockedExtensions.Contains(ext))
        {
            return (false, canonical, $"Creating or modifying executable/system files with extension '{ext}' is prohibited for security.");
        }

        return (true, canonical, null);
    }

    private string ResolveAllowedRoot(string keyword, Environment.SpecialFolder fallbackFolder)
    {
        return _allowedRoots.FirstOrDefault(r =>
            r.EndsWith(keyword, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(r).Equals(keyword, StringComparison.OrdinalIgnoreCase))
            ?? _allowedRoots.FirstOrDefault()
            ?? Environment.GetFolderPath(fallbackFolder);
    }

    public Task<FileSystemResult> CreateDirectoryAsync(string? location, string path, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return Task.FromResult(new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error));
        }

        try
        {
            bool alreadyExists = Directory.Exists(canonical);
            Directory.CreateDirectory(canonical);

            if (!Directory.Exists(canonical))
            {
                return Task.FromResult(new FileSystemResult(false, $"Verification failed: folder was not created at '{canonical}'.", TargetPath: canonical, Error: "DirectoryNotCreated"));
            }

            string msg = alreadyExists
                ? $"Folder already exists: `{canonical}`"
                : $"✓ Created folder: `{canonical}`";

            return Task.FromResult(new FileSystemResult(true, msg, TargetPath: canonical));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new FileSystemResult(false, $"Failed to create directory: {ex.Message}", TargetPath: canonical, Error: ex.Message));
        }
    }

    public Task<FileSystemResult> DirectoryExistsAsync(string? location, string path, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return Task.FromResult(new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error));
        }

        bool exists = Directory.Exists(canonical);
        string msg = exists ? $"Directory exists: {canonical}" : $"Directory does not exist: {canonical}";
        return Task.FromResult(new FileSystemResult(true, msg, TargetPath: canonical));
    }

    public async Task<FileSystemResult> CreateFileAsync(string? location, string path, string? content = null, bool overwrite = false, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error);
        }

        try
        {
            if (File.Exists(canonical) && !overwrite)
            {
                return new FileSystemResult(false, $"File already exists at '{canonical}'. Explicit confirmation/overwrite is required.", TargetPath: canonical, Error: "FileExistsCollision");
            }

            string? dir = Path.GetDirectoryName(canonical);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (string.IsNullOrEmpty(content))
            {
                await File.WriteAllBytesAsync(canonical, Array.Empty<byte>(), ct);
            }
            else
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                await File.WriteAllTextAsync(canonical, content, utf8NoBom, ct);
            }

            // Strict verification on disk
            var fi = new FileInfo(canonical);
            if (!fi.Exists)
            {
                return new FileSystemResult(false, $"Verification failed: file was not found on disk after creation.", TargetPath: canonical, Error: "FileNotFoundAfterWrite");
            }

            bool isEmpty = string.IsNullOrEmpty(content) || fi.Length == 0;
            string msg = isEmpty
                ? $"✓ Created empty file: `{canonical}`"
                : $"✓ Created file: `{canonical}` ({content!.Length} characters)";

            return new FileSystemResult(true, msg, TargetPath: canonical, Content: content);
        }
        catch (Exception ex)
        {
            return new FileSystemResult(false, $"Failed to create file: {ex.Message}", TargetPath: canonical, Error: ex.Message);
        }
    }

    public Task<FileSystemResult> FileExistsAsync(string? location, string path, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return Task.FromResult(new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error));
        }

        bool exists = File.Exists(canonical);
        string msg = exists ? $"File exists: {canonical}" : $"File does not exist: {canonical}";
        return Task.FromResult(new FileSystemResult(true, msg, TargetPath: canonical));
    }

    public async Task<FileSystemResult> ReadFileAsync(string? location, string path, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error);
        }

        try
        {
            if (!File.Exists(canonical))
            {
                return new FileSystemResult(false, $"File not found: {canonical}", TargetPath: canonical, Error: "FileNotFound");
            }

            var fileInfo = new FileInfo(canonical);
            if (fileInfo.Length > 5 * 1024 * 1024)
            {
                return new FileSystemResult(false, $"File is too large ({fileInfo.Length} bytes). Limit is 5MB.", TargetPath: canonical, Error: "FileTooLarge");
            }

            string content = await File.ReadAllTextAsync(canonical, Encoding.UTF8, ct);
            return new FileSystemResult(true, $"Read {content.Length} characters from {Path.GetFileName(canonical)}", TargetPath: canonical, Content: content);
        }
        catch (Exception ex)
        {
            return new FileSystemResult(false, $"Failed to read file: {ex.Message}", TargetPath: canonical, Error: ex.Message);
        }
    }

    public async Task<FileSystemResult> AppendToFileAsync(string? location, string path, string content, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error);
        }

        try
        {
            if (!File.Exists(canonical))
            {
                return new FileSystemResult(false, $"Cannot append. File not found: {canonical}", TargetPath: canonical, Error: "FileNotFound");
            }

            await File.AppendAllTextAsync(canonical, content, Encoding.UTF8, ct);
            return new FileSystemResult(true, $"Appended {content.Length} characters to {Path.GetFileName(canonical)}", TargetPath: canonical);
        }
        catch (Exception ex)
        {
            return new FileSystemResult(false, $"Failed to append to file: {ex.Message}", TargetPath: canonical, Error: ex.Message);
        }
    }

    public Task<FileSystemResult> ListDirectoryAsync(string? location, string path, CancellationToken ct = default)
    {
        var (allowed, canonical, error) = ValidateAndResolvePath(location, path);
        if (!allowed)
        {
            return Task.FromResult(new FileSystemResult(false, error ?? "Access denied.", TargetPath: canonical, Error: error));
        }

        try
        {
            if (!Directory.Exists(canonical))
            {
                return Task.FromResult(new FileSystemResult(false, $"Directory not found: {canonical}", TargetPath: canonical, Error: "DirectoryNotFound"));
            }

            var entries = Directory.GetFileSystemEntries(canonical)
                .Select(Path.GetFileName)
                .Where(s => !string.IsNullOrEmpty(s))
                .Cast<string>()
                .ToList();

            return Task.FromResult(new FileSystemResult(true, $"Found {entries.Count} items in {canonical}", TargetPath: canonical, Entries: entries));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new FileSystemResult(false, $"Failed to list directory: {ex.Message}", TargetPath: canonical, Error: ex.Message));
        }
    }

    public Task<FileSystemResult> ExecuteActionAsync(FileSystemAction action, CancellationToken ct = default)
    {
        if (action == null)
        {
            return Task.FromResult(new FileSystemResult(false, "Null action provided.", Error: "NullAction"));
        }

        return action.Operation switch
        {
            FileSystemOperationType.CreateDirectory => CreateDirectoryAsync(action.Location, action.Path, ct),
            FileSystemOperationType.DirectoryExists => DirectoryExistsAsync(action.Location, action.Path, ct),
            FileSystemOperationType.CreateFile => CreateFileAsync(action.Location, action.Path, action.Content, action.Overwrite, ct),
            FileSystemOperationType.FileExists => FileExistsAsync(action.Location, action.Path, ct),
            FileSystemOperationType.ReadFile => ReadFileAsync(action.Location, action.Path, ct),
            FileSystemOperationType.AppendToFile => AppendToFileAsync(action.Location, action.Path, action.Content ?? string.Empty, ct),
            FileSystemOperationType.ListDirectory => ListDirectoryAsync(action.Location, action.Path, ct),
            _ => Task.FromResult(new FileSystemResult(false, $"Unsupported operation: {action.Operation}", Error: "UnsupportedOperation"))
        };
    }
}
