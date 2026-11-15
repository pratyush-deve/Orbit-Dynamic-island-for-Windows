using System;
using System.Collections.Generic;

namespace Orbit.Services.FileSystem;

/// <summary>
/// Supported non-destructive filesystem operations.
/// </summary>
public enum FileSystemOperationType
{
    CreateDirectory,
    DirectoryExists,
    CreateFile,
    FileExists,
    ReadFile,
    AppendToFile,
    ListDirectory
}

/// <summary>
/// Represents a structured filesystem action parsed from a user command or emitted by the AI assistant.
/// </summary>
public record FileSystemAction(
    FileSystemOperationType Operation,
    string Location,
    string Path,
    string? Content = null,
    bool Overwrite = false
);

/// <summary>
/// Honest execution outcome returned by the C# filesystem execution service.
/// </summary>
public record FileSystemResult(
    bool Success,
    string Message,
    string? TargetPath = null,
    string? Content = null,
    IReadOnlyList<string>? Entries = null,
    string? Error = null
);
