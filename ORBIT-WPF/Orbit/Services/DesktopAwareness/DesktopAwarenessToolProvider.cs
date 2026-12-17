using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.DesktopAwareness;

/// <summary>
/// Read-only tool bridge exposing [IDesktopAwarenessService] to Antigravity ACP
/// with strict allowlisting, argument validation, bounded outputs, and privacy filtering.
/// </summary>
public sealed class DesktopAwarenessToolProvider : IDesktopAwarenessToolProvider
{
    private const string LogCategory = "DESKTOP_AWARENESS_TOOLS";

    public const string ToolGetActiveWindow = "get_active_window";
    public const string ToolGetFocusedElement = "get_focused_element";
    public const string ToolInspectWindow = "inspect_window";
    public const string ToolCaptureDesktop = "capture_desktop";
    public const string ToolGetDesktopSnapshot = "get_desktop_snapshot";

    private const int DefaultMaxDepth = 10;
    private const int DefaultMaxElements = 96;
    private const int MaxAllowedDepth = 20;
    private const int MaxAllowedElements = 256;

    private static readonly IReadOnlyList<DesktopAwarenessToolDefinition> Definitions =
    [
        new DesktopAwarenessToolDefinition(
            Name: ToolGetActiveWindow,
            Description: "Returns metadata for the current foreground window (title, process name/id, class, bounds, visibility, minimized state).",
            Parameters: new Dictionary<string, DesktopAwarenessToolParam>()),
        new DesktopAwarenessToolDefinition(
            Name: ToolGetFocusedElement,
            Description: "Returns the currently focused UI Automation element (name, controlType, automationId, className, bounds, enabled/offscreen).",
            Parameters: new Dictionary<string, DesktopAwarenessToolParam>()),
        new DesktopAwarenessToolDefinition(
            Name: ToolInspectWindow,
            Description: "Enumerates a bounded set of UI Automation elements in the active window, excluding password fields.",
            Parameters: new Dictionary<string, DesktopAwarenessToolParam>
            {
                ["maxDepth"] = new("integer", "Maximum UI tree depth (1..20, default 10)."),
                ["maxElements"] = new("integer", "Maximum UI elements to return (1..256, default 96).")
            }),
        new DesktopAwarenessToolDefinition(
            Name: ToolCaptureDesktop,
            Description: "Captures a read-only screenshot of the primary desktop and attaches it as an image.",
            Parameters: new Dictionary<string, DesktopAwarenessToolParam>()),
        new DesktopAwarenessToolDefinition(
            Name: ToolGetDesktopSnapshot,
            Description: "Returns combined active window, focused element, and bounded UI element tree (optionally with screenshot).",
            Parameters: new Dictionary<string, DesktopAwarenessToolParam>
            {
                ["maxDepth"] = new("integer", "Maximum UI tree depth (1..20, default 10)."),
                ["maxElements"] = new("integer", "Maximum UI elements to return (1..256, default 96)."),
                ["includeScreenshot"] = new("boolean", "Whether to also capture and attach a desktop screenshot (default false).")
            })
    ];

    private static readonly HashSet<string> AllowedToolNames = new(StringComparer.Ordinal)
    {
        ToolGetActiveWindow,
        ToolGetFocusedElement,
        ToolInspectWindow,
        ToolCaptureDesktop,
        ToolGetDesktopSnapshot
    };

    private readonly IDesktopAwarenessService _awarenessService;

    public DesktopAwarenessToolProvider(IDesktopAwarenessService awarenessService)
    {
        _awarenessService = awarenessService ?? throw new ArgumentNullException(nameof(awarenessService));
    }

    public IReadOnlyList<DesktopAwarenessToolDefinition> GetToolDefinitions() => Definitions;

    public bool IsAllowedTool(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && AllowedToolNames.Contains(toolName);

    public async Task<DesktopAwarenessToolResult> InvokeAsync(
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedTool(toolName))
        {
            return new DesktopAwarenessToolResult(
                ToolName: toolName ?? string.Empty,
                Success: false,
                ErrorMessage: $"Tool '{toolName}' is not allowed. Only read-only desktop awareness tools are permitted.");
        }

        if (arguments.HasValue && arguments.Value.ValueKind != JsonValueKind.Undefined && arguments.Value.ValueKind != JsonValueKind.Null && arguments.Value.ValueKind != JsonValueKind.Object)
        {
            return new DesktopAwarenessToolResult(
                ToolName: toolName,
                Success: false,
                ErrorMessage: "Invalid arguments: expected a JSON object.");
        }

        try
        {
            return toolName switch
            {
                ToolGetActiveWindow => await InvokeGetActiveWindowAsync(arguments, cancellationToken).ConfigureAwait(false),
                ToolGetFocusedElement => await InvokeGetFocusedElementAsync(arguments, cancellationToken).ConfigureAwait(false),
                ToolInspectWindow => await InvokeInspectWindowAsync(arguments, cancellationToken).ConfigureAwait(false),
                ToolCaptureDesktop => await InvokeCaptureDesktopAsync(arguments, cancellationToken).ConfigureAwait(false),
                ToolGetDesktopSnapshot => await InvokeGetDesktopSnapshotAsync(arguments, cancellationToken).ConfigureAwait(false),
                _ => new DesktopAwarenessToolResult(toolName, false, ErrorMessage: $"Unsupported tool '{toolName}'.")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            return new DesktopAwarenessToolResult(toolName, false, ErrorMessage: ex.Message);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Desktop awareness tool '{toolName}' failed: {ex.Message}");
            return new DesktopAwarenessToolResult(toolName, false, ErrorMessage: $"Tool execution failed: {ex.Message}");
        }
    }

    private async Task<DesktopAwarenessToolResult> InvokeGetActiveWindowAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureAllowedKeys(args, Array.Empty<string>());
        var window = await _awarenessService.GetActiveWindowAsync(ct).ConfigureAwait(false);
        return new DesktopAwarenessToolResult(
            ToolName: ToolGetActiveWindow,
            Success: true,
            Data: window ?? (object)new { message = "No eligible active window detected." });
    }

    private async Task<DesktopAwarenessToolResult> InvokeGetFocusedElementAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureAllowedKeys(args, Array.Empty<string>());
        var element = await _awarenessService.GetFocusedElementAsync(ct).ConfigureAwait(false);
        return new DesktopAwarenessToolResult(
            ToolName: ToolGetFocusedElement,
            Success: true,
            Data: element ?? (object)new { message = "No accessible focused element detected." });
    }

    private async Task<DesktopAwarenessToolResult> InvokeInspectWindowAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureAllowedKeys(args, ["maxDepth", "maxElements"]);
        int maxDepth = ReadClampedInt(args, "maxDepth", DefaultMaxDepth, 1, MaxAllowedDepth);
        int maxElements = ReadClampedInt(args, "maxElements", DefaultMaxElements, 1, MaxAllowedElements);

        var opts = new DesktopAwarenessOptions(
            MaxDepth: maxDepth,
            MaxElements: maxElements,
            IncludeScreenshot: false,
            ExcludePasswordFields: true,
            ExcludeSelfProcess: true);

        var snapshot = await _awarenessService.CaptureSnapshotAsync(opts, ct).ConfigureAwait(false);
        return new DesktopAwarenessToolResult(
            ToolName: ToolInspectWindow,
            Success: true,
            Data: new
            {
                activeWindow = snapshot.ActiveWindow,
                elements = snapshot.Elements,
                elementCount = snapshot.Elements.Count,
                isTruncated = snapshot.IsPartial,
                warnings = snapshot.Warnings
            },
            IsTruncated: snapshot.IsPartial);
    }

    private async Task<DesktopAwarenessToolResult> InvokeCaptureDesktopAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureAllowedKeys(args, Array.Empty<string>());
        var screenshot = await _awarenessService.CaptureScreenshotAsync(ct).ConfigureAwait(false);
        if (screenshot == null || screenshot.ImageBytes.Length == 0)
        {
            return new DesktopAwarenessToolResult(
                ToolName: ToolCaptureDesktop,
                Success: false,
                ErrorMessage: "Failed to capture desktop screenshot.");
        }

        // Do not log image bytes or invent textual descriptions of screen contents.
        OrbitLogger.Info(LogCategory, $"Captured desktop screenshot ({screenshot.Width}x{screenshot.Height}, {screenshot.Format}).");
        return new DesktopAwarenessToolResult(
            ToolName: ToolCaptureDesktop,
            Success: true,
            Data: new
            {
                width = screenshot.Width,
                height = screenshot.Height,
                format = screenshot.Format,
                capturedAtUtc = screenshot.CapturedAtUtc
            },
            Screenshot: screenshot);
    }

    private async Task<DesktopAwarenessToolResult> InvokeGetDesktopSnapshotAsync(JsonElement? args, CancellationToken ct)
    {
        EnsureAllowedKeys(args, ["maxDepth", "maxElements", "includeScreenshot"]);
        int maxDepth = ReadClampedInt(args, "maxDepth", DefaultMaxDepth, 1, MaxAllowedDepth);
        int maxElements = ReadClampedInt(args, "maxElements", DefaultMaxElements, 1, MaxAllowedElements);
        bool includeScreenshot = ReadBool(args, "includeScreenshot", defaultValue: false);

        var opts = new DesktopAwarenessOptions(
            MaxDepth: maxDepth,
            MaxElements: maxElements,
            IncludeScreenshot: includeScreenshot,
            ExcludePasswordFields: true,
            ExcludeSelfProcess: true);

        var snapshot = await _awarenessService.CaptureSnapshotAsync(opts, ct).ConfigureAwait(false);
        return new DesktopAwarenessToolResult(
            ToolName: ToolGetDesktopSnapshot,
            Success: true,
            Data: new
            {
                capturedAtUtc = snapshot.CapturedAtUtc,
                activeWindow = snapshot.ActiveWindow,
                focusedElement = snapshot.FocusedElement,
                elements = snapshot.Elements,
                elementCount = snapshot.Elements.Count,
                hasScreenshot = snapshot.Screenshot != null,
                isTruncated = snapshot.IsPartial,
                warnings = snapshot.Warnings
            },
            Screenshot: snapshot.Screenshot,
            IsTruncated: snapshot.IsPartial);
    }

    public string BuildSystemPromptInstruction()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[ORBIT READ-ONLY DESKTOP AWARENESS TOOLS]");
        sb.AppendLine("You have optional on-demand, read-only desktop inspection tools provided by ORBIT Windows.");
        sb.AppendLine("ONLY request a tool when the user's question requires current desktop, active window, UI control, or screen context.");
        sb.AppendLine("Do NOT request tools for normal conversation or coding tasks that do not ask about the live desktop.");
        sb.AppendLine("To invoke a tool, respond ONLY with a single JSON object in this exact format (no extra prose):");
        sb.AppendLine("{\"orbit_tool_call\":{\"name\":\"<tool_name>\",\"arguments\":{}}}");
        sb.AppendLine("Available tools:");
        foreach (var def in Definitions)
        {
            sb.Append("- ").Append(def.Name).Append(": ").AppendLine(def.Description);
        }
        return sb.ToString();
    }

    private static void EnsureAllowedKeys(JsonElement? args, string[] allowedKeys)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return;
        var allowed = new HashSet<string>(allowedKeys, StringComparer.Ordinal);
        foreach (var prop in args.Value.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
            {
                throw new ArgumentException($"Unsupported argument '{prop.Name}'.");
            }
        }
    }

    private static int ReadClampedInt(JsonElement? args, string key, int defaultValue, int min, int max)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return defaultValue;
        if (!args.Value.TryGetProperty(key, out var prop) || prop.ValueKind == JsonValueKind.Null) return defaultValue;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int value))
        {
            throw new ArgumentException($"Argument '{key}' must be an integer.");
        }
        if (value < min || value > max)
        {
            throw new ArgumentException($"Argument '{key}' must be between {min} and {max}.");
        }
        return value;
    }

    private static bool ReadBool(JsonElement? args, string key, bool defaultValue)
    {
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return defaultValue;
        if (!args.Value.TryGetProperty(key, out var prop) || prop.ValueKind == JsonValueKind.Null) return defaultValue;
        if (prop.ValueKind != JsonValueKind.True && prop.ValueKind != JsonValueKind.False)
        {
            throw new ArgumentException($"Argument '{key}' must be a boolean.");
        }
        return prop.GetBoolean();
    }
}
