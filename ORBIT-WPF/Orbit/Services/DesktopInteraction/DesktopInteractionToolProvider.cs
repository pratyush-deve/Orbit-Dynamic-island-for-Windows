using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Services.Ai.Providers;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public interface IDesktopInteractionToolProvider
{
    IReadOnlyList<DesktopAwarenessToolDefinition> GetToolDefinitions();
    bool IsAllowedTool(string toolName);
    Task<DesktopAwarenessToolResult> InvokeAsync(
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default);
    Task<DesktopAwarenessToolResult> InvokeBatchAsync(
        IReadOnlyList<(string Action, JsonElement? Arguments)> steps,
        string? requestId = null,
        CancellationToken cancellationToken = default)
        => steps.Count > 0
            ? InvokeAsync(steps[0].Action, steps[0].Arguments, cancellationToken)
            : Task.FromResult(new DesktopAwarenessToolResult("desktop_batch", false, ErrorMessage: "Empty batch."));
    string BuildSystemPromptInstruction();
}

/// <summary>
/// Strict allowlisted Antigravity tool bridge for desktop interaction.
/// All mutating actions pass through [IDesktopActionExecutor] (validation,
/// Windows approval modal, physical takeover monitor, and emergency stop).
/// </summary>
public sealed class DesktopInteractionToolProvider : IDesktopInteractionToolProvider
{
    public const string ToolListInstalledApps = "list_installed_apps";
    public const string ToolListOpenWindows = "list_open_windows";
    public const string ToolLaunchApp = "launch_app";
    public const string ToolFocusWindow = "focus_window";
    public const string ToolMoveMouse = "move_mouse";
    public const string ToolMovePath = "move_path";
    public const string ToolClickElement = "click_element";
    public const string ToolClickCoordinates = "click_coordinates";
    public const string ToolDoubleClick = "double_click";
    public const string ToolRightClick = "right_click";
    public const string ToolDrag = "drag";
    public const string ToolTypeText = "type_text";
    public const string ToolKeyboardShortcut = "keyboard_shortcut";
    public const string ToolScroll = "scroll";
    public const string ToolInvokeElement = "invoke_element";
    public const string ToolSelectElement = "select_element";
    public const string ToolExpandElement = "expand_element";
    public const string ToolWait = "wait";
    public const string ToolLabel = "label";
    public const string ToolBox = "box";
    public const string ToolCircle = "circle";
    public const string ToolLine = "line";
    public const string ToolArrow = "arrow";
    public const string ToolColorShape = "color_shape";
    public const string ToolDrawPath = "draw_path";
    public const string ToolClearOverlay = "clear_overlay";
    public const string ToolGetExecutionStatus = "get_execution_status";
    public const string ToolCancelExecution = "cancel_execution";

    private static readonly IReadOnlyList<DesktopAwarenessToolDefinition> Definitions =
    [
        new(ToolListInstalledApps, "List installed Windows applications (Start Menu, Registry App Paths, system apps).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["query"] = new("string", "Optional filter query (e.g. notepad, calc, chrome)"),
            ["limit"] = new("integer", "Max results (default 30)")
        }),
        new(ToolListOpenWindows, "List currently open top-level desktop windows with handle, title, processName, bounds.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["includeMinimized"] = new("boolean", "Include minimized windows (default true)")
        }),
        new(ToolLaunchApp, "Safely launch an installed Windows app by name/id (checks catalog AND automatically searches Windows Start Menu for an actual App — never a website). If it returns APP_NOT_FOUND, tell the user it doesn't exist without running shell searches.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["app"] = new("string", "Application name or id (e.g. notepad, calculator, paint)", true)
        }),
        new(ToolFocusWindow, "Bring an open window to the foreground by windowHandle or title/process query.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["windowHandle"] = new("integer", "Window handle from list_open_windows or launch_app"),
            ["query"] = new("string", "Title or process name query")
        }),
        new(ToolMoveMouse, "Move pointer to absolute screen coordinates (x, y).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Screen X coordinate", true),
            ["y"] = new("integer", "Screen Y coordinate", true),
            ["reason"] = new("string", "Why this move is needed")
        }),
        new(ToolMovePath, "Smoothly move/spin the cursor continuously along a circle, arc, box, or custom curved path WITHOUT clicking or drawing on screen. Use this instead of chaining many move_mouse calls.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["points"] = new("array", "Optional array of {x, y} control points in 0..1000 coords for smooth custom curves"),
            ["preset"] = new("string", "Optional preset path: 'circle', 'arc', 'smile', 'frown', or 'box' (uses x, y, width, height)"),
            ["x"] = new("integer", "Preset top-left X (0..1000)"),
            ["y"] = new("integer", "Preset top-left Y (0..1000)"),
            ["width"] = new("integer", "Preset width (1..1000; note on 16:9 screens width < height makes a visually round circle, e.g. width=180, height=320)"),
            ["height"] = new("integer", "Preset height (1..1000)"),
            ["startAngle"] = new("number", "Optional arc start angle in degrees"),
            ["endAngle"] = new("number", "Optional arc end angle in degrees"),
            ["loops"] = new("integer", "Number of continuous repetitions (1..10, default 1)"),
            ["smooth"] = new("boolean", "Smooth custom points with Catmull-Rom curve interpolation (default true)"),
            ["reason"] = new("string", "Why this cursor motion is needed")
        }),
        new(ToolClickElement, "Click a UI Automation element by automationId and/or name (uses UIA Invoke/Toggle first, coordinate fallback only if valid).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["windowHandle"] = new("integer", "Target window handle (0 = foreground)"),
            ["automationId"] = new("string", "Element AutomationId"),
            ["name"] = new("string", "Element Name"),
            ["controlType"] = new("string", "Element ControlType"),
            ["button"] = new("string", "left | right | middle (default left)"),
            ["clickCount"] = new("integer", "1 or 2 (default 1)"),
            ["reason"] = new("string", "Why this click is needed")
        }),
        new(ToolClickCoordinates, "Click screen coordinates (x, y; 0..1000 normalized in batch steps).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "X coordinate", true),
            ["y"] = new("integer", "Y coordinate", true),
            ["button"] = new("string", "left | right | middle (default left)"),
            ["clickCount"] = new("integer", "1 or 2 (default 1)"),
            ["normalized"] = new("boolean", "true for 0..1000 normalized coords"),
            ["reason"] = new("string", "Why this click is needed")
        }),
        new(ToolDoubleClick, "Double-click at normalized (0..1000) coordinates (x, y).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "X coordinate", true),
            ["y"] = new("integer", "Y coordinate", true),
            ["reason"] = new("string", "Why double-click is needed")
        }),
        new(ToolRightClick, "Right-click at normalized (0..1000) coordinates (x, y).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "X coordinate", true),
            ["y"] = new("integer", "Y coordinate", true),
            ["reason"] = new("string", "Why right-click is needed")
        }),
        new(ToolDrag, "Hold left mouse button and smoothly drag from (x, y) to (endX, endY) in 0..1000 normalized coordinates.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Start X (0..1000)", true),
            ["y"] = new("integer", "Start Y (0..1000)", true),
            ["endX"] = new("integer", "End X (0..1000)", true),
            ["endY"] = new("integer", "End Y (0..1000)", true),
            ["reason"] = new("string", "Why drag is needed")
        }),
        new(ToolTypeText, "Enter text into the approved target or focused non-password input field.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["text"] = new("string", "Text to enter", true),
            ["windowHandle"] = new("integer", "Optional target window handle"),
            ["automationId"] = new("string", "Optional target AutomationId"),
            ["name"] = new("string", "Optional target Name"),
            ["reason"] = new("string", "Why this text entry is needed")
        }),
        new(ToolKeyboardShortcut, "Execute an allowlisted keyboard shortcut (1..4 keys, e.g. [\"ctrl\",\"s\"]).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["keys"] = new("array", "Key names array", true),
            ["reason"] = new("string", "Why this shortcut is needed")
        }),
        new(ToolScroll, "Scroll vertically or horizontally.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["deltaX"] = new("integer", "Horizontal scroll delta"),
            ["deltaY"] = new("integer", "Vertical scroll delta (negative = down, positive = up)"),
            ["reason"] = new("string", "Why scrolling is needed")
        }),
        new(ToolInvokeElement, "Invoke or toggle a UI Automation element semantically.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["windowHandle"] = new("integer", "Target window handle"),
            ["automationId"] = new("string", "Element AutomationId"),
            ["name"] = new("string", "Element Name"),
            ["reason"] = new("string", "Why invoking is needed")
        }),
        new(ToolSelectElement, "Select a UI Automation item via SelectionItemPattern.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["windowHandle"] = new("integer", "Target window handle"),
            ["automationId"] = new("string", "Element AutomationId"),
            ["name"] = new("string", "Element Name"),
            ["reason"] = new("string", "Why selecting is needed")
        }),
        new(ToolExpandElement, "Expand or collapse a UI Automation element.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["windowHandle"] = new("integer", "Target window handle"),
            ["automationId"] = new("string", "Element AutomationId"),
            ["name"] = new("string", "Element Name"),
            ["expand"] = new("boolean", "true to expand, false to collapse (default true)"),
            ["reason"] = new("string", "Why expanding/collapsing is needed")
        }),
        new(ToolWait, "Pause execution briefly (10..10000 ms) for UI transitions.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["ms"] = new("integer", "Milliseconds to wait (default 250)"),
            ["reason"] = new("string", "Why waiting is needed")
        }),
        new(ToolLabel, "Draw a live floating card/label badge on screen at 0..1000 normalized coordinates (x, y).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Normalized X (0..1000)", true),
            ["y"] = new("integer", "Normalized Y (0..1000)", true),
            ["text"] = new("string", "Card label text to display", true),
            ["color"] = new("string", "Optional color (purple, green, red, blue, cyan, yellow, orange, pink, #RRGGBB)")
        }),
        new(ToolBox, "Draw a live glowing rectangle/box + optional card label on screen at 0..1000 normalized coordinates. Set fill=true to animate the cursor coloring inside it.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Normalized top-left X (0..1000)", true),
            ["y"] = new("integer", "Normalized top-left Y (0..1000)", true),
            ["width"] = new("integer", "Normalized width (1..1000)", true),
            ["height"] = new("integer", "Normalized height (1..1000)", true),
            ["text"] = new("string", "Optional card label text above box"),
            ["color"] = new("string", "Optional color (cyan, green, red, blue, yellow, purple, #RRGGBB)"),
            ["fill"] = new("boolean", "If true, animates the cursor coloring/shading inside the box")
        }),
        new(ToolCircle, "Draw a live glowing circle/ellipse + optional card label on screen at 0..1000 normalized coordinates. Set fill=true to animate the cursor coloring inside it.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Normalized top-left X (0..1000)", true),
            ["y"] = new("integer", "Normalized top-left Y (0..1000)", true),
            ["width"] = new("integer", "Normalized width (1..1000)", true),
            ["height"] = new("integer", "Normalized height (1..1000)", true),
            ["text"] = new("string", "Optional card label text"),
            ["color"] = new("string", "Optional color (green, red, cyan, yellow, purple, #RRGGBB)"),
            ["fill"] = new("boolean", "If true, animates the cursor coloring/shading inside the circle")
        }),
        new(ToolLine, "Draw a live line + optional card label between two 0..1000 normalized coordinates.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Start X (0..1000)", true),
            ["y"] = new("integer", "Start Y (0..1000)", true),
            ["endX"] = new("integer", "End X (0..1000)", true),
            ["endY"] = new("integer", "End Y (0..1000)", true),
            ["text"] = new("string", "Optional card label text"),
            ["color"] = new("string", "Optional color")
        }),
        new(ToolArrow, "Draw a live directional arrow pointing from (x, y) to (endX, endY) in 0..1000 normalized coordinates.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Tail X (0..1000)", true),
            ["y"] = new("integer", "Tail Y (0..1000)", true),
            ["endX"] = new("integer", "Arrowhead tip X (0..1000)", true),
            ["endY"] = new("integer", "Arrowhead tip Y (0..1000)", true),
            ["text"] = new("string", "Optional card label text"),
            ["color"] = new("string", "Optional color")
        }),
        new(ToolColorShape, "Calculate interior coordinates of an already-drawn outline (circle, box, or custom points polygon) and color it edge-to-edge with animated cursor brush strokes.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["shape"] = new("string", "Shape kind: 'circle', 'box', or 'polygon' (default 'circle')"),
            ["points"] = new("array", "Optional polygon vertices [{x, y}, ...] (0..1000) for arbitrary shapes"),
            ["x"] = new("integer", "Normalized top-left X (0..1000)"),
            ["y"] = new("integer", "Normalized top-left Y (0..1000)"),
            ["width"] = new("integer", "Normalized width (1..1000)"),
            ["height"] = new("integer", "Normalized height (1..1000)"),
            ["color"] = new("string", "Color name (purple, red, green, blue, cyan, yellow, orange, pink, #RRGGBB)"),
            ["text"] = new("string", "Optional card label text"),
            ["drawOutline"] = new("boolean", "Default false (assumes outline was already drawn and confirmed first)"),
            ["pressMouse"] = new("boolean", "Optional override: auto-true when MS Paint is active, auto-false for screen overlay")
        }),
        new(ToolDrawPath, "Draw a smooth curve, arc, smile, circle, or custom polyline with animated purple AI cursor. Auto-holds mouse down when MS Paint is active; otherwise simulates live drawing on the screen overlay.", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["points"] = new("array", "Optional array of {x, y} control points in 0..1000 coords for freehand curves"),
            ["preset"] = new("string", "Optional preset curve: 'circle', 'arc', 'smile', 'frown', or 'box' (uses x, y, width, height)"),
            ["x"] = new("integer", "Preset top-left X (0..1000)"),
            ["y"] = new("integer", "Preset top-left Y (0..1000)"),
            ["width"] = new("integer", "Preset width (1..1000)"),
            ["height"] = new("integer", "Preset height (1..1000)"),
            ["startAngle"] = new("number", "Optional arc start angle in degrees"),
            ["endAngle"] = new("number", "Optional arc end angle in degrees"),
            ["smooth"] = new("boolean", "Smooth points with Catmull-Rom curve interpolation (default true)"),
            ["color"] = new("string", "Optional overlay stroke color"),
            ["text"] = new("string", "Optional card label text"),
            ["pressMouse"] = new("boolean", "Optional override: auto-true when MS Paint is active, auto-false for screen overlay")
        }),
        new(ToolClearOverlay, "Clear all live floating cards, labels, boxes, and lines from the screen.", new Dictionary<string, DesktopAwarenessToolParam>()),
        new(ToolGetExecutionStatus, "Get current desktop execution status and emergency-stop state.", new Dictionary<string, DesktopAwarenessToolParam>()),
        new(ToolCancelExecution, "Cancel any active desktop action sequence.", new Dictionary<string, DesktopAwarenessToolParam>())
    ];

    private static readonly HashSet<string> AllowedTools = new(StringComparer.Ordinal)
    {
        ToolListInstalledApps, ToolListOpenWindows, ToolLaunchApp, ToolFocusWindow,
        ToolMoveMouse, ToolMovePath, ToolClickElement, ToolClickCoordinates, ToolDoubleClick, ToolRightClick, ToolDrag,
        ToolTypeText, ToolKeyboardShortcut, ToolScroll, ToolInvokeElement, ToolSelectElement,
        ToolExpandElement, ToolWait, ToolLabel, ToolBox, ToolCircle, ToolLine, ToolArrow, ToolColorShape, ToolDrawPath, ToolClearOverlay,
        ToolGetExecutionStatus, ToolCancelExecution
    };

    private readonly IDesktopActionExecutor _executor;
    private readonly IUiAutomationInteractionProvider _uia;
    private readonly IDesktopAppService? _appService;

    public DesktopInteractionToolProvider(
        IDesktopActionExecutor executor,
        IUiAutomationInteractionProvider uia,
        IDesktopAppService? appService = null)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _uia = uia ?? throw new ArgumentNullException(nameof(uia));
        _appService = appService;
    }

    public IReadOnlyList<DesktopAwarenessToolDefinition> GetToolDefinitions() => Definitions;

    public bool IsAllowedTool(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && AllowedTools.Contains(toolName);

    public async Task<DesktopAwarenessToolResult> InvokeAsync(
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedTool(toolName))
        {
            return new DesktopAwarenessToolResult(toolName ?? string.Empty, false, ErrorMessage: $"Tool '{toolName}' is not allowed.");
        }

        if (toolName == ToolGetExecutionStatus)
        {
            return new DesktopAwarenessToolResult(toolName, true, new
            {
                status = _executor.CurrentStatus.ToString(),
                activity = _executor.CurrentActivityText,
                isEmergencyStopped = _executor.IsEmergencyStopped
            });
        }

        if (toolName == ToolCancelExecution)
        {
            _executor.CancelCurrentExecution();
            return new DesktopAwarenessToolResult(toolName, true, new { cancelled = true });
        }

        if (toolName == ToolListInstalledApps)
        {
            if (_appService == null) return new DesktopAwarenessToolResult(toolName, false, ErrorMessage: "App service unavailable.");
            var apps = _appService.ListInstalledApps(ReadString(arguments, "query"), ReadOptionalInt(arguments, "limit") ?? 30);
            return new DesktopAwarenessToolResult(toolName, true, new { apps, count = apps.Count });
        }

        if (toolName == ToolListOpenWindows)
        {
            if (_appService == null) return new DesktopAwarenessToolResult(toolName, false, ErrorMessage: "App service unavailable.");
            var windows = _appService.ListOpenWindows(ReadOptionalBool(arguments, "includeMinimized") ?? true);
            return new DesktopAwarenessToolResult(toolName, true, new { windows, count = windows.Count });
        }

        try
        {
            var action = await BuildActionAsync(toolName, arguments, defaultNormalizedCoordinates: false, cancellationToken).ConfigureAwait(false);
            var seq = new DesktopActionSequence(
                SequenceId: Guid.NewGuid().ToString("N"),
                Actions: new[] { action },
                Reason: action.Reason ?? $"Execute {toolName}");

            var execResult = await _executor.ExecuteSequenceAsync(seq, cancellationToken).ConfigureAwait(false);
            return new DesktopAwarenessToolResult(
                ToolName: toolName,
                Success: execResult.Success,
                Data: new
                {
                    sequenceId = execResult.SequenceId,
                    status = execResult.FinalStatus.ToString(),
                    summary = execResult.Summary,
                    errorCode = execResult.ErrorCode,
                    actions = execResult.ActionResults
                },
                ErrorMessage: execResult.Success ? null : execResult.Summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DesktopAwarenessToolResult(toolName, false, ErrorMessage: ex.Message);
        }
    }

    public async Task<DesktopAwarenessToolResult> InvokeBatchAsync(
        IReadOnlyList<(string Action, JsonElement? Arguments)> steps,
        string? requestId = null,
        CancellationToken cancellationToken = default)
    {
        if (steps == null || steps.Count == 0)
        {
            return new DesktopAwarenessToolResult("desktop_batch", false, ErrorMessage: "Batch cannot be empty.");
        }

        if (steps.Count > OrbitToolCallParser.MaxStepsPerBatch)
        {
            return new DesktopAwarenessToolResult("desktop_batch", false, ErrorMessage: $"Batch exceeds maximum of {OrbitToolCallParser.MaxStepsPerBatch} steps.");
        }

        try
        {
            var actions = new List<DesktopAction>(steps.Count);
            foreach (var (stepAction, stepArgs) in steps)
            {
                if (!IsAllowedTool(stepAction))
                {
                    return new DesktopAwarenessToolResult("desktop_batch", false, ErrorMessage: $"Step action '{stepAction}' is not allowed.");
                }

                // Query/cancel tools should be invoked individually, not inside a mutating action batch
                if (stepAction is ToolListInstalledApps or ToolListOpenWindows or ToolGetExecutionStatus or ToolCancelExecution)
                {
                    return await InvokeAsync(stepAction, stepArgs, cancellationToken).ConfigureAwait(false);
                }

                var action = await BuildActionAsync(stepAction, stepArgs, defaultNormalizedCoordinates: true, cancellationToken).ConfigureAwait(false);
                actions.Add(action);
            }

            string seqId = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId;
            string reason = actions.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Reason))?.Reason
                            ?? $"Execute {actions.Count} desktop step(s)";
            var seq = new DesktopActionSequence(seqId, actions, reason);

            var execResult = await _executor.ExecuteSequenceAsync(seq, cancellationToken).ConfigureAwait(false);
            return new DesktopAwarenessToolResult(
                ToolName: "desktop_batch",
                Success: execResult.Success,
                Data: new
                {
                    requestId = seqId,
                    sequenceId = execResult.SequenceId,
                    status = execResult.FinalStatus.ToString(),
                    summary = execResult.Summary,
                    errorCode = execResult.ErrorCode,
                    steps = execResult.ActionResults
                },
                ErrorMessage: execResult.Success ? null : execResult.Summary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DesktopAwarenessToolResult("desktop_batch", false, ErrorMessage: ex.Message);
        }
    }

    public string BuildSystemPromptInstruction()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[ORBIT DESKTOP INTERACTION TOOLS]");
        sb.AppendLine("You receive automatic desktop observations (screenshot + 0..1000 normalized uiHints + activeWindow + cursor).");
        sb.AppendLine("Follow Observe -> Reason -> Act -> Verify -> Complete.");
        sb.AppendLine("VOICE STT TOLERANCE: User messages often come from offline speech-to-text (Sherpa-ONNX), which can produce phonetic homophones or near-misses (e.g., 'died'/'right' = 'write', 'friend' = 'front', 'raw'/'drop' = 'draw', 'gamera' = 'camera', ' clothes' = 'close'). Always infer the intended desktop or screen-drawing action from phonetic similarity and the current screenshot context rather than taking nonsensical STT words literally.");
        sb.AppendLine("To open an app (e.g. Notepad, Calculator, Chrome, Camera, Settings, Blender), ALWAYS call launch_app directly (no Start Menu clicking needed). launch_app checks installed apps AND automatically falls back to Windows Start Menu Search (strictly launching only an actual App, never a web result). If launch_app fails with APP_NOT_FOUND / doesn't exist, DO NOT call list_installed_apps or run PowerShell/terminal searches (run_command) — simply tell the user the app does not exist on this PC.");
        sb.AppendLine("To close an active app (e.g. Camera), focus_window if needed and use keyboard_shortcut [\"alt\",\"f4\"] or click its Close button.");
        sb.AppendLine("When clicking search bars, inputs, or buttons so the user sees live cursor movement and live typing, use click_coordinates (with 0..1000 centerX/centerY from uiHints or screenshot) followed by type_text and keyboard_shortcut (e.g. [\"enter\"]).");
        sb.AppendLine("To draw live shapes/cards/curves on screen (cards/labels, boxes, circles, arrows, lines, curves/smiles), use label, box, circle, arrow, line, draw_path, color_shape, and clear_overlay (0..1000 normalized coordinates, with optional color).");
        sb.AppendLine("DRAWING MODE: draw_path, circle, box, line, and color_shape automatically animate the purple AI cursor tracing/drawing in real time! When MS Paint is the active foreground window, they automatically hold left-click and draw directly onto the MS Paint canvas (and you can also use drag). When MS Paint is NOT open, they simulate the drawing live on the transparent screen overlay without clicking/dragging desktop windows.");
        sb.AppendLine("To draw a smiley face or curved shapes, combine draw_path (e.g. preset:'circle' for head, small circle/dot for eyes, preset:'smile' for curved smile, or custom smooth points array).");
        sb.AppendLine("DRAWING & COLORING WORKFLOW (MANDATORY 2-PHASE RULE): Whenever the user asks to draw AND color/fill something (e.g. 'draw a smiley face and color it', 'draw a house and color the roof'):");
        sb.AppendLine("  1. PHASE 1 (OUTLINE FIRST): In your FIRST batch, draw ONLY the complete outline of the entire final picture using draw_path, circle, box, and/or line. Do NOT include color_shape or fill:true in Phase 1.");
        sb.AppendLine("  2. CONFIRM OUTLINE SCREENSHOT: Wait for the automatic post-action screenshot after Phase 1 and visually verify that the entire outline looks right.");
        sb.AppendLine("  3. PHASE 2 (EDGE-TO-EDGE COLORING): Only AFTER confirming the outline screenshot, issue color_shape step(s) using the exact coordinates (x, y, width, height or points polygon) of the confirmed outline(s) to fill them edge-to-edge. Then inspect the final automatic post-action screenshot to confirm the finished colored picture before giving your final reply.");
        sb.AppendLine("WHATSAPP HYBRID WORKFLOW (OPTION B WITH OPTION A FALLBACK): For 'open WhatsApp and message/search <contact>':");
        sb.AppendLine("  1. When WhatsApp is not already focused, batch: launch_app('WhatsApp'), wait(600), keyboard_shortcut(['ctrl','f']), type_text('<contact>').");
        sb.AppendLine("  2. Inspect the automatic post-action screenshot to verify the global chat search actually opened and shows the matching contact.");
        sb.AppendLine("  3. If Ctrl+F did NOT open chat search (e.g. cold start, in-chat search opened instead, or KEYBOARD_SEARCH_FALLBACK_REQUIRED was returned), fall back to the visible cursor workflow (Option A): click_coordinates on the WhatsApp search bar, type_text('<contact>'), verify on screenshot.");
        sb.AppendLine("  4. Once the contact is visible, always use click_coordinates (animated purple cursor) to select the contact, click the message compose box, type_text('<message>'), and click Send or press Enter.");
        sb.AppendLine("CURSOR-ONLY CURVED MOTION: Whenever the user asks to move, spin, wave, or orbit the cursor in a circle, arc, or smooth path WITHOUT drawing on screen (e.g. 'move the cursor in a circle 3 times'), ALWAYS use a single move_path call (e.g. preset:'circle', x:410, y:340, width:180, height:320, loops:3 — or custom points array). Do NOT batch dozens of move_mouse steps.");
        sb.AppendLine("All coordinate actions (move_mouse, move_path, click_coordinates, double_click, right_click, drag, label, box, circle, arrow, line, draw_path, color_shape) in batched steps use 0..1000 normalized screen space matching the screenshot and uiHints.");
        sb.AppendLine("Prefer batched steps (1..50 actions) when predictable (e.g. draw complete outlines or multi-stroke drawings in fewer turns):");
        sb.AppendLine("{\"orbit_tool_call\":{\"request_id\":\"id\",\"steps\":[{\"action\":\"launch_app\",\"arguments\":{\"app\":\"chrome\"}},{\"action\":\"wait\",\"arguments\":{\"ms\":400}}]}}");
        sb.AppendLine("Single-tool form is also accepted: {\"orbit_tool_call\":{\"name\":\"<tool_name>\",\"arguments\":{...}}}");
        foreach (var def in Definitions)
        {
            sb.Append("- ").Append(def.Name).Append(": ").AppendLine(def.Description);
        }
        return sb.ToString();
    }

    private async Task<DesktopAction> BuildActionAsync(
        string toolName,
        JsonElement? args,
        bool defaultNormalizedCoordinates,
        CancellationToken ct)
    {
        string actionId = Guid.NewGuid().ToString("N");
        string? reason = ReadString(args, "reason");
        bool useNormalized = ReadOptionalBool(args, "normalized") ?? defaultNormalizedCoordinates;

        switch (toolName)
        {
            case ToolLaunchApp:
            {
                string app = ReadString(args, "app") ?? ReadString(args, "app_name") ?? string.Empty;
                return new DesktopAction(actionId, DesktopActionType.LaunchApp, AppQuery: app, Reason: reason ?? $"Launch {app}");
            }

            case ToolFocusWindow:
            {
                long? hwnd = ReadOptionalLong(args, "windowHandle");
                string? query = ReadString(args, "query");
                return new DesktopAction(actionId, DesktopActionType.FocusWindow, WindowHandle: hwnd, AppQuery: query, Reason: reason ?? "Focus window");
            }

            case ToolWait:
            {
                int ms = ReadOptionalInt(args, "ms") ?? 250;
                return new DesktopAction(actionId, DesktopActionType.Wait, WaitMs: ms, Reason: reason ?? $"Wait {ms}ms");
            }

            case ToolLabel:
            {
                string labelText = ReadString(args, "text") ?? throw new ArgumentException("Missing required 'text' for label.");
                return new DesktopAction(actionId, DesktopActionType.OverlayLabel,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Text: labelText, Color: ReadString(args, "color"), Reason: reason ?? $"Label '{labelText}'");
            }

            case ToolBox:
            case ToolCircle:
            {
                int w = ReadOptionalInt(args, "width") ?? ReadOptionalInt(args, "w") ?? throw new ArgumentException("Missing required 'width'.");
                int h = ReadOptionalInt(args, "height") ?? ReadOptionalInt(args, "h") ?? w;
                bool animateFill = ReadOptionalBool(args, "fill") ?? ReadOptionalBool(args, "animateFill") ?? false;
                var shapeType = toolName == ToolCircle ? DesktopActionType.OverlayCircle : DesktopActionType.OverlayBox;
                return new DesktopAction(actionId, shapeType,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Width: w, Height: h, Text: ReadString(args, "text"), Color: ReadString(args, "color"),
                    ShapeKind: toolName == ToolCircle ? "circle" : "box",
                    AnimateFill: animateFill,
                    Reason: reason ?? $"Draw {toolName}");
            }

            case ToolColorShape:
            {
                var pts = ReadPointArray(args, "points");
                string shapeKind = ReadString(args, "shape") ?? (pts != null ? "polygon" : "circle");
                bool? pressMouse = ReadOptionalBool(args, "pressMouse");
                bool drawOutline = ReadOptionalBool(args, "drawOutline") ?? false;

                if (pts != null)
                {
                    return new DesktopAction(actionId, DesktopActionType.OverlayColorShape,
                        PathPoints: pts, Text: ReadString(args, "text"), Color: ReadString(args, "color"),
                        ShapeKind: shapeKind,
                        AnimateFill: true,
                        SmoothPath: !drawOutline,
                        PressMouse: pressMouse,
                        Reason: reason ?? $"Color inside {shapeKind}");
                }

                int w = ReadOptionalInt(args, "width") ?? ReadOptionalInt(args, "w") ?? throw new ArgumentException("Missing required 'width' or 'points'.");
                int h = ReadOptionalInt(args, "height") ?? ReadOptionalInt(args, "h") ?? w;
                return new DesktopAction(actionId, DesktopActionType.OverlayColorShape,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Width: w, Height: h, Text: ReadString(args, "text"), Color: ReadString(args, "color"),
                    ShapeKind: shapeKind,
                    AnimateFill: true,
                    SmoothPath: !drawOutline,
                    PressMouse: pressMouse,
                    Reason: reason ?? $"Color inside {shapeKind}");
            }

            case ToolMovePath:
            {
                var pts = ReadPointArray(args, "points");
                string? preset = ReadString(args, "preset") ?? ReadString(args, "shape");
                bool smooth = ReadOptionalBool(args, "smooth") ?? true;
                double? startAngle = ReadOptionalDouble(args, "startAngle");
                double? endAngle = ReadOptionalDouble(args, "endAngle");
                int loops = Math.Clamp(ReadOptionalInt(args, "loops") ?? 1, 1, 10);

                if (pts != null)
                {
                    return new DesktopAction(actionId, DesktopActionType.MovePath,
                        PathPoints: pts, SmoothPath: smooth, Loops: loops,
                        Reason: reason ?? "Move cursor along smooth path");
                }

                int w = ReadOptionalInt(args, "width") ?? ReadOptionalInt(args, "w") ?? throw new ArgumentException("MovePath requires 'points' or preset 'width'.");
                int h = ReadOptionalInt(args, "height") ?? ReadOptionalInt(args, "h") ?? w;
                return new DesktopAction(actionId, DesktopActionType.MovePath,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Width: w, Height: h, ShapeKind: preset ?? "circle",
                    StartAngleDeg: startAngle, EndAngleDeg: endAngle,
                    SmoothPath: smooth, Loops: loops,
                    Reason: reason ?? $"Move cursor along {preset ?? "circle"}");
            }

            case ToolDrawPath:
            {
                var pts = ReadPointArray(args, "points");
                string? preset = ReadString(args, "preset") ?? ReadString(args, "shape");
                bool smooth = ReadOptionalBool(args, "smooth") ?? true;
                bool? pressMouse = ReadOptionalBool(args, "pressMouse");
                double? startAngle = ReadOptionalDouble(args, "startAngle");
                double? endAngle = ReadOptionalDouble(args, "endAngle");
                double thickness = ReadOptionalDouble(args, "thickness") ?? 4.0;

                if (pts != null)
                {
                    return new DesktopAction(actionId, DesktopActionType.DrawPath,
                        PathPoints: pts, SmoothPath: smooth, Text: ReadString(args, "text"),
                        Color: ReadString(args, "color"), PressMouse: pressMouse,
                        StrokeThickness: thickness, Reason: reason ?? "Draw smooth curve path");
                }

                int w = ReadOptionalInt(args, "width") ?? ReadOptionalInt(args, "w") ?? throw new ArgumentException("DrawPath requires 'points' or preset 'width'.");
                int h = ReadOptionalInt(args, "height") ?? ReadOptionalInt(args, "h") ?? w;
                return new DesktopAction(actionId, DesktopActionType.DrawPath,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Width: w, Height: h, ShapeKind: preset ?? "arc",
                    StartAngleDeg: startAngle, EndAngleDeg: endAngle,
                    SmoothPath: smooth, Text: ReadString(args, "text"),
                    Color: ReadString(args, "color"), PressMouse: pressMouse,
                    StrokeThickness: thickness, Reason: reason ?? $"Draw {preset ?? "arc"}");
            }

            case ToolLine:
            case ToolArrow:
            {
                int endX = ReadOptionalInt(args, "endX") ?? ReadOptionalInt(args, "x2") ?? throw new ArgumentException("Missing required 'endX'.");
                int endY = ReadOptionalInt(args, "endY") ?? ReadOptionalInt(args, "y2") ?? throw new ArgumentException("Missing required 'endY'.");
                var lineType = toolName == ToolArrow ? DesktopActionType.OverlayArrow : DesktopActionType.OverlayLine;
                return new DesktopAction(actionId, lineType,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    EndX: endX, EndY: endY, Text: ReadString(args, "text"), Color: ReadString(args, "color"),
                    Reason: reason ?? $"Draw {toolName}");
            }

            case ToolClearOverlay:
                return new DesktopAction(actionId, DesktopActionType.ClearOverlay, Reason: reason ?? "Clear screen overlays");

            case ToolMoveMouse:
                return new DesktopAction(actionId, DesktopActionType.MoveMouse,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Reason: reason, UseNormalizedCoordinates: useNormalized);

            case ToolClickCoordinates:
                return new DesktopAction(actionId, DesktopActionType.ClickCoordinates,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Button: ReadButton(args), ClickCount: ReadOptionalInt(args, "clickCount") ?? 1,
                    Reason: reason, UseNormalizedCoordinates: useNormalized);

            case ToolDoubleClick:
                return new DesktopAction(actionId, DesktopActionType.ClickCoordinates,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Button: DesktopMouseButton.Left, ClickCount: 2,
                    Reason: reason, UseNormalizedCoordinates: useNormalized);

            case ToolRightClick:
                return new DesktopAction(actionId, DesktopActionType.ClickCoordinates,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Button: DesktopMouseButton.Right, ClickCount: 1,
                    Reason: reason, UseNormalizedCoordinates: useNormalized);

            case ToolDrag:
            {
                int endX = ReadOptionalInt(args, "endX") ?? ReadOptionalInt(args, "x2") ?? throw new ArgumentException("Missing required 'endX'.");
                int endY = ReadOptionalInt(args, "endY") ?? ReadOptionalInt(args, "y2") ?? throw new ArgumentException("Missing required 'endY'.");
                return new DesktopAction(actionId, DesktopActionType.DragAndDrop,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    EndX: endX, EndY: endY, Button: DesktopMouseButton.Left,
                    Reason: reason ?? "Drag", UseNormalizedCoordinates: useNormalized);
            }

            case ToolScroll:
                return new DesktopAction(actionId, DesktopActionType.Scroll,
                    ScrollDeltaX: ReadOptionalInt(args, "deltaX") ?? 0,
                    ScrollDeltaY: ReadOptionalInt(args, "deltaY") ?? -360,
                    Reason: reason);

            case ToolKeyboardShortcut:
                return new DesktopAction(actionId, DesktopActionType.KeyboardShortcut,
                    Keys: ReadStringArray(args, "keys"), Reason: reason);

            case ToolTypeText:
            {
                string text = ReadString(args, "text") ?? throw new ArgumentException("Missing required 'text' argument.");
                DesktopElementTarget? target = null;
                if (HasAnyTargetKey(args))
                {
                    target = await ResolveTargetOnStaAsync(args, ct).ConfigureAwait(false);
                }
                return new DesktopAction(actionId, DesktopActionType.TypeText, Target: target, Text: text, Reason: reason);
            }

            case ToolClickElement:
            {
                var target = await ResolveTargetOnStaAsync(args, ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("Target UI Automation element could not be found.");
                return new DesktopAction(actionId, DesktopActionType.ClickElement, Target: target,
                    Button: ReadButton(args), ClickCount: ReadOptionalInt(args, "clickCount") ?? 1, Reason: reason);
            }

            case ToolInvokeElement:
            {
                var target = await ResolveTargetOnStaAsync(args, ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("Target UI Automation element could not be found.");
                return new DesktopAction(actionId, DesktopActionType.InvokeElement, Target: target, Reason: reason);
            }

            case ToolSelectElement:
            {
                var target = await ResolveTargetOnStaAsync(args, ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("Target UI Automation element could not be found.");
                return new DesktopAction(actionId, DesktopActionType.SelectElement, Target: target, Reason: reason);
            }

            case ToolExpandElement:
            {
                var target = await ResolveTargetOnStaAsync(args, ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("Target UI Automation element could not be found.");
                bool expand = ReadOptionalBool(args, "expand") ?? true;
                return new DesktopAction(actionId, DesktopActionType.ExpandElement, Target: target, Expand: expand, Reason: reason);
            }

            default:
                throw new ArgumentException($"Unsupported tool '{toolName}'.");
        }
    }

    private Task<DesktopElementTarget?> ResolveTargetOnStaAsync(JsonElement? args, CancellationToken ct)
    {
        long hwnd = ReadOptionalLong(args, "windowHandle") ?? 0L;
        string? autoId = ReadString(args, "automationId");
        string? name = ReadString(args, "name");
        string? ctrlType = ReadString(args, "controlType");
        if (string.IsNullOrWhiteSpace(autoId) && string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Target requires 'automationId' or 'name'.");
        }

        var tcs = new TaskCompletionSource<DesktopElementTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(_uia.ResolveTarget(hwnd, autoId, name, ctrlType));
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        { IsBackground = true, Name = "OrbitResolveTarget-STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static bool HasAnyTargetKey(JsonElement? args) =>
        !string.IsNullOrWhiteSpace(ReadString(args, "automationId")) ||
        !string.IsNullOrWhiteSpace(ReadString(args, "name"));

    private static string? ReadString(JsonElement? args, string key) =>
        args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
        args.Value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int ReadRequiredInt(JsonElement? args, string key) =>
        ReadOptionalInt(args, key) ?? throw new ArgumentException($"Missing integer '{key}'.");

    private static int? ReadOptionalInt(JsonElement? args, string key) =>
        args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
        args.Value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : null;

    private static long? ReadOptionalLong(JsonElement? args, string key) =>
        args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
        args.Value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)
            ? v
            : null;

    private static bool? ReadOptionalBool(JsonElement? args, string key) =>
        args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
        args.Value.TryGetProperty(key, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)
            ? p.GetBoolean()
            : null;

    private static double? ReadOptionalDouble(JsonElement? args, string key) =>
        args.HasValue && args.Value.ValueKind == JsonValueKind.Object &&
        args.Value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v)
            ? v
            : null;

    private static IReadOnlyList<(int X, int Y)>? ReadPointArray(JsonElement? args, string key)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object ||
            !args.Value.TryGetProperty(key, out var p) || p.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<(int X, int Y)>();
        foreach (var item in p.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("x", out var px) && px.TryGetInt32(out int x) &&
                item.TryGetProperty("y", out var py) && py.TryGetInt32(out int y))
            {
                list.Add((x, y));
            }
            else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2 &&
                     item[0].TryGetInt32(out int ax) && item[1].TryGetInt32(out int ay))
            {
                list.Add((ax, ay));
            }
            else
            {
                throw new ArgumentException($"Each item in '{key}' must be {{x, y}} or [x, y].");
            }
        }
        return list;
    }

    private static DesktopMouseButton ReadButton(JsonElement? args) =>
        (ReadString(args, "button")?.ToLowerInvariant()) switch
        {
            "right" => DesktopMouseButton.Right,
            "middle" => DesktopMouseButton.Middle,
            _ => DesktopMouseButton.Left
        };

    private static IReadOnlyList<string> ReadStringArray(JsonElement? args, string key)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object ||
            !args.Value.TryGetProperty(key, out var p) || p.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Missing array '{key}'.");
        }
        var list = new List<string>();
        foreach (var item in p.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new ArgumentException($"All items in '{key}' must be non-empty strings.");
            list.Add(item.GetString()!);
        }
        return list;
    }
}
