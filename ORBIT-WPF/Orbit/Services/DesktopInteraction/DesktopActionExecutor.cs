using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public sealed record DesktopExecutionStatusUpdate(
    string SequenceId,
    DesktopExecutionStatus Status,
    string ActivityText);

public interface IDesktopActionExecutor : IDisposable
{
    event Action<DesktopExecutionStatusUpdate>? StatusChanged;
    DesktopExecutionStatus CurrentStatus { get; }
    string CurrentActivityText { get; }
    bool IsEmergencyStopped { get; }

    Task<DesktopExecutionResult> ExecuteSequenceAsync(
        DesktopActionSequence sequence,
        CancellationToken cancellationToken = default);

    void CancelCurrentExecution();
    void TriggerEmergencyStop();
    void ResetEmergencyStop();
}

/// <summary>
/// Central bounded execution orchestrator enforcing sequential execution,
/// validation, Windows user approval, physical takeover monitoring, and emergency stop.
/// </summary>
public sealed class DesktopActionExecutor : IDesktopActionExecutor
{
    private const string LogCategory = "DESKTOP_EXECUTOR";

    private readonly IDesktopInteractionService _interactionService;
    private readonly IDesktopPermissionService _permissionService;
    private readonly IUserTakeoverMonitor _takeoverMonitor;
    private readonly IDesktopAwarenessService? _awarenessService;
    private readonly IInputSimulator? _inputSimulator;
    private readonly IAiCursorOverlayService? _cursorOverlay;
    private readonly DesktopActionValidator _validator;
    private readonly DesktopInteractionOptions _options;
    private readonly SemaphoreSlim _execLock = new(1, 1);

    private CancellationTokenSource? _activeCts;
    private volatile bool _emergencyStopped;
    private volatile bool _takeoverTriggered;
    private bool _disposed;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public event Action<DesktopExecutionStatusUpdate>? StatusChanged;
    public DesktopExecutionStatus CurrentStatus { get; private set; } = DesktopExecutionStatus.Idle;
    public string CurrentActivityText { get; private set; } = string.Empty;
    public bool IsEmergencyStopped => _emergencyStopped;

    public DesktopActionExecutor(
        IDesktopInteractionService interactionService,
        IDesktopPermissionService permissionService,
        IUserTakeoverMonitor takeoverMonitor,
        IDesktopAwarenessService? awarenessService = null,
        IInputSimulator? inputSimulator = null,
        DesktopInteractionOptions? options = null,
        IAiCursorOverlayService? cursorOverlay = null)
    {
        _interactionService = interactionService ?? throw new ArgumentNullException(nameof(interactionService));
        _permissionService = permissionService ?? throw new ArgumentNullException(nameof(permissionService));
        _takeoverMonitor = takeoverMonitor ?? throw new ArgumentNullException(nameof(takeoverMonitor));
        _awarenessService = awarenessService;
        _inputSimulator = inputSimulator;
        _cursorOverlay = cursorOverlay;
        _options = options ?? new DesktopInteractionOptions();
        _validator = new DesktopActionValidator(_options);

        _takeoverMonitor.TakeoverDetected += OnTakeoverDetected;
    }

    private void OnTakeoverDetected(UserTakeoverEvent evt)
    {
        _takeoverTriggered = true;
        try { _activeCts?.Cancel(); } catch { }
        _interactionService.ReleaseAllInputs();
        _cursorOverlay?.HideImmediate();
        OrbitLogger.Info(LogCategory, $"User takeover detected: {evt.Reason}");
    }

    public void CancelCurrentExecution()
    {
        try { _activeCts?.Cancel(); } catch { }
        _interactionService.ReleaseAllInputs();
        _cursorOverlay?.HideImmediate();
    }

    public void TriggerEmergencyStop()
    {
        _emergencyStopped = true;
        try { _activeCts?.Cancel(); } catch { }
        _takeoverMonitor.StopMonitoring();
        _interactionService.ReleaseAllInputs();
        _cursorOverlay?.HideImmediate();
        EmitStatus("emergency", DesktopExecutionStatus.EmergencyStopped, "Emergency stop triggered");
        OrbitLogger.Warn(LogCategory, "Emergency stop triggered — all desktop automation halted.");
    }

    public void ResetEmergencyStop()
    {
        _emergencyStopped = false;
        EmitStatus(string.Empty, DesktopExecutionStatus.Idle, string.Empty);
    }

    public async Task<DesktopExecutionResult> ExecuteSequenceAsync(
        DesktopActionSequence sequence,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_emergencyStopped)
        {
            return new DesktopExecutionResult(
                sequence.SequenceId,
                false,
                DesktopExecutionStatus.EmergencyStopped,
                Array.Empty<DesktopActionResult>(),
                "Execution blocked: Emergency Stop is active. Reset emergency stop first.",
                "EMERGENCY_STOPPED");
        }

        var validation = _validator.ValidateSequence(sequence);
        if (!validation.IsValid)
        {
            return new DesktopExecutionResult(
                sequence.SequenceId,
                false,
                DesktopExecutionStatus.Error,
                Array.Empty<DesktopActionResult>(),
                validation.ErrorMessage ?? "Invalid action sequence.",
                "VALIDATION_FAILED");
        }

        await _execLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_emergencyStopped)
            {
                return new DesktopExecutionResult(
                    sequence.SequenceId,
                    false,
                    DesktopExecutionStatus.EmergencyStopped,
                    Array.Empty<DesktopActionResult>(),
                    "Execution blocked: Emergency Stop is active.",
                    "EMERGENCY_STOPPED");
            }

            if (_takeoverMonitor.IsUserCurrentlyInControl(out string? controlReason))
            {
                string msg = controlReason ?? "Paused: you are in control";
                EmitStatus(sequence.SequenceId, DesktopExecutionStatus.InterruptedByUser, msg);
                return new DesktopExecutionResult(
                    sequence.SequenceId,
                    false,
                    DesktopExecutionStatus.InterruptedByUser,
                    Array.Empty<DesktopActionResult>(),
                    msg,
                    "USER_TAKEOVER");
            }

            _takeoverTriggered = false;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(_options.MaxSequenceDurationMs);
            _activeCts = linkedCts;

            string targetWindowTitle = "Active Desktop Window";
            long targetWindowHandle = 0;
            if (_awarenessService != null)
            {
                try
                {
                    var win = await _awarenessService.GetActiveWindowAsync(linkedCts.Token).ConfigureAwait(false);
                    if (win != null)
                    {
                        targetWindowHandle = win.WindowHandle;
                        if (!string.IsNullOrWhiteSpace(win.Title))
                        {
                            targetWindowTitle = $"{win.Title} ({win.ProcessName})";
                        }
                    }
                }
                catch { }
            }

            var risk = _permissionService.ClassifyRisk(sequence, targetWindowTitle);
            if (_permissionService.RequiresApproval(sequence, risk))
            {
                EmitStatus(sequence.SequenceId, DesktopExecutionStatus.WaitingForApproval, "Waiting for approval");
                var decision = await _permissionService.RequestApprovalAsync(sequence, risk, targetWindowTitle, linkedCts.Token).ConfigureAwait(false);

                if (decision.EmergencyStopRequested)
                {
                    TriggerEmergencyStop();
                    return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.EmergencyStopped, Array.Empty<DesktopActionResult>(), "Emergency stop triggered during approval.", "EMERGENCY_STOPPED");
                }

                if (!decision.Approved)
                {
                    var rejStatus = decision.Expired ? DesktopExecutionStatus.Cancelled : DesktopExecutionStatus.Rejected;
                    EmitStatus(sequence.SequenceId, rejStatus, decision.Reason ?? "Action rejected");
                    return new DesktopExecutionResult(sequence.SequenceId, false, rejStatus, Array.Empty<DesktopActionResult>(), decision.Reason ?? "User rejected the action.", decision.Expired ? "APPROVAL_EXPIRED" : "REJECTED");
                }

                EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Approved, "Action approved");

                // Restore focus to the original target window if the approval modal stole foreground focus
                if (targetWindowHandle > 0)
                {
                    bool restored = _interactionService.RestoreWindowFocus(targetWindowHandle);
                    OrbitLogger.Info(LogCategory, $"Restored target window focus after approval (HWND=0x{targetWindowHandle:X}, success={restored}).");
                    if (restored)
                    {
                        await Task.Delay(120, linkedCts.Token).ConfigureAwait(false);
                    }
                }
            }

            var results = new List<DesktopActionResult>(sequence.Actions.Count);
            string? launchedAppContext = null;
            _takeoverMonitor.StartMonitoring(
                heldKeysProvider: _inputSimulator != null ? _inputSimulator.GetCurrentlyHeldVirtualKeys : null,
                heldButtonsProvider: _inputSimulator != null ? _inputSimulator.GetCurrentlyHeldMouseButtons : null);

            try
            {
                foreach (var action in sequence.Actions)
                {
                    if (_emergencyStopped)
                    {
                        return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.EmergencyStopped, results, "Emergency stop triggered.", "EMERGENCY_STOPPED");
                    }
                    if (_takeoverTriggered)
                    {
                        EmitStatus(sequence.SequenceId, DesktopExecutionStatus.InterruptedByUser, "User took control");
                        return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.InterruptedByUser, results, "Interrupted: User took control.", "USER_TAKEOVER");
                    }

                    linkedCts.Token.ThrowIfCancellationRequested();

                    // Guard against typing or sending Ctrl+F into an unintended window after a LaunchApp step
                    if (!string.IsNullOrEmpty(launchedAppContext) && IsKeyboardSearchOrTypingAction(action))
                    {
                        if (!await VerifyForegroundMatchesAppAsync(launchedAppContext, linkedCts.Token).ConfigureAwait(false))
                        {
                            string guardMsg = $"Target app '{launchedAppContext}' is not focused/ready for keyboard input ({action.Type}). Fall back to clicking the search bar with click_coordinates.";
                            var guardResult = new DesktopActionResult(action.ActionId, false, "ForegroundGuard", guardMsg, "KEYBOARD_SEARCH_FALLBACK_REQUIRED");
                            results.Add(guardResult);
                            OrbitLogger.Warn(LogCategory, guardMsg);
                            EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Error, guardMsg);
                            return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.Error, results, guardMsg, "KEYBOARD_SEARCH_FALLBACK_REQUIRED");
                        }
                    }

                    EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Executing, DescribeActivity(action));

                    var actionResult = await _interactionService.ExecuteActionAsync(action, linkedCts.Token).ConfigureAwait(false);
                    results.Add(actionResult);

                    if (actionResult.Success && action.Type == DesktopActionType.LaunchApp)
                    {
                        launchedAppContext = action.AppQuery ?? action.Text;
                    }

                    if (!actionResult.Success)
                    {
                        if (_takeoverTriggered || string.Equals(actionResult.ErrorCode, "USER_TAKEOVER", StringComparison.Ordinal))
                        {
                            _cursorOverlay?.HideImmediate();
                            EmitStatus(sequence.SequenceId, DesktopExecutionStatus.InterruptedByUser, "User took control");
                            return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.InterruptedByUser, results, "Interrupted: User took control.", "USER_TAKEOVER");
                        }

                        EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Error, actionResult.Message);
                        return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.Error, results, $"Action '{action.Type}' failed: {actionResult.Message}", actionResult.ErrorCode);
                    }
                }

                EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Verifying, "Verifying action");
                EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Completed, "Task completed");
                return new DesktopExecutionResult(sequence.SequenceId, true, DesktopExecutionStatus.Completed, results, $"Completed {results.Count} action(s) successfully.");
            }
            catch (OperationCanceledException)
            {
                if (_emergencyStopped)
                {
                    return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.EmergencyStopped, results, "Emergency stop triggered.", "EMERGENCY_STOPPED");
                }
                if (_takeoverTriggered)
                {
                    EmitStatus(sequence.SequenceId, DesktopExecutionStatus.InterruptedByUser, "User took control");
                    return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.InterruptedByUser, results, "Interrupted: User took control.", "USER_TAKEOVER");
                }
                EmitStatus(sequence.SequenceId, DesktopExecutionStatus.Cancelled, "Execution cancelled");
                return new DesktopExecutionResult(sequence.SequenceId, false, DesktopExecutionStatus.Cancelled, results, "Execution cancelled.", "CANCELLED");
            }
            finally
            {
                _takeoverMonitor.StopMonitoring();
                _interactionService.ReleaseAllInputs();
                if (_takeoverTriggered || _emergencyStopped)
                {
                    _cursorOverlay?.HideImmediate();
                }
                else
                {
                    _cursorOverlay?.Hide();
                }
                _activeCts = null;
            }
        }
        finally
        {
            _execLock.Release();
        }
    }

    private void EmitStatus(string sequenceId, DesktopExecutionStatus status, string activity)
    {
        CurrentStatus = status;
        CurrentActivityText = activity;
        StatusChanged?.Invoke(new DesktopExecutionStatusUpdate(sequenceId, status, activity));
    }

    private static bool IsKeyboardSearchOrTypingAction(DesktopAction action)
    {
        if (action.Type == DesktopActionType.TypeText) return true;
        if (action.Type == DesktopActionType.KeyboardShortcut && action.Keys != null)
        {
            string joined = string.Join("+", action.Keys).ToLowerInvariant();
            return joined is "ctrl+f" or "control+f" or "ctrl+k" or "control+k";
        }
        return false;
    }

    private async Task<bool> VerifyForegroundMatchesAppAsync(string expectedApp, CancellationToken ct)
    {
        try
        {
            string? fg = null;
            if (_awarenessService != null)
            {
                var win = await _awarenessService.GetActiveWindowAsync(ct).ConfigureAwait(false);
                if (win != null)
                {
                    fg = $"{win.Title} {win.ProcessName}".Trim();
                }
            }
            else
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd != IntPtr.Zero)
                {
                    var sb = new StringBuilder(256);
                    GetWindowText(hwnd, sb, sb.Capacity);
                    string procName = string.Empty;
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid > 0)
                    {
                        try
                        {
                            using var proc = Process.GetProcessById((int)pid);
                            procName = proc.ProcessName;
                        }
                        catch { }
                    }
                    fg = $"{sb} {procName}".Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(fg)) return false;

            string expected = expectedApp.Trim().ToLowerInvariant();
            if (fg.Contains(expected, StringComparison.OrdinalIgnoreCase)) return true;

            var words = expected.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3).ToArray();
            return words.Length > 0 && words.All(w => fg.Contains(w, StringComparison.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static string DescribeActivity(DesktopAction action) => action.Type switch
    {
        DesktopActionType.MoveMouse or DesktopActionType.MoveMouseRelative => "Moving pointer",
        DesktopActionType.MovePath => "Moving pointer along path",
        DesktopActionType.ClickElement or DesktopActionType.ClickCoordinates or DesktopActionType.InvokeElement => "Clicking control",
        DesktopActionType.TypeText or DesktopActionType.SetElementValue => "Entering text",
        DesktopActionType.KeyboardShortcut or DesktopActionType.KeyPress => "Executing shortcut",
        DesktopActionType.Scroll => "Scrolling",
        DesktopActionType.SelectElement => "Selecting item",
        DesktopActionType.ExpandElement => "Toggling element",
        DesktopActionType.OverlayColorShape => "Coloring shape",
        _ => "Executing action"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _takeoverMonitor.TakeoverDetected -= OnTakeoverDetected;
        try { _activeCts?.Cancel(); } catch { }
        _interactionService.ReleaseAllInputs();
        _execLock.Dispose();
    }
}
