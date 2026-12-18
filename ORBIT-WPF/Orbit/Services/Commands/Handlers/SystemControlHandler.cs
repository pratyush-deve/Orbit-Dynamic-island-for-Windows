using System;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Platform.Windows.Audio;
using Orbit.Services.DesktopInteraction;
using Orbit.Services.SystemControls;

namespace Orbit.Services.Commands.Handlers;

public sealed class SystemControlHandler : ICommandHandler
{
    private const string LogCategory = "SYSTEM_CONTROL_HANDLER";
    private readonly AudioEndpointController _audioController;
    private readonly ISystemControlsService? _systemControlsService;
    private readonly IInputSimulator? _inputSimulator;

    public CommandType SupportedType => CommandType.SystemControl;

    public SystemControlHandler(
        ISystemControlsService? systemControlsService = null,
        IInputSimulator? inputSimulator = null)
    {
        _audioController = new AudioEndpointController(EDataFlow.eRender, ERole.eMultimedia);
        _systemControlsService = systemControlsService;
        _inputSimulator = inputSimulator;
    }

    public async Task<CommandResult> ExecuteAsync(CommandIntent intent, CancellationToken cancellationToken = default)
    {
        if (intent.ControlAction == null)
        {
            return new CommandResult(false, "Unspecified system control action", intent);
        }

        try
        {
            switch (intent.ControlAction.Value)
            {
                case SystemControlAction.SetVolume:
                {
                    int targetPercent = intent.Value ?? 50;
                    targetPercent = Math.Clamp(targetPercent, 0, 100);
                    float scalar = targetPercent / 100.0f;

                    if (_audioController.GetMute() && targetPercent > 0)
                    {
                        _audioController.SetMute(false);
                    }

                    bool ok = _audioController.SetVolumeScalar(scalar);
                    if (ok)
                    {
                        OrbitLogger.Info(LogCategory, $"Master volume set to {targetPercent}%");
                        return new CommandResult(true, $"Volume set to {targetPercent}%", intent);
                    }
                    return new CommandResult(false, "Failed to adjust volume", intent);
                }

                case SystemControlAction.IncreaseVolume:
                {
                    int step = intent.Value ?? 10;
                    float current = _audioController.GetVolumeScalar();
                    float next = Math.Clamp(current + (step / 100.0f), 0.0f, 1.0f);
                    int nextPercent = (int)Math.Round(next * 100.0f);

                    if (_audioController.GetMute())
                    {
                        _audioController.SetMute(false);
                    }

                    bool ok = _audioController.SetVolumeScalar(next);
                    if (ok)
                    {
                        OrbitLogger.Info(LogCategory, $"Master volume increased to {nextPercent}%");
                        return new CommandResult(true, $"Volume set to {nextPercent}%", intent);
                    }
                    return new CommandResult(false, "Failed to increase volume", intent);
                }

                case SystemControlAction.DecreaseVolume:
                {
                    int step = intent.Value ?? 10;
                    float current = _audioController.GetVolumeScalar();
                    float next = Math.Clamp(current - (step / 100.0f), 0.0f, 1.0f);
                    int nextPercent = (int)Math.Round(next * 100.0f);

                    bool ok = _audioController.SetVolumeScalar(next);
                    if (ok)
                    {
                        OrbitLogger.Info(LogCategory, $"Master volume decreased to {nextPercent}%");
                        return new CommandResult(true, $"Volume set to {nextPercent}%", intent);
                    }
                    return new CommandResult(false, "Failed to decrease volume", intent);
                }

                case SystemControlAction.Mute:
                {
                    bool ok = _audioController.SetMute(true);
                    if (ok)
                    {
                        OrbitLogger.Info(LogCategory, "Master volume muted");
                        return new CommandResult(true, "Volume muted", intent);
                    }
                    return new CommandResult(false, "Failed to mute audio", intent);
                }

                case SystemControlAction.Unmute:
                {
                    bool ok = _audioController.SetMute(false);
                    if (ok)
                    {
                        OrbitLogger.Info(LogCategory, "Master volume unmuted");
                        return new CommandResult(true, "Volume unmuted", intent);
                    }
                    return new CommandResult(false, "Failed to unmute audio", intent);
                }

                case SystemControlAction.SetBrightness:
                {
                    if (_systemControlsService == null)
                        return new CommandResult(false, "Brightness service unavailable", intent);
                    int target = Math.Clamp(intent.Value ?? 50, 0, 100);
                    bool ok = await _systemControlsService.SetBrightnessPercentageAsync(target).ConfigureAwait(false);
                    return ok
                        ? new CommandResult(true, $"Brightness set to {target}%", intent)
                        : new CommandResult(false, "Failed to adjust brightness", intent);
                }

                case SystemControlAction.IncreaseBrightness:
                {
                    if (_systemControlsService == null)
                        return new CommandResult(false, "Brightness service unavailable", intent);
                    var current = _systemControlsService.GetBrightnessStatus();
                    if (!current.IsAvailable)
                        return new CommandResult(false, "Display brightness control unavailable", intent);
                    int next = Math.Clamp(current.CurrentPercentage + (intent.Value ?? 15), 0, 100);
                    bool ok = await _systemControlsService.SetBrightnessPercentageAsync(next).ConfigureAwait(false);
                    return ok
                        ? new CommandResult(true, $"Brightness set to {next}%", intent)
                        : new CommandResult(false, "Failed to increase brightness", intent);
                }

                case SystemControlAction.DecreaseBrightness:
                {
                    if (_systemControlsService == null)
                        return new CommandResult(false, "Brightness service unavailable", intent);
                    var current = _systemControlsService.GetBrightnessStatus();
                    if (!current.IsAvailable)
                        return new CommandResult(false, "Display brightness control unavailable", intent);
                    int next = Math.Clamp(current.CurrentPercentage - (intent.Value ?? 15), 0, 100);
                    bool ok = await _systemControlsService.SetBrightnessPercentageAsync(next).ConfigureAwait(false);
                    return ok
                        ? new CommandResult(true, $"Brightness set to {next}%", intent)
                        : new CommandResult(false, "Failed to decrease brightness", intent);
                }

                case SystemControlAction.MinimizeAllWindows:
                {
                    if (_inputSimulator == null)
                        return new CommandResult(false, "Input simulator unavailable", intent);
                    SendShortcut(0x5B, 0x44); // LWin + D
                    return new CommandResult(true, "Minimized all windows", intent);
                }

                case SystemControlAction.SwitchWindow:
                {
                    if (_inputSimulator == null)
                        return new CommandResult(false, "Input simulator unavailable", intent);
                    SendShortcut(0x12, 0x09); // Alt + Tab
                    return new CommandResult(true, "Switched window", intent);
                }

                default:
                    return new CommandResult(false, "Unsupported control action", intent);
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Error executing system control: {intent.ControlAction}", ex);
            return new CommandResult(false, "System control error", intent, ex.Message);
        }
    }

    private void SendShortcut(ushort modifierVk, ushort keyVk)
    {
        if (_inputSimulator == null) return;
        try
        {
            _inputSimulator.KeyDown(modifierVk);
            _inputSimulator.KeyDown(keyVk);
            _inputSimulator.KeyUp(keyVk);
        }
        finally
        {
            _inputSimulator.KeyUp(modifierVk);
        }
    }
}

