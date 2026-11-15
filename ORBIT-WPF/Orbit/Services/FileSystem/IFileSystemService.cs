using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.FileSystem;

/// <summary>
/// Service contract for controlled, non-destructive filesystem operations.
/// Restricts access to user-approved locations (Desktop, Documents) with path traversal safeguards.
/// </summary>
public interface IFileSystemService
{
    /// <summary>
    /// Gets the list of canonical paths currently permitted as operation roots.
    /// </summary>
    IReadOnlyList<string> GetAllowedRootFolders();

    /// <summary>
    /// Resolves and validates a location/path combination against security rules and allowed roots.
    /// </summary>
    (bool IsAllowed, string CanonicalPath, string? Error) ValidateAndResolvePath(string? location, string? path);

    /// <summary>
    /// Creates a directory (including nested directories) if within allowed bounds.
    /// </summary>
    Task<FileSystemResult> CreateDirectoryAsync(string? location, string path, CancellationToken ct = default);

    /// <summary>
    /// Checks if a directory exists at the resolved path.
    /// </summary>
    Task<FileSystemResult> DirectoryExistsAsync(string? location, string path, CancellationToken ct = default);

    /// <summary>
    /// Creates a file with optional text content. Rejects destructive overwriting unless overwrite is explicitly true.
    /// </summary>
    Task<FileSystemResult> CreateFileAsync(string? location, string path, string? content = null, bool overwrite = false, CancellationToken ct = default);

    /// <summary>
    /// Checks if a file exists at the resolved path.
    /// </summary>
    Task<FileSystemResult> FileExistsAsync(string? location, string path, CancellationToken ct = default);

    /// <summary>
    /// Reads the entire text content of an existing file.
    /// </summary>
    Task<FileSystemResult> ReadFileAsync(string? location, string path, CancellationToken ct = default);

    /// <summary>
    /// Appends text content to an existing file.
    /// </summary>
    Task<FileSystemResult> AppendToFileAsync(string? location, string path, string content, CancellationToken ct = default);

    /// <summary>
    /// Lists files and directories within an allowed folder.
    /// </summary>
    Task<FileSystemResult> ListDirectoryAsync(string? location, string path, CancellationToken ct = default);

    /// <summary>
    /// Dispatches and executes a structured FileSystemAction.
    /// </summary>
    Task<FileSystemResult> ExecuteActionAsync(FileSystemAction action, CancellationToken ct = default);
}
