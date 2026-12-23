using System;
using System.Collections.Generic;

namespace Orbit.Services.DesktopInteraction;

public sealed record DesktopValidationResult(bool IsValid, string? ErrorMessage = null);

public sealed class DesktopActionValidator
{
    private readonly DesktopInteractionOptions _options;

    public DesktopActionValidator(DesktopInteractionOptions? options = null)
    {
        _options = options ?? new DesktopInteractionOptions();
    }

    public DesktopValidationResult ValidateSequence(DesktopActionSequence sequence)
    {
        if (sequence == null || string.IsNullOrWhiteSpace(sequence.SequenceId))
            return new DesktopValidationResult(false, "SequenceId is required.");

        if (sequence.Actions == null || sequence.Actions.Count == 0)
            return new DesktopValidationResult(false, "Action sequence cannot be empty.");

        if (sequence.Actions.Count > _options.MaxActionsPerSequence)
            return new DesktopValidationResult(false, $"Sequence exceeds maximum of {_options.MaxActionsPerSequence} actions.");

        foreach (var action in sequence.Actions)
        {
            var res = ValidateAction(action);
            if (!res.IsValid) return res;
        }

        return new DesktopValidationResult(true);
    }

    public DesktopValidationResult ValidateAction(DesktopAction action)
    {
        if (action == null || string.IsNullOrWhiteSpace(action.ActionId))
            return new DesktopValidationResult(false, "ActionId is required.");

        switch (action.Type)
        {
            case DesktopActionType.MoveMouse:
            case DesktopActionType.MoveMouseRelative:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopValidationResult(false, $"{action.Type} requires X and Y.");
                if (action.UseNormalizedCoordinates &&
                    (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000))
                    return new DesktopValidationResult(false, "Normalized X and Y must be within 0..1000.");
                break;

            case DesktopActionType.ClickCoordinates:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopValidationResult(false, "ClickCoordinates requires X and Y.");
                if (action.UseNormalizedCoordinates &&
                    (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000))
                    return new DesktopValidationResult(false, "Normalized X and Y must be within 0..1000.");
                if (action.ClickCount < 1 || action.ClickCount > 2)
                    return new DesktopValidationResult(false, "ClickCount must be 1 or 2.");
                break;

            case DesktopActionType.DragAndDrop:
                if (!action.X.HasValue || !action.Y.HasValue || !action.EndX.HasValue || !action.EndY.HasValue)
                    return new DesktopValidationResult(false, "DragAndDrop requires start and end coordinates.");
                if (action.UseNormalizedCoordinates &&
                    (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000 ||
                     action.EndX.Value < 0 || action.EndX.Value > 1000 || action.EndY.Value < 0 || action.EndY.Value > 1000))
                    return new DesktopValidationResult(false, "Normalized drag coordinates must be within 0..1000.");
                break;

            case DesktopActionType.Scroll:
                if (action.ScrollDeltaX == 0 && action.ScrollDeltaY == 0)
                    return new DesktopValidationResult(false, "Scroll requires non-zero delta.");
                if (Math.Abs(action.ScrollDeltaX) > _options.MaxScrollDelta || Math.Abs(action.ScrollDeltaY) > _options.MaxScrollDelta)
                    return new DesktopValidationResult(false, $"Scroll delta exceeds limit ({_options.MaxScrollDelta}).");
                break;

            case DesktopActionType.KeyPress:
            case DesktopActionType.KeyboardShortcut:
                if (action.Keys == null || action.Keys.Count == 0 || action.Keys.Count > 4)
                    return new DesktopValidationResult(false, "Shortcut requires 1 to 4 keys.");
                foreach (var k in action.Keys)
                {
                    if (!KeyboardController.TryResolveKey(k, out _))
                        return new DesktopValidationResult(false, $"Unsupported key '{k}'.");
                }
                break;

            case DesktopActionType.TypeText:
                if (string.IsNullOrEmpty(action.Text))
                    return new DesktopValidationResult(false, "TypeText requires non-empty text.");
                if (action.Text.Length > _options.MaxTextLength)
                    return new DesktopValidationResult(false, $"Text exceeds max length ({_options.MaxTextLength}).");
                break;

            case DesktopActionType.ClickElement:
            case DesktopActionType.InvokeElement:
            case DesktopActionType.SelectElement:
            case DesktopActionType.ExpandElement:
                if (action.Target == null)
                    return new DesktopValidationResult(false, $"{action.Type} requires a valid target.");
                if (action.Target.IsExpired(DateTime.UtcNow))
                    return new DesktopValidationResult(false, "Target element reference has expired.");
                break;

            case DesktopActionType.SetElementValue:
                if (action.Target == null || action.Text == null)
                    return new DesktopValidationResult(false, "SetElementValue requires target and text.");
                if (action.Text.Length > _options.MaxTextLength)
                    return new DesktopValidationResult(false, $"Text exceeds max length ({_options.MaxTextLength}).");
                if (action.Target.IsExpired(DateTime.UtcNow))
                    return new DesktopValidationResult(false, "Target element reference has expired.");
                break;

            case DesktopActionType.LaunchApp:
                if (string.IsNullOrWhiteSpace(action.AppQuery ?? action.Text))
                    return new DesktopValidationResult(false, "LaunchApp requires an application name or id.");
                break;

            case DesktopActionType.FocusWindow:
                if (!action.WindowHandle.HasValue && string.IsNullOrWhiteSpace(action.AppQuery ?? action.Text))
                    return new DesktopValidationResult(false, "FocusWindow requires windowHandle or query.");
                break;

            case DesktopActionType.Wait:
                int waitMs = action.WaitMs ?? 250;
                if (waitMs < 10 || waitMs > 10_000)
                    return new DesktopValidationResult(false, "Wait duration must be between 10 and 10000 ms.");
                break;

            case DesktopActionType.OverlayLabel:
                if (!action.X.HasValue || !action.Y.HasValue || string.IsNullOrWhiteSpace(action.Text))
                    return new DesktopValidationResult(false, "OverlayLabel requires X, Y (0..1000) and non-empty Text.");
                if (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000)
                    return new DesktopValidationResult(false, "OverlayLabel X and Y must be within 0..1000.");
                break;

            case DesktopActionType.OverlayBox:
            case DesktopActionType.OverlayCircle:
                if (!action.X.HasValue || !action.Y.HasValue || !action.Width.HasValue || !action.Height.HasValue)
                    return new DesktopValidationResult(false, $"{action.Type} requires X, Y, Width, and Height (0..1000).");
                if (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000 ||
                    action.Width.Value < 1 || action.Width.Value > 1000 || action.Height.Value < 1 || action.Height.Value > 1000)
                    return new DesktopValidationResult(false, $"{action.Type} bounds must be within 0..1000.");
                break;

            case DesktopActionType.OverlayColorShape:
                if (action.PathPoints != null && action.PathPoints.Count > 0)
                {
                    if (action.PathPoints.Count < 3)
                        return new DesktopValidationResult(false, "OverlayColorShape with 'points' requires at least 3 vertices.");
                    if (action.PathPoints.Count > 120)
                        return new DesktopValidationResult(false, "OverlayColorShape exceeds maximum of 120 vertices.");
                    foreach (var (px, py) in action.PathPoints)
                    {
                        if (px < 0 || px > 1000 || py < 0 || py > 1000)
                            return new DesktopValidationResult(false, "OverlayColorShape points must be within 0..1000.");
                    }
                }
                else
                {
                    if (!action.X.HasValue || !action.Y.HasValue || !action.Width.HasValue || !action.Height.HasValue)
                        return new DesktopValidationResult(false, "OverlayColorShape requires 'points' or X, Y, Width, Height (0..1000).");
                    if (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000 ||
                        action.Width.Value < 1 || action.Width.Value > 1000 || action.Height.Value < 1 || action.Height.Value > 1000)
                        return new DesktopValidationResult(false, "OverlayColorShape bounds must be within 0..1000.");
                }
                break;

            case DesktopActionType.MovePath:
                if (action.Loops < 1 || action.Loops > 10)
                    return new DesktopValidationResult(false, "MovePath loops must be between 1 and 10.");
                if (action.PathPoints != null && action.PathPoints.Count > 0)
                {
                    if (action.PathPoints.Count < 2)
                        return new DesktopValidationResult(false, "MovePath requires at least 2 points.");
                    if (action.PathPoints.Count > 120)
                        return new DesktopValidationResult(false, "MovePath exceeds maximum of 120 control points.");
                    foreach (var (px, py) in action.PathPoints)
                    {
                        if (px < 0 || px > 1000 || py < 0 || py > 1000)
                            return new DesktopValidationResult(false, "MovePath points must be within 0..1000.");
                    }
                }
                else
                {
                    if (!action.X.HasValue || !action.Y.HasValue || !action.Width.HasValue || !action.Height.HasValue)
                        return new DesktopValidationResult(false, "MovePath requires either 'points' or preset bounds (x, y, width, height).");
                    if (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000 ||
                        action.Width.Value < 1 || action.Width.Value > 1000 || action.Height.Value < 1 || action.Height.Value > 1000)
                        return new DesktopValidationResult(false, "MovePath bounds must be within 0..1000.");
                }
                break;

            case DesktopActionType.DrawPath:
                if (action.PathPoints != null && action.PathPoints.Count > 0)
                {
                    if (action.PathPoints.Count < 2)
                        return new DesktopValidationResult(false, "DrawPath requires at least 2 points.");
                    if (action.PathPoints.Count > 120)
                        return new DesktopValidationResult(false, "DrawPath exceeds maximum of 120 control points.");
                    foreach (var (px, py) in action.PathPoints)
                    {
                        if (px < 0 || px > 1000 || py < 0 || py > 1000)
                            return new DesktopValidationResult(false, "DrawPath points must be within 0..1000.");
                    }
                }
                else
                {
                    if (!action.X.HasValue || !action.Y.HasValue || !action.Width.HasValue || !action.Height.HasValue)
                        return new DesktopValidationResult(false, "DrawPath requires either 'points' or preset bounds (x, y, width, height).");
                    if (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000 ||
                        action.Width.Value < 1 || action.Width.Value > 1000 || action.Height.Value < 1 || action.Height.Value > 1000)
                        return new DesktopValidationResult(false, "DrawPath bounds must be within 0..1000.");
                }
                break;

            case DesktopActionType.OverlayLine:
            case DesktopActionType.OverlayArrow:
                if (!action.X.HasValue || !action.Y.HasValue || !action.EndX.HasValue || !action.EndY.HasValue)
                    return new DesktopValidationResult(false, $"{action.Type} requires X, Y, EndX, EndY (0..1000).");
                if (action.X.Value < 0 || action.X.Value > 1000 || action.Y.Value < 0 || action.Y.Value > 1000 ||
                    action.EndX.Value < 0 || action.EndX.Value > 1000 || action.EndY.Value < 0 || action.EndY.Value > 1000)
                    return new DesktopValidationResult(false, $"{action.Type} coordinates must be within 0..1000.");
                break;

            case DesktopActionType.ClearOverlay:
                break;
        }

        return new DesktopValidationResult(true);
    }
}
