using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopInteraction;

public interface IDesktopInteractionService
{
    Task<DesktopActionResult> ExecuteActionAsync(DesktopAction action, CancellationToken cancellationToken = default);
    void ReleaseAllInputs();
}

/// <summary>
/// Executes single validated desktop actions using the interaction priority:
/// 1. UI Automation semantic pattern
/// 2. UI Automation focus / selection
/// 3. Coordinate-based mouse/keyboard fallback
/// </summary>
public sealed class DesktopInteractionService : IDesktopInteractionService
{
    private readonly IInputSimulator _simulator;
    private readonly MouseController _mouse;
    private readonly KeyboardController _keyboard;
    private readonly IUiAutomationInteractionProvider _uia;

    public DesktopInteractionService(
        IInputSimulator simulator,
        IUiAutomationInteractionProvider uia,
        DesktopInteractionOptions? options = null)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _uia = uia ?? throw new ArgumentNullException(nameof(uia));
        var opts = options ?? new DesktopInteractionOptions();
        _mouse = new MouseController(_simulator, opts);
        _keyboard = new KeyboardController(_simulator, opts);
    }

    public void ReleaseAllInputs() => _simulator.ReleaseAllHeldInputs();

    public async Task<DesktopActionResult> ExecuteActionAsync(DesktopAction action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        switch (action.Type)
        {
            case DesktopActionType.MoveMouse:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "Input", "MoveMouse requires X and Y.", "INVALID_ARGS");
                return await _mouse.MoveAbsoluteAsync(action.ActionId, action.X.Value, action.Y.Value, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.MoveMouseRelative:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "Input", "MoveMouseRelative requires delta X and Y.", "INVALID_ARGS");
                return await _mouse.MoveRelativeAsync(action.ActionId, action.X.Value, action.Y.Value, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.ClickCoordinates:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "CoordinateFallback", "ClickCoordinates requires X and Y.", "INVALID_ARGS");
                return await _mouse.ClickAsync(action.ActionId, action.X.Value, action.Y.Value, action.Button, action.ClickCount, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.ClickElement:
                return await ClickElementWithFallbackAsync(action, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.Scroll:
                if (action.Target != null)
                {
                    var uiaScroll = await RunStaAsync(() => _uia.ScrollElement(action.ActionId, action.Target, action.ScrollDeltaX, action.ScrollDeltaY), cancellationToken).ConfigureAwait(false);
                    if (uiaScroll.Success) return uiaScroll;
                }
                return await _mouse.ScrollAsync(action.ActionId, action.ScrollDeltaX, action.ScrollDeltaY, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.DragAndDrop:
                if (!action.X.HasValue || !action.Y.HasValue || !action.EndX.HasValue || !action.EndY.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "Input", "DragAndDrop requires X, Y, EndX, EndY.", "INVALID_ARGS");
                return await _mouse.DragAndDropAsync(action.ActionId, action.X.Value, action.Y.Value, action.EndX.Value, action.EndY.Value, action.Button, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.KeyPress:
            case DesktopActionType.KeyboardShortcut:
                if (action.Keys == null || action.Keys.Count == 0)
                    return new DesktopActionResult(action.ActionId, false, "Input", "Shortcut requires at least one key.", "INVALID_ARGS");
                return await _keyboard.ExecuteShortcutAsync(action.ActionId, action.Keys, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.TypeText:
                return await TypeTextSafelyAsync(action, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.InvokeElement:
                if (action.Target == null)
                    return new DesktopActionResult(action.ActionId, false, "UIA", "InvokeElement requires a target.", "INVALID_ARGS");
                return await RunStaAsync(() => _uia.InvokeOrToggle(action.ActionId, action.Target), cancellationToken).ConfigureAwait(false);

            case DesktopActionType.SelectElement:
                if (action.Target == null)
                    return new DesktopActionResult(action.ActionId, false, "UIA", "SelectElement requires a target.", "INVALID_ARGS");
                return await RunStaAsync(() => _uia.SelectItem(action.ActionId, action.Target), cancellationToken).ConfigureAwait(false);

            case DesktopActionType.ExpandElement:
                if (action.Target == null)
                    return new DesktopActionResult(action.ActionId, false, "UIA", "ExpandElement requires a target.", "INVALID_ARGS");
                return await RunStaAsync(() => _uia.ExpandOrCollapse(action.ActionId, action.Target, action.Expand ?? true), cancellationToken).ConfigureAwait(false);

            case DesktopActionType.SetElementValue:
                if (action.Target == null || action.Text == null)
                    return new DesktopActionResult(action.ActionId, false, "UIA", "SetElementValue requires target and text.", "INVALID_ARGS");
                return await RunStaAsync(() => _uia.SetValue(action.ActionId, action.Target, action.Text), cancellationToken).ConfigureAwait(false);

            default:
                return new DesktopActionResult(action.ActionId, false, "None", $"Unsupported action type '{action.Type}'.", "UNSUPPORTED_ACTION");
        }
    }

    private async Task<DesktopActionResult> ClickElementWithFallbackAsync(DesktopAction action, CancellationToken ct)
    {
        if (action.Target == null)
            return new DesktopActionResult(action.ActionId, false, "UIA", "ClickElement requires a target.", "INVALID_ARGS");

        // 1. Prefer UIA semantic Invoke / Toggle when left single-click
        if (action.Button == DesktopMouseButton.Left && action.ClickCount == 1)
        {
            var invokeRes = await RunStaAsync(() => _uia.InvokeOrToggle(action.ActionId, action.Target), ct).ConfigureAwait(false);
            if (invokeRes.Success) return invokeRes;
            if (invokeRes.ErrorCode == "STALE_TARGET") return invokeRes;
        }

        // 2. Fallback to coordinate click ONLY if target has valid non-empty bounding rectangle and is still valid
        bool valid = await RunStaAsync(() => _uia.IsTargetValid(action.Target), ct).ConfigureAwait(false);
        if (!valid)
            return new DesktopActionResult(action.ActionId, false, "UIA", "Target element expired or is no longer available.", "STALE_TARGET");

        var b = action.Target.Bounds;
        if (b.Width < 1 || b.Height < 1)
            return new DesktopActionResult(action.ActionId, false, "UIA", "Target element has no clickable bounds.", "NO_BOUNDS");

        int cx = (int)Math.Round(b.X + b.Width / 2.0);
        int cy = (int)Math.Round(b.Y + b.Height / 2.0);
        return await _mouse.ClickAsync(action.ActionId, cx, cy, action.Button, action.ClickCount, ct).ConfigureAwait(false);
    }

    private async Task<DesktopActionResult> TypeTextSafelyAsync(DesktopAction action, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(action.Text))
            return new DesktopActionResult(action.ActionId, false, "Input", "TypeText requires non-empty text.", "INVALID_ARGS");

        // Reject password / credential fields
        bool isSensitive = await RunStaAsync(() => _uia.IsFocusedElementSensitive(), ct).ConfigureAwait(false);
        if (isSensitive)
            return new DesktopActionResult(action.ActionId, false, "UIA", "Refused to type into a password/sensitive field.", "PROTECTED_FIELD");

        if (action.Target != null)
        {
            // Try ValuePattern first, then UIA Focus + keyboard typing
            var valRes = await RunStaAsync(() => _uia.SetValue(action.ActionId, action.Target, action.Text), ct).ConfigureAwait(false);
            if (valRes.Success || valRes.ErrorCode is "STALE_TARGET" or "PROTECTED_FIELD")
                return valRes;

            var focusRes = await RunStaAsync(() => _uia.FocusElement(action.ActionId, action.Target), ct).ConfigureAwait(false);
            if (!focusRes.Success) return focusRes;
        }

        return await _keyboard.TypeTextAsync(action.ActionId, action.Text, ct).ConfigureAwait(false);
    }

    private static Task<T> RunStaAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "OrbitDesktopInteraction-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
