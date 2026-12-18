using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public sealed class MouseController
{
    private const double MidMotionUserTakeoverDriftPx = 26.0;

    private readonly IInputSimulator _simulator;
    private readonly DesktopInteractionOptions _options;
    private readonly IAiCursorOverlayService? _cursorOverlay;

    public MouseController(
        IInputSimulator simulator,
        DesktopInteractionOptions? options = null,
        IAiCursorOverlayService? cursorOverlay = null)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _options = options ?? new DesktopInteractionOptions();
        _cursorOverlay = cursorOverlay;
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

        // Smooth, unhurried, human-watchable cursor glide with subtle natural arc
        var (startX, startY) = _simulator.GetCursorPosition();
        _cursorOverlay?.ShowMove(startX, startY);

        double dx = x - startX;
        double dy = y - startY;
        double dist = Math.Sqrt((dx * dx) + (dy * dy));

        if (dist > 14.0 && bounds.Contains(startX, startY) && _options.MaxCursorGlideDurationMs > 0)
        {
            int frameMs = Math.Max(1, _options.CursorGlideFrameMs);
            int minDur = Math.Max(0, _options.MinCursorGlideDurationMs);
            int maxDur = Math.Max(minDur, _options.MaxCursorGlideDurationMs);
            int durationMs = Math.Clamp((int)Math.Round(minDur + (dist * 0.45)), minDur, maxDur);
            int steps = Math.Clamp(durationMs / frameMs, 10, 60);

            // Unit perpendicular vector for a subtle natural curve
            double perpX = -dy / dist;
            double perpY = dx / dist;
            double arcAmplitude = Math.Min(20.0, dist * 0.035);

            int lastTargetX = startX;
            int lastTargetY = startY;

            for (int i = 1; i < steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (DidUserNudgePointer(lastTargetX, lastTargetY))
                {
                    _cursorOverlay?.HideImmediate();
                    return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
                }

                double t = (double)i / steps;
                double eased = CubicEaseInOut(t);
                double arc = Math.Sin(t * Math.PI) * arcAmplitude;

                int ix = ClampToBoundsX(bounds, (int)Math.Round(startX + (dx * eased) + (perpX * arc)));
                int iy = ClampToBoundsY(bounds, (int)Math.Round(startY + (dy * eased) + (perpY * arc)));

                _simulator.MoveCursorAbsolute(ix, iy);
                _cursorOverlay?.ShowMove(ix, iy);
                lastTargetX = ix;
                lastTargetY = iy;

                if (_options.CursorGlideFrameMs > 0)
                {
                    await Task.Delay(_options.CursorGlideFrameMs, ct).ConfigureAwait(false);
                }
            }

            if (DidUserNudgePointer(lastTargetX, lastTargetY))
            {
                _cursorOverlay?.HideImmediate();
                return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
            }
        }

        if (!_simulator.MoveCursorAbsolute(x, y))
        {
            return new DesktopActionResult(actionId, false, "Input", "SetCursorPos failed.", "INPUT_FAILED");
        }
        _cursorOverlay?.ShowMove(x, y);

        var (obsX, obsY) = _simulator.GetCursorPosition();
        if (Math.Abs(obsX - x) > 2 || Math.Abs(obsY - y) > 2)
        {
            // Retry once (OpenSky alignWindowsPointer parity)
            _simulator.MoveCursorAbsolute(x, y);
            (obsX, obsY) = _simulator.GetCursorPosition();
            if (Math.Abs(obsX - x) > 4 || Math.Abs(obsY - y) > 4)
            {
                return new DesktopActionResult(actionId, false, "Input", $"Pointer verification failed: expected ({x},{y}), observed ({obsX},{obsY}).", "POINTER_VERIFICATION_FAILED");
            }
        }

        if (_options.CursorGlideFrameMs > 0)
        {
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
        return new DesktopActionResult(actionId, true, "Input", $"Moved pointer to ({obsX},{obsY}).");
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

        _cursorOverlay?.ShowClick(x, y, button);

        for (int i = 0; i < clickCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!_simulator.MouseButtonDown(button))
            {
                _simulator.ReleaseAllHeldInputs();
                return new DesktopActionResult(actionId, false, "CoordinateFallback", "Mouse down blocked by Windows.", "INPUT_BLOCKED");
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
            _simulator.MouseButtonUp(button);
            if (i + 1 < clickCount)
            {
                await Task.Delay(45, ct).ConfigureAwait(false);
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

        int lastTargetX = startX;
        int lastTargetY = startY;
        try
        {
            const int steps = 24;
            int stepDelay = Math.Max(12, Math.Min(35, _options.MaxDragDurationMs / steps));
            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (DidUserNudgePointer(lastTargetX, lastTargetY))
                {
                    _cursorOverlay?.HideImmediate();
                    return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
                }

                double eased = CubicEaseInOut((double)i / steps);
                int ix = startX + (int)Math.Round((endX - startX) * eased);
                int iy = startY + (int)Math.Round((endY - startY) * eased);
                _simulator.MoveCursorAbsolute(ix, iy);
                _cursorOverlay?.ShowMove(ix, iy);
                lastTargetX = ix;
                lastTargetY = iy;
                await Task.Delay(stepDelay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _simulator.MouseButtonUp(button);
        }

        return new DesktopActionResult(actionId, true, "Input", $"Dragged from ({startX},{startY}) to ({endX},{endY}).");
    }

    /// <summary>
    /// Animates the physical cursor in an expressive diagonal zig-zag crayon/brush motion strictly inside
    /// the interior of a rectangle or circle/ellipse (0..1000 normalized space), emitting live brush-stroke
    /// segments directly underneath the moving cursor tip.
    /// </summary>
    public async Task<DesktopActionResult> ColorInsideShapeAsync(
        string actionId,
        string shapeKind,
        int normX,
        int normY,
        int normWidth,
        int normHeight,
        string? colorName,
        bool pressMouseWhileColoring,
        Action<int, int, int, int>? onBrushSegment,
        Action? onComplete,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bounds = _simulator.GetVirtualScreenBounds();
        var waypoints = BuildDiagonalColoringWaypoints(shapeKind, normX, normY, normWidth, normHeight);
        if (waypoints.Count < 2)
        {
            return new DesktopActionResult(actionId, false, "Overlay", "Shape is too small to color.", "INVALID_ARGS");
        }

        var (firstNormX, firstNormY) = waypoints[0];
        var (firstPhysX, firstPhysY) = CoordinateConverter.NormalizedToPhysical(
            firstNormX, firstNormY, bounds.Left, bounds.Top, bounds.Width, bounds.Height);

        var moveStart = await MoveAbsoluteAsync(actionId, firstPhysX, firstPhysY, ct).ConfigureAwait(false);
        if (!moveStart.Success) return moveStart;

        _cursorOverlay?.SetColoringMode(true, colorName);
        bool buttonHeld = false;

        try
        {
            if (pressMouseWhileColoring)
            {
                buttonHeld = _simulator.MouseButtonDown(DesktopMouseButton.Left);
            }

            int prevNormX = firstNormX;
            int prevNormY = firstNormY;
            int lastPhysX = firstPhysX;
            int lastPhysY = firstPhysY;

            for (int w = 1; w < waypoints.Count; w++)
            {
                var (targetNormX, targetNormY) = waypoints[w];

                // Subdivide longer diagonal sweeps into 3 smooth brush sub-strokes so the hand-coloring motion looks fluid
                double normDist = Math.Sqrt(
                    (targetNormX - prevNormX) * (targetNormX - prevNormX) +
                    (targetNormY - prevNormY) * (targetNormY - prevNormY));
                int subSteps = Math.Clamp((int)Math.Ceiling(normDist / 45.0), 1, 4);

                int segStartNormX = prevNormX;
                int segStartNormY = prevNormY;

                for (int s = 1; s <= subSteps; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (DidUserNudgePointer(lastPhysX, lastPhysY))
                    {
                        _cursorOverlay?.HideImmediate();
                        return new DesktopActionResult(actionId, false, "Overlay", "Interrupted: User took control.", "USER_TAKEOVER");
                    }

                    double t = (double)s / subSteps;
                    double eased = SineEaseInOut(t);
                    int curNormX = Math.Clamp((int)Math.Round(segStartNormX + (targetNormX - segStartNormX) * eased), 0, 1000);
                    int curNormY = Math.Clamp((int)Math.Round(segStartNormY + (targetNormY - segStartNormY) * eased), 0, 1000);

                    var (physX, physY) = CoordinateConverter.NormalizedToPhysical(
                        curNormX, curNormY, bounds.Left, bounds.Top, bounds.Width, bounds.Height);

                    physX = ClampToBoundsX(bounds, physX);
                    physY = ClampToBoundsY(bounds, physY);

                    _simulator.MoveCursorAbsolute(physX, physY);
                    _cursorOverlay?.ShowMove(physX, physY);
                    onBrushSegment?.Invoke(prevNormX, prevNormY, curNormX, curNormY);

                    prevNormX = curNormX;
                    prevNormY = curNormY;
                    lastPhysX = physX;
                    lastPhysY = physY;

                    if (_options.ColoringFrameMs > 0)
                    {
                        await Task.Delay(_options.ColoringFrameMs, ct).ConfigureAwait(false);
                    }
                }
            }

            onComplete?.Invoke();
            return new DesktopActionResult(
                actionId,
                true,
                "Overlay",
                $"Colored inside {shapeKind} at ({normX},{normY},{normWidth}x{normHeight}) with animated cursor strokes.");
        }
        finally
        {
            if (buttonHeld)
            {
                _simulator.MouseButtonUp(DesktopMouseButton.Left);
            }
            _cursorOverlay?.SetColoringMode(false);
        }
    }

    internal static IReadOnlyList<(int NormX, int NormY)> BuildDiagonalColoringWaypoints(
        string? shapeKind,
        int normX,
        int normY,
        int normW,
        int normH)
    {
        bool isCircle = !string.IsNullOrWhiteSpace(shapeKind) &&
                        shapeKind.Trim().ToLowerInvariant() is "circle" or "ellipse" or "oval" or "round";

        double cx = normX + (normW / 2.0);
        double cy = normY + (normH / 2.0);
        double rx = Math.Max(4.0, (normW / 2.0) * 0.88);
        double ry = Math.Max(4.0, (normH / 2.0) * 0.88);

        int sweepCount = Math.Clamp((int)Math.Round(Math.Max(normW, normH) / 22.0), 8, 13);
        var pts = new List<(int NormX, int NormY)>(sweepCount * 2);

        if (isCircle)
        {
            // Rotate parallel chords across the unit disk by -28 deg so every diagonal crayon sweep
            // hugs the curved ellipse interior without ever spilling outside the circle!
            const double angle = -28.0 * Math.PI / 180.0;
            double cosA = Math.Cos(angle);
            double sinA = Math.Sin(angle);

            for (int i = 0; i < sweepCount; i++)
            {
                double frac = sweepCount == 1 ? 0.0 : (double)i / (sweepCount - 1);
                double s = -0.86 + (1.72 * frac);
                double tSpan = Math.Sqrt(Math.Max(0.0, 1.0 - (s * s))) * 0.94;

                double tStart = (i % 2 == 0) ? -tSpan : tSpan;
                double tEnd = -tStart;

                double u1 = (s * cosA) - (tStart * sinA);
                double v1 = (s * sinA) + (tStart * cosA);
                double u2 = (s * cosA) - (tEnd * sinA);
                double v2 = (s * sinA) + (tEnd * cosA);

                pts.Add((ClampNorm(cx + rx * u1), ClampNorm(cy + ry * v1)));
                pts.Add((ClampNorm(cx + rx * u2), ClampNorm(cy + ry * v2)));
            }
        }
        else
        {
            // Diagonal crayon sweeps u + 0.55*v = c across the inset rectangle [-1, 1] x [-1, 1]
            const double slope = 0.55;
            const double maxC = 1.0 + slope; // 1.55

            for (int i = 0; i < sweepCount; i++)
            {
                double frac = sweepCount == 1 ? 0.5 : (double)i / (sweepCount - 1);
                double c = (-maxC * 0.86) + (2.0 * maxC * 0.86 * frac);

                // Intersect u + slope * v = c with u in [-1,1], v in [-1,1]
                double uMin = Math.Max(-1.0, c - slope);
                double uMax = Math.Min(1.0, c + slope);
                if (uMin > uMax) continue;

                double vAtMin = Math.Clamp((c - uMin) / slope, -1.0, 1.0);
                double vAtMax = Math.Clamp((c - uMax) / slope, -1.0, 1.0);

                if (i % 2 == 0)
                {
                    pts.Add((ClampNorm(cx + rx * uMin), ClampNorm(cy + ry * vAtMin)));
                    pts.Add((ClampNorm(cx + rx * uMax), ClampNorm(cy + ry * vAtMax)));
                }
                else
                {
                    pts.Add((ClampNorm(cx + rx * uMax), ClampNorm(cy + ry * vAtMax)));
                    pts.Add((ClampNorm(cx + rx * uMin), ClampNorm(cy + ry * vAtMin)));
                }
            }
        }

        return pts;
    }

    private bool DidUserNudgePointer(int expectedX, int expectedY)
    {
        var (curX, curY) = _simulator.GetCursorPosition();
        double dx = curX - expectedX;
        double dy = curY - expectedY;
        return ((dx * dx) + (dy * dy)) > (MidMotionUserTakeoverDriftPx * MidMotionUserTakeoverDriftPx);
    }

    private static double CubicEaseInOut(double t) =>
        t < 0.5
            ? 4.0 * t * t * t
            : 1.0 - (Math.Pow((-2.0 * t) + 2.0, 3.0) / 2.0);

    private static double SineEaseInOut(double t) =>
        -(Math.Cos(Math.PI * t) - 1.0) / 2.0;

    private static int ClampNorm(double val) =>
        Math.Clamp((int)Math.Round(val), 0, 1000);

    private static int ClampToBoundsX(VirtualScreenBounds b, int x) =>
        b.Width > 0 ? Math.Clamp(x, b.Left, b.Left + b.Width - 1) : x;

    private static int ClampToBoundsY(VirtualScreenBounds b, int y) =>
        b.Height > 0 ? Math.Clamp(y, b.Top, b.Top + b.Height - 1) : y;
}
