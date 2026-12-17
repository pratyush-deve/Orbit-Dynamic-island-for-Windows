using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
    string BuildSystemPromptInstruction();
}

/// <summary>
/// Strict allowlisted Antigravity tool bridge for desktop interaction.
/// All mutating actions pass through [IDesktopActionExecutor] (validation,
/// Windows approval modal, physical takeover monitor, and emergency stop).
/// </summary>
public sealed class DesktopInteractionToolProvider : IDesktopInteractionToolProvider
{
    public const string ToolMoveMouse = "move_mouse";
    public const string ToolClickElement = "click_element";
    public const string ToolClickCoordinates = "click_coordinates";
    public const string ToolTypeText = "type_text";
    public const string ToolKeyboardShortcut = "keyboard_shortcut";
    public const string ToolScroll = "scroll";
    public const string ToolInvokeElement = "invoke_element";
    public const string ToolSelectElement = "select_element";
    public const string ToolExpandElement = "expand_element";
    public const string ToolGetExecutionStatus = "get_execution_status";
    public const string ToolCancelExecution = "cancel_execution";

    private static readonly IReadOnlyList<DesktopAwarenessToolDefinition> Definitions =
    [
        new(ToolMoveMouse, "Move pointer to absolute screen coordinates (x, y).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Screen X coordinate", true),
            ["y"] = new("integer", "Screen Y coordinate", true),
            ["reason"] = new("string", "Why this move is needed")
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
        new(ToolClickCoordinates, "Click explicitly identified screen coordinates (x, y).", new Dictionary<string, DesktopAwarenessToolParam>
        {
            ["x"] = new("integer", "Screen X coordinate", true),
            ["y"] = new("integer", "Screen Y coordinate", true),
            ["button"] = new("string", "left | right | middle (default left)"),
            ["clickCount"] = new("integer", "1 or 2 (default 1)"),
            ["reason"] = new("string", "Why this click is needed")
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
        new(ToolGetExecutionStatus, "Get current desktop execution status and emergency-stop state.", new Dictionary<string, DesktopAwarenessToolParam>()),
        new(ToolCancelExecution, "Cancel any active desktop action sequence.", new Dictionary<string, DesktopAwarenessToolParam>())
    ];

    private static readonly HashSet<string> AllowedTools = new(StringComparer.Ordinal)
    {
        ToolMoveMouse, ToolClickElement, ToolClickCoordinates, ToolTypeText,
        ToolKeyboardShortcut, ToolScroll, ToolInvokeElement, ToolSelectElement,
        ToolExpandElement, ToolGetExecutionStatus, ToolCancelExecution
    };

    private readonly IDesktopActionExecutor _executor;
    private readonly IUiAutomationInteractionProvider _uia;

    public DesktopInteractionToolProvider(
        IDesktopActionExecutor executor,
        IUiAutomationInteractionProvider uia)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _uia = uia ?? throw new ArgumentNullException(nameof(uia));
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

        try
        {
            var action = await BuildActionAsync(toolName, arguments, cancellationToken).ConfigureAwait(false);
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

    public string BuildSystemPromptInstruction()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[ORBIT DESKTOP INTERACTION TOOLS]");
        sb.AppendLine("You also have controlled, user-approved desktop interaction tools.");
        sb.AppendLine("Inspect the desktop first before interacting, prefer UI Automation element tools over coordinates, and never attempt password/credential entry.");
        sb.AppendLine("To invoke any interaction tool, emit ONLY: {\"orbit_tool_call\":{\"name\":\"<tool_name>\",\"arguments\":{...}}}");
        foreach (var def in Definitions)
        {
            sb.Append("- ").Append(def.Name).Append(": ").AppendLine(def.Description);
        }
        return sb.ToString();
    }

    private async Task<DesktopAction> BuildActionAsync(string toolName, JsonElement? args, CancellationToken ct)
    {
        string actionId = Guid.NewGuid().ToString("N");
        string? reason = ReadString(args, "reason");

        switch (toolName)
        {
            case ToolMoveMouse:
                return new DesktopAction(actionId, DesktopActionType.MoveMouse,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"), Reason: reason);

            case ToolClickCoordinates:
                return new DesktopAction(actionId, DesktopActionType.ClickCoordinates,
                    X: ReadRequiredInt(args, "x"), Y: ReadRequiredInt(args, "y"),
                    Button: ReadButton(args), ClickCount: ReadOptionalInt(args, "clickCount") ?? 1, Reason: reason);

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
