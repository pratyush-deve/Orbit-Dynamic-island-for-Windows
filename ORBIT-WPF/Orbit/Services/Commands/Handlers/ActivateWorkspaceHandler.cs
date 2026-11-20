using System;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.DevWorkspace;

namespace Orbit.Services.Commands.Handlers;

/// <summary>
/// Deterministic command handler that activates the user's configured DEV Workspace
/// by delegating directly to <see cref="IDevWorkspaceService.LaunchWorkspaceAsync"/>
/// (the exact same activation pipeline used by the DEV Mode ACTIVATE button).
/// </summary>
public sealed class ActivateWorkspaceHandler : ICommandHandler
{
    private const string LogCategory = "CMD_WORKSPACE";
    private readonly IDevWorkspaceService _workspaceService;

    public CommandType SupportedType => CommandType.ActivateWorkspace;

    public ActivateWorkspaceHandler(IDevWorkspaceService workspaceService)
    {
        _workspaceService = workspaceService ?? throw new ArgumentNullException(nameof(workspaceService));
    }

    public async Task<CommandResult> ExecuteAsync(CommandIntent intent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (!_workspaceService.IsInitializing && _workspaceService.AllDiscoveredApps.Count == 0)
            {
                await _workspaceService.InitializeAsync().ConfigureAwait(false);
            }

            var selectedApps = _workspaceService.SelectedApps;
            if (selectedApps == null || selectedApps.Count == 0)
            {
                OrbitLogger.Info(LogCategory, "DEV Workspace activation requested, but no apps are configured.");
                return new CommandResult(
                    false,
                    "No applications are configured in your DEV Workspace. Open DEV Mode to select apps.",
                    intent);
            }

            OrbitLogger.Info(LogCategory, $"Activating DEV Workspace via voice command ({selectedApps.Count} configured app(s))...");
            var result = await _workspaceService.LaunchWorkspaceAsync().ConfigureAwait(false);

            if (result.TotalCount == 0)
            {
                return new CommandResult(
                    false,
                    "No applications are configured in your DEV Workspace. Open DEV Mode to select apps.",
                    intent);
            }

            if (result.LaunchedCount == 0 && result.ActivatedCount == 0 && result.FailedAppNames.Count > 0)
            {
                string failedList = string.Join(", ", result.FailedAppNames);
                return new CommandResult(
                    false,
                    $"Could not launch DEV Workspace applications ({failedList}).",
                    intent);
            }

            string message = BuildResultSummary(result);
            return new CommandResult(true, message, intent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to activate DEV Workspace: {ex.Message}", ex);
            return new CommandResult(false, "An error occurred while activating your DEV Workspace.", intent, ex.Message);
        }
    }

    private static string BuildResultSummary(LaunchWorkspaceResult result)
    {
        string summary;
        if (result.LaunchedCount > 0 && result.ActivatedCount > 0)
        {
            summary = $"DEV Workspace activated ({result.LaunchedCount} launched, {result.ActivatedCount} brought to focus).";
        }
        else if (result.LaunchedCount > 0)
        {
            string noun = result.LaunchedCount == 1 ? "application" : "applications";
            summary = $"DEV Workspace activated (launched {result.LaunchedCount} {noun}).";
        }
        else if (result.ActivatedCount > 0)
        {
            string noun = result.ActivatedCount == 1 ? "application" : "applications";
            summary = $"DEV Workspace activated (brought {result.ActivatedCount} running {noun} to focus).";
        }
        else
        {
            summary = "DEV Workspace activated.";
        }

        if (result.FailedAppNames.Count > 0)
        {
            summary += $" Could not start: {string.Join(", ", result.FailedAppNames)}.";
        }

        return summary;
    }
}
