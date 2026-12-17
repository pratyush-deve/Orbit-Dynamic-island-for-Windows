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
                break;

            case DesktopActionType.ClickCoordinates:
                if (!action.X.HasValue || !action.Y.HasValue)
                    return new DesktopValidationResult(false, "ClickCoordinates requires X and Y.");
                if (action.ClickCount < 1 || action.ClickCount > 2)
                    return new DesktopValidationResult(false, "ClickCount must be 1 or 2.");
                break;

            case DesktopActionType.DragAndDrop:
                if (!action.X.HasValue || !action.Y.HasValue || !action.EndX.HasValue || !action.EndY.HasValue)
                    return new DesktopValidationResult(false, "DragAndDrop requires start and end coordinates.");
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
        }

        return new DesktopValidationResult(true);
    }
}
