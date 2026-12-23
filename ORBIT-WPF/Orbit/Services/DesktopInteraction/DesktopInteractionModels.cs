using System;
using System.Collections.Generic;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public enum DesktopActionType
{
    MoveMouse,
    MoveMouseRelative,
    MovePath,
    ClickCoordinates,
    ClickElement,
    MouseDown,
    MouseUp,
    Scroll,
    DragAndDrop,
    KeyPress,
    KeyboardShortcut,
    TypeText,
    InvokeElement,
    SelectElement,
    ExpandElement,
    SetElementValue,
    LaunchApp,
    FocusWindow,
    Wait,
    OverlayLabel,
    OverlayBox,
    OverlayCircle,
    OverlayLine,
    OverlayArrow,
    OverlayColorShape,
    DrawPath,
    ClearOverlay
}

public enum DesktopMouseButton
{
    Left,
    Right,
    Middle
}

public enum DesktopActionRiskLevel
{
    Low,
    Moderate,
    High
}

public enum DesktopExecutionStatus
{
    Idle,
    InspectingDesktop,
    IdentifyingTarget,
    WaitingForApproval,
    Approved,
    Executing,
    Verifying,
    Completed,
    Rejected,
    Cancelled,
    InterruptedByUser,
    EmergencyStopped,
    Error
}

public sealed record DesktopElementTarget(
    string TargetId,
    long WindowHandle,
    string AutomationId,
    string Name,
    string ControlType,
    string ClassName,
    DesktopBoundingRect Bounds,
    DateTime CapturedAtUtc,
    int ExpirySeconds = 60)
{
    public bool IsExpired(DateTime utcNow) => (utcNow - CapturedAtUtc).TotalSeconds > ExpirySeconds;
}

public sealed record DesktopAction(
    string ActionId,
    DesktopActionType Type,
    DesktopElementTarget? Target = null,
    int? X = null,
    int? Y = null,
    int? EndX = null,
    int? EndY = null,
    DesktopMouseButton Button = DesktopMouseButton.Left,
    int ClickCount = 1,
    int ScrollDeltaX = 0,
    int ScrollDeltaY = 0,
    IReadOnlyList<string>? Keys = null,
    string? Text = null,
    bool? Expand = null,
    string? Reason = null,
    int? WaitMs = null,
    long? WindowHandle = null,
    string? AppQuery = null,
    bool UseNormalizedCoordinates = false,
    int? Width = null,
    int? Height = null,
    string? Color = null,
    string? ShapeKind = null,
    bool AnimateFill = false,
    bool? PressMouse = null,
    IReadOnlyList<(int X, int Y)>? PathPoints = null,
    double? StartAngleDeg = null,
    double? EndAngleDeg = null,
    bool SmoothPath = true,
    double StrokeThickness = 4.0,
    int Loops = 1);

public sealed record DesktopActionSequence(
    string SequenceId,
    IReadOnlyList<DesktopAction> Actions,
    string Reason,
    string RequestedBy = "Antigravity");

public sealed record DesktopActionResult(
    string ActionId,
    bool Success,
    string UsedStrategy,
    string Message,
    string? ErrorCode = null);

public sealed record DesktopExecutionResult(
    string SequenceId,
    bool Success,
    DesktopExecutionStatus FinalStatus,
    IReadOnlyList<DesktopActionResult> ActionResults,
    string Summary,
    string? ErrorCode = null);

public sealed record DesktopInteractionOptions(
    int MaxActionsPerSequence = 50,
    int MaxSequenceDurationMs = 150_000,
    int MaxTextLength = 1000,
    int MaxScrollDelta = 2400,
    int MaxDragDurationMs = 3000,
    int ApprovalTimeoutMs = 45_000,
    int TypingDelayMs = 15,
    int MinCursorGlideDurationMs = 340,
    int MaxCursorGlideDurationMs = 820,
    int CursorGlideFrameMs = 15,
    int ColoringFrameMs = 24);

public sealed record VirtualScreenBounds(int Left, int Top, int Width, int Height)
{
    public bool Contains(int x, int y) =>
        Width > 0 && Height > 0 && x >= Left && x < Left + Width && y >= Top && y < Top + Height;
}
