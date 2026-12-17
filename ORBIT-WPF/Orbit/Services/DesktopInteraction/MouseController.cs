using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopInteraction;

public sealed class MouseController
{
    private readonly IInputSimulator _simulator;
    private readonly DesktopInteractionOptions _options;

    public MouseController(IInputSimulator simulator, DesktopInteractionOptions? options = null)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _options = options ?? new DesktopInteractionOptions();
    }

    public bool IsWithinVirtualScreen(int x, int y) =>
        _simulator.GetVirtualScreenBounds().Contains(x, y);

    public async Task<DesktopActionResult> MoveAbsoluteAsync(string actionId, int x, int y, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bounds = _simulator.GetVirtualScreenBounds();
        if (!bounds.Contains(x, y))
        {
            return new DesktopActionResult(actionId, false, "Input", $"Coordinates ({x},{y}) are outside virtual display bounds ({bounds.Left},{bounds.Top},{bounds.Width}x{bounds.Height}).", "OUT_OF_BOUNDS");
        }

        if (!_simulator.MoveCursorAbsolute(x, y))
        {
            return new DesktopActionResult(actionId, false, "Input", "SetCursorPos failed.", "INPUT_FAILED");
        }

        await Task.Delay(10, ct).ConfigureAwait(false);
        return new DesktopActionResult(actionId, true, "Input", $"Moved pointer to ({x},{y}).");
    }

    public async Task<DesktopActionResult> MoveRelativeAsync(string actionId, int dx, int dy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (curX, curY) = _simulator.GetCursorPosition();
        return await MoveAbsoluteAsync(actionId, curX + dx, curY + dy, ct).ConfigureAwait(false);
    }

    public async Task<DesktopActionResult> ClickAsync(
        string actionId,
        int x,
        int y,
        DesktopMouseButton button,
        int clickCount,
        CancellationToken ct)
    {
        if (clickCount < 1 || clickCount > 2)
        {
            return new DesktopActionResult(actionId, false, "CoordinateFallback", "ClickCount must be 1 or 2.", "INVALID_ARGS");
        }

        var moveRes = await MoveAbsoluteAsync(actionId, x, y, ct).ConfigureAwait(false);
        if (!moveRes.Success) return moveRes;

        for (int i = 0; i < clickCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!_simulator.MouseButtonDown(button))
            {
                _simulator.ReleaseAllHeldInputs();
                return new DesktopActionResult(actionId, false, "CoordinateFallback", "Mouse down blocked by Windows.", "INPUT_BLOCKED");
            }
            await Task.Delay(20, ct).ConfigureAwait(false);
            _simulator.MouseButtonUp(button);
            if (i + 1 < clickCount)
            {
                await Task.Delay(40, ct).ConfigureAwait(false);
            }
        }

        return new DesktopActionResult(actionId, true, "CoordinateFallback", $"Clicked {button} ({clickCount}x) at ({x},{y}).");
    }

    public Task<DesktopActionResult> ScrollAsync(string actionId, int deltaX, int deltaY, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int clampedX = Math.Clamp(deltaX, -_options.MaxScrollDelta, _options.MaxScrollDelta);
        int clampedY = Math.Clamp(deltaY, -_options.MaxScrollDelta, _options.MaxScrollDelta);
        if (clampedX == 0 && clampedY == 0)
        {
            return Task.FromResult(new DesktopActionResult(actionId, false, "Input", "Scroll delta cannot be zero.", "INVALID_ARGS"));
        }

        bool ok = _simulator.MouseScroll(clampedX, clampedY);
        return Task.FromResult(ok
            ? new DesktopActionResult(actionId, true, "Input", $"Scrolled (dx={clampedX}, dy={clampedY}).")
            : new DesktopActionResult(actionId, false, "Input", "Mouse scroll failed.", "INPUT_FAILED"));
    }

    public async Task<DesktopActionResult> DragAndDropAsync(
        string actionId,
        int startX,
        int startY,
        int endX,
        int endY,
        DesktopMouseButton button,
        CancellationToken ct)
    {
        var bounds = _simulator.GetVirtualScreenBounds();
        if (!bounds.Contains(startX, startY) || !bounds.Contains(endX, endY))
        {
            return new DesktopActionResult(actionId, false, "Input", "Drag start or end coordinates are outside display bounds.", "OUT_OF_BOUNDS");
        }

        var moveStart = await MoveAbsoluteAsync(actionId, startX, startY, ct).ConfigureAwait(false);
        if (!moveStart.Success) return moveStart;

        if (!_simulator.MouseButtonDown(button))
        {
            return new DesktopActionResult(actionId, false, "Input", "Drag mouse down failed.", "INPUT_FAILED");
        }

        try
        {
            const int steps = 10;
            int stepDelay = Math.Max(10, Math.Min(50, _options.MaxDragDurationMs / steps));
            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                int ix = startX + ((endX - startX) * i) / steps;
                int iy = startY + ((endY - startY) * i) / steps;
                _simulator.MoveCursorAbsolute(ix, iy);
                await Task.Delay(stepDelay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _simulator.MouseButtonUp(button);
        }

        return new DesktopActionResult(actionId, true, "Input", $"Dragged from ({startX},{startY}) to ({endX},{endY}).");
    }
}
