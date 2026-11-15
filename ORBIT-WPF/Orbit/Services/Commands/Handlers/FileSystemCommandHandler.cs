using System;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.FileSystem;

namespace Orbit.Services.Commands.Handlers;

/// <summary>
/// Command handler for direct filesystem operations (creating folders, files, reading, appending).
/// </summary>
public sealed class FileSystemCommandHandler : ICommandHandler
{
    private const string LogCategory = "FILE_SYSTEM_HANDLER";
    private readonly IFileSystemService _fileSystemService;

    public CommandType SupportedType => CommandType.FileSystem;

    public FileSystemCommandHandler(IFileSystemService fileSystemService)
    {
        _fileSystemService = fileSystemService ?? throw new ArgumentNullException(nameof(fileSystemService));
    }

    public async Task<CommandResult> ExecuteAsync(CommandIntent intent, CancellationToken cancellationToken = default)
    {
        var action = intent.FileSystemData;
        if (action == null)
        {
            OrbitLogger.Warn(LogCategory, "ExecuteAsync called without FileSystemData.");
            return new CommandResult(false, "Missing filesystem action parameters.", intent);
        }

        OrbitLogger.Info(LogCategory, $"Executing filesystem operation '{action.Operation}' on '{action.Path}' in '{action.Location}'");

        var result = await _fileSystemService.ExecuteActionAsync(action, cancellationToken);

        if (result.Success)
        {
            OrbitLogger.Info(LogCategory, $"Filesystem operation succeeded: {result.Message}");
            return new CommandResult(true, result.Message, intent, result.TargetPath);
        }
        else
        {
            OrbitLogger.Warn(LogCategory, $"Filesystem operation failed: {result.Message} (Error: {result.Error})");
            return new CommandResult(false, result.Message, intent, result.TargetPath);
        }
    }
}
