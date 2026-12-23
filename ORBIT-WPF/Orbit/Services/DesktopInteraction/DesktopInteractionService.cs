using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public interface IDesktopInteractionService
{
    Task<DesktopActionResult> ExecuteActionAsync(DesktopAction action, CancellationToken cancellationToken = default);
    void ReleaseAllInputs();
    bool RestoreWindowFocus(long windowHandle) => false;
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
    private readonly IDesktopAppService? _appService;
    private readonly IDesktopVisualOverlayService? _visualOverlay;
    private readonly Func<bool>? _isPaintCanvasActive;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public DesktopInteractionService(
        IInputSimulator simulator,
        IUiAutomationInteractionProvider uia,
        DesktopInteractionOptions? options = null,
        IAiCursorOverlayService? cursorOverlay = null,
        IDesktopAppService? appService = null,
        IDesktopVisualOverlayService? visualOverlay = null,
        Func<bool>? isPaintCanvasActive = null)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _uia = uia ?? throw new ArgumentNullException(nameof(uia));
        var opts = options ?? new DesktopInteractionOptions();
        _mouse = new MouseController(_simulator, opts, cursorOverlay);
        _keyboard = new KeyboardController(_simulator, opts);
        _appService = appService;
        _visualOverlay = visualOverlay;
        _isPaintCanvasActive = isPaintCanvasActive;
    }

    public void ReleaseAllInputs() => _simulator.ReleaseAllHeldInputs();

    public bool RestoreWindowFocus(long windowHandle)
    {
        if (windowHandle <= 0) return false;

        try
        {
            if (_appService != null)
            {
                var res = _appService.FocusWindow(windowHandle);
                if (res.Success) return true;
            }

            IntPtr hwnd = new(windowHandle);
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }
            return SetForegroundWindow(hwnd);
        }
        catch
        {
            return false;
        }
    }

    public async Task<DesktopActionResult> ExecuteActionAsync(DesktopAction action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        switch (action.Type)
        {
            case DesktopActionType.MoveMouse:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "Input", "MoveMouse requires X and Y.", "INVALID_ARGS");
                var (moveX, moveY) = ResolveCoordinates(action.X.Value, action.Y.Value, action.UseNormalizedCoordinates);
                return await _mouse.MoveAbsoluteAsync(action.ActionId, moveX, moveY, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.MoveMouseRelative:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "Input", "MoveMouseRelative requires delta X and Y.", "INVALID_ARGS");
                return await _mouse.MoveRelativeAsync(action.ActionId, action.X.Value, action.Y.Value, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.MovePath:
                return await ExecuteMovePathAsync(action, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.ClickCoordinates:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopActionResult(action.ActionId, false, "CoordinateFallback", "ClickCoordinates requires X and Y.", "INVALID_ARGS");
                var (clickX, clickY) = ResolveCoordinates(action.X.Value, action.Y.Value, action.UseNormalizedCoordinates);
                return await _mouse.ClickAsync(action.ActionId, clickX, clickY, action.Button, action.ClickCount, cancellationToken).ConfigureAwait(false);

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
                var (dragStartX, dragStartY) = ResolveCoordinates(action.X.Value, action.Y.Value, action.UseNormalizedCoordinates);
                var (dragEndX, dragEndY) = ResolveCoordinates(action.EndX.Value, action.EndY.Value, action.UseNormalizedCoordinates);
                return await _mouse.DragAndDropAsync(action.ActionId, dragStartX, dragStartY, dragEndX, dragEndY, action.Button, cancellationToken).ConfigureAwait(false);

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

            case DesktopActionType.LaunchApp:
                if (_appService == null)
                    return new DesktopActionResult(action.ActionId, false, "AppService", "Application service unavailable.", "APP_SERVICE_UNAVAILABLE");
                string launchQuery = action.AppQuery ?? action.Text ?? string.Empty;
                var launchRes = await _appService.LaunchBestActualAppAsync(launchQuery, cancellationToken: cancellationToken).ConfigureAwait(false);
                bool appMissing = !launchRes.Success &&
                                  (launchRes.Message.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) ||
                                   launchRes.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
                return new DesktopActionResult(
                    action.ActionId,
                    launchRes.Success,
                    "AppService",
                    launchRes.Message,
                    launchRes.Success ? null : (appMissing ? "APP_NOT_FOUND" : "APP_LAUNCH_FAILED"));

            case DesktopActionType.FocusWindow:
                if (_appService == null)
                    return new DesktopActionResult(action.ActionId, false, "AppService", "Application service unavailable.", "APP_SERVICE_UNAVAILABLE");
                var focusRes = _appService.FocusWindow(action.WindowHandle, action.AppQuery ?? action.Text);
                return new DesktopActionResult(
                    action.ActionId,
                    focusRes.Success,
                    "AppService",
                    focusRes.Message,
                    focusRes.Success ? null : "WINDOW_FOCUS_FAILED");

            case DesktopActionType.Wait:
                int waitMs = Math.Clamp(action.WaitMs ?? 250, 10, 10_000);
                await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
                return new DesktopActionResult(action.ActionId, true, "Wait", $"Waited {waitMs}ms.");

            case DesktopActionType.OverlayLabel:
                if (_visualOverlay == null)
                    return new DesktopActionResult(action.ActionId, false, "Overlay", "Visual overlay unavailable.", "OVERLAY_UNAVAILABLE");
                _visualOverlay.ShowLabel(action.X ?? 500, action.Y ?? 500, action.Text ?? string.Empty, action.Color);
                return new DesktopActionResult(action.ActionId, true, "Overlay", $"Displayed live card label '{action.Text}' at ({action.X},{action.Y}).");

            case DesktopActionType.OverlayBox:
                if (action.AnimateFill)
                {
                    return await ExecuteAnimatedShapeColoringAsync(action, "box", cancellationToken).ConfigureAwait(false);
                }
                return await ExecuteAnimatedShapeOutlineAsync(
                    action,
                    MouseController.BuildPresetShapePoints("box", action.X ?? 0, action.Y ?? 0, action.Width ?? 100, action.Height ?? 100),
                    smoothCurve: false,
                    withArrowHead: false,
                    cancellationToken).ConfigureAwait(false);

            case DesktopActionType.OverlayCircle:
                if (action.AnimateFill)
                {
                    return await ExecuteAnimatedShapeColoringAsync(action, "circle", cancellationToken).ConfigureAwait(false);
                }
                return await ExecuteAnimatedShapeOutlineAsync(
                    action,
                    MouseController.BuildPresetShapePoints("circle", action.X ?? 0, action.Y ?? 0, action.Width ?? 120, action.Height ?? 120),
                    smoothCurve: false,
                    withArrowHead: false,
                    cancellationToken).ConfigureAwait(false);

            case DesktopActionType.OverlayColorShape:
                return await ExecuteAnimatedShapeColoringAsync(action, action.ShapeKind ?? "circle", cancellationToken).ConfigureAwait(false);

            case DesktopActionType.OverlayLine:
                return await ExecuteAnimatedShapeOutlineAsync(
                    action,
                    [(action.X ?? 0, action.Y ?? 0), (action.EndX ?? 500, action.EndY ?? 500)],
                    smoothCurve: false,
                    withArrowHead: false,
                    cancellationToken).ConfigureAwait(false);

            case DesktopActionType.OverlayArrow:
                return await ExecuteAnimatedShapeOutlineAsync(
                    action,
                    [(action.X ?? 0, action.Y ?? 0), (action.EndX ?? 500, action.EndY ?? 500)],
                    smoothCurve: false,
                    withArrowHead: true,
                    cancellationToken).ConfigureAwait(false);

            case DesktopActionType.DrawPath:
                return await ExecuteDrawPathAsync(action, cancellationToken).ConfigureAwait(false);

            case DesktopActionType.ClearOverlay:
                _visualOverlay?.Clear();
                return new DesktopActionResult(action.ActionId, true, "Overlay", "Cleared live visual overlays.");

            default:
                return new DesktopActionResult(action.ActionId, false, "None", $"Unsupported action type '{action.Type}'.", "UNSUPPORTED_ACTION");
        }
    }

    private async Task<DesktopActionResult> ExecuteAnimatedShapeOutlineAsync(
        DesktopAction action,
        IReadOnlyList<(int NormX, int NormY)> points,
        bool smoothCurve,
        bool withArrowHead,
        CancellationToken ct)
    {
        bool useRealMouse = action.PressMouse ?? IsPaintCanvasForeground();
        if (useRealMouse)
        {
            return await _mouse.DrawPathAsync(
                action.ActionId,
                points,
                smoothCurve,
                action.Color,
                pressMouse: true,
                onSegment: null,
                onComplete: null,
                ct).ConfigureAwait(false);
        }

        if (_visualOverlay == null)
        {
            return new DesktopActionResult(action.ActionId, false, "Overlay", "Visual overlay unavailable.", "OVERLAY_UNAVAILABLE");
        }

        string pathId = _visualOverlay.BeginAnimatedPath(action.Text, action.Color, action.StrokeThickness);
        var (tailX, tailY) = points[0];
        var (tipX, tipY) = points[^1];
        return await _mouse.DrawPathAsync(
            action.ActionId,
            points,
            smoothCurve,
            action.Color,
            pressMouse: false,
            onSegment: (fx, fy, tx, ty) => _visualOverlay.AddAnimatedPathSegment(pathId, fx, fy, tx, ty, action.Color, action.StrokeThickness),
            onComplete: () => _visualOverlay.CompleteAnimatedPath(pathId, withArrowHead, tailX, tailY, tipX, tipY),
            ct).ConfigureAwait(false);
    }

    private Task<DesktopActionResult> ExecuteMovePathAsync(DesktopAction action, CancellationToken ct)
    {
        IReadOnlyList<(int NormX, int NormY)> points;
        bool smoothCurve = action.SmoothPath;

        if (action.PathPoints != null && action.PathPoints.Count >= 2)
        {
            points = action.PathPoints;
        }
        else
        {
            string preset = action.ShapeKind ?? "circle";
            points = MouseController.BuildPresetShapePoints(
                preset,
                action.X ?? 350,
                action.Y ?? 300,
                action.Width ?? 200,
                action.Height ?? 200,
                action.StartAngleDeg,
                action.EndAngleDeg,
                circleSegments: 48);
            smoothCurve = false; // Preset trig points are already densely sampled for smooth continuous cursor motion
        }

        return _mouse.MovePathAsync(action.ActionId, points, smoothCurve, action.Loops, ct);
    }

    private Task<DesktopActionResult> ExecuteDrawPathAsync(DesktopAction action, CancellationToken ct)
    {
        IReadOnlyList<(int NormX, int NormY)> points;
        bool smoothCurve = action.SmoothPath;

        if (action.PathPoints != null && action.PathPoints.Count >= 2)
        {
            points = action.PathPoints;
        }
        else
        {
            string preset = action.ShapeKind ?? "arc";
            points = MouseController.BuildPresetShapePoints(
                preset,
                action.X ?? 350,
                action.Y ?? 300,
                action.Width ?? 200,
                action.Height ?? 200,
                action.StartAngleDeg,
                action.EndAngleDeg);
            smoothCurve = false; // Preset trig/rect points are already densely sampled
        }

        return ExecuteAnimatedShapeOutlineAsync(action, points, smoothCurve, withArrowHead: false, ct);
    }

    private bool IsPaintCanvasForeground()
    {
        if (_isPaintCanvasActive != null)
        {
            return _isPaintCanvasActive();
        }

        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName.ToLowerInvariant();
            return name is "mspaint" or "mspaint3d" or "paintdotnet";
        }
        catch
        {
            return false;
        }
    }

    private async Task<DesktopActionResult> ExecuteAnimatedShapeColoringAsync(
        DesktopAction action,
        string shapeKind,
        CancellationToken ct)
    {
        int nx = action.X ?? 350;
        int ny = action.Y ?? 300;
        int nw = action.Width ?? 200;
        int nh = action.Height ?? 200;

        bool useRealMouse = action.PressMouse ?? IsPaintCanvasForeground();
        if (useRealMouse)
        {
            // Real canvas app coloring (e.g., MS Paint): hold left button and sweep brush strokes inside shape bounds
            return await _mouse.ColorInsideShapeAsync(
                action.ActionId,
                shapeKind,
                nx,
                ny,
                nw,
                nh,
                action.Color,
                pressMouseWhileColoring: true,
                onBrushSegment: null,
                onComplete: null,
                ct,
                polygonPoints: action.PathPoints).ConfigureAwait(false);
        }

        if (_visualOverlay == null)
        {
            return new DesktopActionResult(action.ActionId, false, "Overlay", "Visual overlay unavailable.", "OVERLAY_UNAVAILABLE");
        }

        string shapeId = _visualOverlay.BeginColorableShape(
            shapeKind, nx, ny, nw, nh, action.Text, action.Color,
            polygonPoints: action.PathPoints,
            drawOutline: action.SmoothPath == false); // drawOutline=false when coloring an already-drawn outline
        return await _mouse.ColorInsideShapeAsync(
            action.ActionId,
            shapeKind,
            nx,
            ny,
            nw,
            nh,
            action.Color,
            pressMouseWhileColoring: false,
            onBrushSegment: (fx, fy, tx, ty) => _visualOverlay.AddColoringBrushStroke(shapeId, fx, fy, tx, ty, action.Color),
            onComplete: () => _visualOverlay.CompleteColorableShape(shapeId),
            ct,
            polygonPoints: action.PathPoints).ConfigureAwait(false);
    }

    private (int X, int Y) ResolveCoordinates(int x, int y, bool useNormalized)
    {
        if (!useNormalized)
        {
            return (x, y);
        }

        var vs = _simulator.GetVirtualScreenBounds();
        return CoordinateConverter.NormalizedToPhysical(x, y, vs.Left, vs.Top, vs.Width, vs.Height);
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
