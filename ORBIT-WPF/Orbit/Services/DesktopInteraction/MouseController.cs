using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public sealed class MouseController
{
    private const double MidMotionUserTakeoverDriftPx = 180.0;
    private const int ConsecutiveDriftSamplesRequired = 3;
    private int _consecutiveDriftCount;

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
        _consecutiveDriftCount = 0;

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
                if (DidUserNudgePointer(lastTargetX, lastTargetY, nameof(MoveAbsoluteAsync)))
                {
                    _cursorOverlay?.HideImmediate();
                    return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
                }

                double t = (double)i / steps;
                double eased = CubicEaseInOut(t);
                double arc = Math.Sin(t * Math.PI) * arcAmplitude;

                int ix = ClampToBoundsX(bounds, (int)Math.Round(startX + (dx * eased) + (perpX * arc)));
                int iy = ClampToBoundsY(bounds, (int)Math.Round(startY + (dy * eased) + (perpY * arc)));

                if (_simulator.MoveCursorAbsolute(ix, iy))
                {
                    var (obsStepX, obsStepY) = _simulator.GetCursorPosition();
                    _cursorOverlay?.ShowMove(obsStepX, obsStepY);
                    lastTargetX = obsStepX;
                    lastTargetY = obsStepY;
                }

                if (_options.CursorGlideFrameMs > 0)
                {
                    await Task.Delay(_options.CursorGlideFrameMs, ct).ConfigureAwait(false);
                }
            }

            if (DidUserNudgePointer(lastTargetX, lastTargetY, nameof(MoveAbsoluteAsync)))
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
                if (DidUserNudgePointer(lastTargetX, lastTargetY, nameof(DragAndDropAsync)))
                {
                    _cursorOverlay?.HideImmediate();
                    return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
                }

                double eased = CubicEaseInOut((double)i / steps);
                int ix = startX + (int)Math.Round((endX - startX) * eased);
                int iy = startY + (int)Math.Round((endY - startY) * eased);
                if (_simulator.MoveCursorAbsolute(ix, iy))
                {
                    var (obsStepX, obsStepY) = _simulator.GetCursorPosition();
                    _cursorOverlay?.ShowMove(obsStepX, obsStepY);
                    lastTargetX = obsStepX;
                    lastTargetY = obsStepY;
                }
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
        CancellationToken ct,
        IReadOnlyList<(int NormX, int NormY)>? polygonPoints = null)
    {
        ct.ThrowIfCancellationRequested();
        var bounds = _simulator.GetVirtualScreenBounds();
        var waypoints = polygonPoints != null && polygonPoints.Count >= 3
            ? BuildPolygonScanlineWaypoints(polygonPoints)
            : BuildDiagonalColoringWaypoints(shapeKind, normX, normY, normWidth, normHeight);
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
                    if (DidUserNudgePointer(lastPhysX, lastPhysY, nameof(ColorInsideShapeAsync)))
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

                    if (_simulator.MoveCursorAbsolute(physX, physY))
                    {
                        var (obsStepX, obsStepY) = _simulator.GetCursorPosition();
                        _cursorOverlay?.ShowMove(obsStepX, obsStepY);
                        lastPhysX = obsStepX;
                        lastPhysY = obsStepY;
                    }
                    onBrushSegment?.Invoke(prevNormX, prevNormY, curNormX, curNormY);

                    prevNormX = curNormX;
                    prevNormY = curNormY;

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

    internal static IReadOnlyList<(int NormX, int NormY)> BuildPolygonScanlineWaypoints(
        IReadOnlyList<(int NormX, int NormY)> polygonPoints)
    {
        if (polygonPoints.Count < 3) return Array.Empty<(int, int)>();

        // Rotate polygon by -28 deg so diagonal scanlines sweep edge-to-edge like natural crayon shading
        const double angle = -28.0 * Math.PI / 180.0;
        double cosA = Math.Cos(angle);
        double sinA = Math.Sin(angle);

        var rot = new (double U, double V)[polygonPoints.Count];
        double minV = double.MaxValue, maxV = double.MinValue;
        for (int i = 0; i < polygonPoints.Count; i++)
        {
            double x = polygonPoints[i].NormX;
            double y = polygonPoints[i].NormY;
            double u = (x * cosA) - (y * sinA);
            double v = (x * sinA) + (y * cosA);
            rot[i] = (u, v);
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        double spanV = maxV - minV;
        if (spanV < 2.0) return Array.Empty<(int, int)>();

        int sweepCount = Math.Clamp((int)Math.Round(spanV / 16.0), 10, 18);
        var pts = new List<(int NormX, int NormY)>(sweepCount * 2);
        var hits = new List<double>(8);

        for (int i = 0; i < sweepCount; i++)
        {
            double frac = (i + 0.25) / (sweepCount - 0.5);
            double vScan = minV + (spanV * Math.Clamp(frac, 0.02, 0.98));
            hits.Clear();

            for (int e = 0; e < rot.Length; e++)
            {
                var a = rot[e];
                var b = rot[(e + 1) % rot.Length];
                if ((a.V <= vScan && b.V > vScan) || (b.V <= vScan && a.V > vScan))
                {
                    double t = (vScan - a.V) / (b.V - a.V);
                    hits.Add(a.U + t * (b.U - a.U));
                }
            }

            if (hits.Count < 2) continue;
            hits.Sort();

            // Sweep edge-to-edge across each interior span [hits[0], hits[1]] (and any additional even-odd spans)
            for (int k = 0; k + 1 < hits.Count; k += 2)
            {
                double uStart = (i % 2 == 0) ? hits[k] : hits[k + 1];
                double uEnd = (i % 2 == 0) ? hits[k + 1] : hits[k];

                double x1 = (uStart * cosA) + (vScan * sinA);
                double y1 = (-uStart * sinA) + (vScan * cosA);
                double x2 = (uEnd * cosA) + (vScan * sinA);
                double y2 = (-uEnd * sinA) + (vScan * cosA);

                pts.Add((ClampNorm(x1), ClampNorm(y1)));
                pts.Add((ClampNorm(x2), ClampNorm(y2)));
            }
        }

        return pts;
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
        // Use 0.99 of half-size so sweeps reach all the way to the outline edge-to-edge
        double rx = Math.Max(4.0, (normW / 2.0) * 0.99);
        double ry = Math.Max(4.0, (normH / 2.0) * 0.99);

        int sweepCount = Math.Clamp((int)Math.Round(Math.Max(normW, normH) / 16.0), 10, 18);
        var pts = new List<(int NormX, int NormY)>(sweepCount * 2);

        if (isCircle)
        {
            // Rotate parallel chords across the unit disk by -28 deg so every diagonal crayon sweep
            // reaches edge-to-edge inside the exact ellipse boundary without spilling outside.
            const double angle = -28.0 * Math.PI / 180.0;
            double cosA = Math.Cos(angle);
            double sinA = Math.Sin(angle);

            for (int i = 0; i < sweepCount; i++)
            {
                double frac = sweepCount == 1 ? 0.5 : (double)i / (sweepCount - 1);
                double s = -0.96 + (1.92 * frac);
                double tSpan = Math.Sqrt(Math.Max(0.0, 1.0 - (s * s))) * 0.99;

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
            // Diagonal crayon sweeps u + 0.55*v = c across the full box [-1, 1] x [-1, 1] edge-to-edge
            const double slope = 0.55;
            const double maxC = 1.0 + slope; // 1.55

            for (int i = 0; i < sweepCount; i++)
            {
                double frac = sweepCount == 1 ? 0.5 : (double)i / (sweepCount - 1);
                double c = (-maxC * 0.96) + (2.0 * maxC * 0.96 * frac);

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

    /// <summary>
    /// Traces an open or closed smooth path/curve across 0..1000 normalized coordinates.
    /// When pressMouse is true (e.g. MS Paint active), holds left mouse button down to draw
    /// directly onto the canvas; otherwise animates the purple AI cursor simulating the drawing
    /// onto ORBIT's live screen overlay.
    /// </summary>
    public async Task<DesktopActionResult> DrawPathAsync(
        string actionId,
        IReadOnlyList<(int NormX, int NormY)> rawPoints,
        bool smoothCurve,
        string? colorName,
        bool pressMouse,
        Action<int, int, int, int>? onSegment,
        Action? onComplete,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bounds = _simulator.GetVirtualScreenBounds();
        var points = smoothCurve && rawPoints.Count >= 3
            ? BuildCatmullRomCurve(rawPoints, subdivisionsPerSegment: 5)
            : SubdivideLinearSegments(rawPoints, maxStepNorm: 35.0);

        if (points.Count < 2)
        {
            return new DesktopActionResult(actionId, false, "Input", "DrawPath requires at least 2 points.", "INVALID_ARGS");
        }

        var (startNormX, startNormY) = points[0];
        var (startPhysX, startPhysY) = CoordinateConverter.NormalizedToPhysical(
            startNormX, startNormY, bounds.Left, bounds.Top, bounds.Width, bounds.Height);

        var moveStart = await MoveAbsoluteAsync(actionId, startPhysX, startPhysY, ct).ConfigureAwait(false);
        if (!moveStart.Success) return moveStart;

        _cursorOverlay?.SetColoringMode(true, colorName);
        bool buttonHeld = false;

        try
        {
            if (pressMouse)
            {
                buttonHeld = _simulator.MouseButtonDown(DesktopMouseButton.Left);
                if (!buttonHeld)
                {
                    return new DesktopActionResult(actionId, false, "Input", "Mouse down blocked while starting draw_path.", "INPUT_BLOCKED");
                }
                if (_options.ColoringFrameMs > 0)
                {
                    await Task.Delay(25, ct).ConfigureAwait(false);
                }
            }

            int prevNormX = startNormX;
            int prevNormY = startNormY;
            int lastPhysX = startPhysX;
            int lastPhysY = startPhysY;

            for (int i = 1; i < points.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (DidUserNudgePointer(lastPhysX, lastPhysY, nameof(DrawPathAsync)))
                {
                    _cursorOverlay?.HideImmediate();
                    return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
                }

                var (curNormX, curNormY) = points[i];
                var (physX, physY) = CoordinateConverter.NormalizedToPhysical(
                    curNormX, curNormY, bounds.Left, bounds.Top, bounds.Width, bounds.Height);

                physX = ClampToBoundsX(bounds, physX);
                physY = ClampToBoundsY(bounds, physY);

                if (_simulator.MoveCursorAbsolute(physX, physY))
                {
                    var (obsStepX, obsStepY) = _simulator.GetCursorPosition();
                    _cursorOverlay?.ShowMove(obsStepX, obsStepY);
                    lastPhysX = obsStepX;
                    lastPhysY = obsStepY;
                }
                onSegment?.Invoke(prevNormX, prevNormY, curNormX, curNormY);

                prevNormX = curNormX;
                prevNormY = curNormY;

                if (_options.ColoringFrameMs > 0)
                {
                    await Task.Delay(Math.Max(10, _options.ColoringFrameMs - 4), ct).ConfigureAwait(false);
                }
            }

            onComplete?.Invoke();
            return new DesktopActionResult(
                actionId,
                true,
                pressMouse ? "PaintCanvas" : "Overlay",
                pressMouse
                    ? $"Drew physical curve path ({points.Count} steps) with mouse held."
                    : $"Animated simulated curve drawing ({points.Count} steps) on screen overlay.");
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

    /// <summary>
    /// Smoothly glides the cursor along a continuous curve, circle, arc, or polyline without
    /// clicking, dragging, or drawing on screen overlays (no per-vertex stops or chord wobble).
    /// </summary>
    public async Task<DesktopActionResult> MovePathAsync(
        string actionId,
        IReadOnlyList<(int NormX, int NormY)> rawPoints,
        bool smoothCurve,
        int loops,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bounds = _simulator.GetVirtualScreenBounds();
        var points = smoothCurve && rawPoints.Count >= 3
            ? BuildCatmullRomCurve(rawPoints, subdivisionsPerSegment: 6)
            : SubdivideLinearSegments(rawPoints, maxStepNorm: 25.0);

        if (points.Count < 2)
        {
            return new DesktopActionResult(actionId, false, "Input", "MovePath requires at least 2 points.", "INVALID_ARGS");
        }

        int totalLoops = Math.Clamp(loops, 1, 10);
        var (startNormX, startNormY) = points[0];
        var (startPhysX, startPhysY) = CoordinateConverter.NormalizedToPhysical(
            startNormX, startNormY, bounds.Left, bounds.Top, bounds.Width, bounds.Height);

        var moveStart = await MoveAbsoluteAsync(actionId, startPhysX, startPhysY, ct).ConfigureAwait(false);
        if (!moveStart.Success) return moveStart;

        int lastPhysX = startPhysX;
        int lastPhysY = startPhysY;
        int frameDelayMs = _options.CursorGlideFrameMs > 0 ? Math.Max(10, _options.CursorGlideFrameMs) : 0;
        _consecutiveDriftCount = 0;

        for (int loop = 0; loop < totalLoops; loop++)
        {
            // Skip duplicate seam point between consecutive loops for seamless motion.
            for (int i = 1; i < points.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (DidUserNudgePointer(lastPhysX, lastPhysY, nameof(MovePathAsync)))
                {
                    _cursorOverlay?.HideImmediate();
                    return new DesktopActionResult(actionId, false, "Input", "Interrupted: User took control.", "USER_TAKEOVER");
                }

                var (curNormX, curNormY) = points[i];
                var (physX, physY) = CoordinateConverter.NormalizedToPhysical(
                    curNormX, curNormY, bounds.Left, bounds.Top, bounds.Width, bounds.Height);

                physX = ClampToBoundsX(bounds, physX);
                physY = ClampToBoundsY(bounds, physY);

                if (_simulator.MoveCursorAbsolute(physX, physY))
                {
                    var (obsStepX, obsStepY) = _simulator.GetCursorPosition();
                    _cursorOverlay?.ShowMove(obsStepX, obsStepY);
                    lastPhysX = obsStepX;
                    lastPhysY = obsStepY;
                }

                if (frameDelayMs > 0)
                {
                    await Task.Delay(frameDelayMs, ct).ConfigureAwait(false);
                }
            }
        }

        return new DesktopActionResult(
            actionId,
            true,
            "Input",
            totalLoops > 1
                ? $"Moved pointer smoothly along path ({points.Count} steps x {totalLoops} loops)."
                : $"Moved pointer smoothly along path ({points.Count} steps).");
    }

    internal static IReadOnlyList<(int NormX, int NormY)> BuildPresetShapePoints(
        string preset,
        int normX,
        int normY,
        int normW,
        int normH,
        double? startAngleDeg = null,
        double? endAngleDeg = null,
        int circleSegments = 28)
    {
        string kind = preset.Trim().ToLowerInvariant();
        if (kind is "box" or "rect" or "rectangle" or "square")
        {
            int x2 = Math.Clamp(normX + normW, 0, 1000);
            int y2 = Math.Clamp(normY + normH, 0, 1000);
            return
            [
                (normX, normY),
                (x2, normY),
                (x2, y2),
                (normX, y2),
                (normX, normY)
            ];
        }

        double cx = normX + (normW / 2.0);
        double cy = normY + (normH / 2.0);
        double rx = Math.Max(2.0, normW / 2.0);
        double ry = Math.Max(2.0, normH / 2.0);

        bool isArc = kind is "arc" or "smile" or "curve" or "frown";
        double a0 = startAngleDeg ?? (kind == "frown" ? 200.0 : isArc ? 20.0 : 0.0);
        double a1 = endAngleDeg ?? (kind == "frown" ? 340.0 : isArc ? 160.0 : 360.0);
        int segments = isArc ? Math.Max(18, circleSegments / 2) : Math.Max(12, circleSegments);

        var pts = new List<(int NormX, int NormY)>(segments + 1);
        for (int i = 0; i <= segments; i++)
        {
            double deg = a0 + ((a1 - a0) * i / segments);
            double rad = deg * Math.PI / 180.0;
            pts.Add((ClampNorm(cx + (rx * Math.Cos(rad))), ClampNorm(cy + (ry * Math.Sin(rad)))));
        }
        return pts;
    }

    internal static IReadOnlyList<(int NormX, int NormY)> BuildCatmullRomCurve(
        IReadOnlyList<(int NormX, int NormY)> controlPoints,
        int subdivisionsPerSegment = 5)
    {
        if (controlPoints.Count < 3) return controlPoints;

        var result = new List<(int NormX, int NormY)>(controlPoints.Count * subdivisionsPerSegment);
        for (int i = 0; i < controlPoints.Count - 1; i++)
        {
            var p0 = controlPoints[Math.Max(0, i - 1)];
            var p1 = controlPoints[i];
            var p2 = controlPoints[i + 1];
            var p3 = controlPoints[Math.Min(controlPoints.Count - 1, i + 2)];

            for (int step = 0; step < subdivisionsPerSegment; step++)
            {
                double t = (double)step / subdivisionsPerSegment;
                double t2 = t * t;
                double t3 = t2 * t;

                double x = 0.5 * ((2.0 * p1.NormX)
                    + (-p0.NormX + p2.NormX) * t
                    + (2.0 * p0.NormX - 5.0 * p1.NormX + 4.0 * p2.NormX - p3.NormX) * t2
                    + (-p0.NormX + 3.0 * p1.NormX - 3.0 * p2.NormX + p3.NormX) * t3);

                double y = 0.5 * ((2.0 * p1.NormY)
                    + (-p0.NormY + p2.NormY) * t
                    + (2.0 * p0.NormY - 5.0 * p1.NormY + 4.0 * p2.NormY - p3.NormY) * t2
                    + (-p0.NormY + 3.0 * p1.NormY - 3.0 * p2.NormY + p3.NormY) * t3);

                result.Add((ClampNorm(x), ClampNorm(y)));
            }
        }

        result.Add(controlPoints[^1]);
        return result;
    }

    private static IReadOnlyList<(int NormX, int NormY)> SubdivideLinearSegments(
        IReadOnlyList<(int NormX, int NormY)> points,
        double maxStepNorm)
    {
        if (points.Count < 2) return points;
        var result = new List<(int NormX, int NormY)>(points.Count * 2) { points[0] };

        for (int i = 1; i < points.Count; i++)
        {
            var prev = points[i - 1];
            var next = points[i];
            double dist = Math.Sqrt(
                ((double)(next.NormX - prev.NormX) * (next.NormX - prev.NormX)) +
                ((double)(next.NormY - prev.NormY) * (next.NormY - prev.NormY)));
            int sub = Math.Clamp((int)Math.Ceiling(dist / maxStepNorm), 1, 14);
            for (int s = 1; s <= sub; s++)
            {
                int nx = ClampNorm(prev.NormX + ((next.NormX - prev.NormX) * (double)s / sub));
                int ny = ClampNorm(prev.NormY + ((next.NormY - prev.NormY) * (double)s / sub));
                result.Add((nx, ny));
            }
        }

        return result;
    }

    private bool DidUserNudgePointer(int expectedX, int expectedY, string caller)
    {
        var (curX, curY) = _simulator.GetCursorPosition();
        double dx = curX - expectedX;
        double dy = curY - expectedY;
        double distSq = (dx * dx) + (dy * dy);
        bool exceeded = distSq > (MidMotionUserTakeoverDriftPx * MidMotionUserTakeoverDriftPx);
        if (!exceeded)
        {
            _consecutiveDriftCount = 0;
            return false;
        }

        _consecutiveDriftCount++;
        double delta = Math.Sqrt(distSq);
        if (_consecutiveDriftCount < ConsecutiveDriftSamplesRequired)
        {
            OrbitLogger.Warn(
                "MOUSE_CTRL",
                $"Transient pointer jump ignored ({caller}, streak={_consecutiveDriftCount}/{ConsecutiveDriftSamplesRequired}): expected=({expectedX},{expectedY}), observed=({curX},{curY}), delta={delta:F0}px (threshold={MidMotionUserTakeoverDriftPx:F0}px).");
            return false;
        }

        _consecutiveDriftCount = 0;
        OrbitLogger.Info(
            "MOUSE_CTRL",
            $"Sustained large pointer movement confirmed ({caller}, streak={ConsecutiveDriftSamplesRequired}/{ConsecutiveDriftSamplesRequired}): expected=({expectedX},{expectedY}), observed=({curX},{curY}), delta={delta:F0}px (threshold={MidMotionUserTakeoverDriftPx:F0}px).");
        return true;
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
