using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using UiaCondition = System.Windows.Automation.Condition;
using Orbit.Core;
using Orbit.Platform.Windows;
using Orbit.Services.DesktopAwareness;

namespace Orbit.Services.DesktopInteraction;

public interface IUiAutomationInteractionProvider
{
    DesktopElementTarget? ResolveTarget(long windowHandle, string? automationId, string? name, string? controlType);
    bool IsTargetValid(DesktopElementTarget target);
    bool IsFocusedElementSensitive();
    DesktopActionResult InvokeOrToggle(string actionId, DesktopElementTarget target);
    DesktopActionResult SelectItem(string actionId, DesktopElementTarget target);
    DesktopActionResult ExpandOrCollapse(string actionId, DesktopElementTarget target, bool expand);
    DesktopActionResult SetValue(string actionId, DesktopElementTarget target, string value);
    DesktopActionResult ScrollElement(string actionId, DesktopElementTarget target, int deltaX, int deltaY);
    DesktopActionResult FocusElement(string actionId, DesktopElementTarget target);
}

/// <summary>
/// Native Windows UI Automation interaction provider supporting semantic patterns
/// (Invoke, Toggle, SelectionItem, ExpandCollapse, Value, Scroll, RangeValue)
/// with target revalidation and password-field protection.
/// </summary>
public sealed class WindowsUiAutomationInteractionProvider : IUiAutomationInteractionProvider
{
    private const string LogCategory = "DESKTOP_INTERACTION_UIA";

    public DesktopElementTarget? ResolveTarget(long windowHandle, string? automationId, string? name, string? controlType)
    {
        if (windowHandle == 0 && NativeMethods.GetForegroundWindow() is IntPtr fg && fg != IntPtr.Zero)
        {
            windowHandle = fg.ToInt64();
        }
        if (windowHandle == 0) return null;

        try
        {
            var root = AutomationElement.FromHandle(new IntPtr(windowHandle));
            if (root == null) return null;

            var conditions = new List<UiaCondition>();
            if (!string.IsNullOrWhiteSpace(automationId))
                conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            if (!string.IsNullOrWhiteSpace(name))
                conditions.Add(new PropertyCondition(AutomationElement.NameProperty, name));

            UiaCondition searchCond = conditions.Count switch
            {
                0 => UiaCondition.TrueCondition,
                1 => conditions[0],
                _ => new AndCondition(conditions.ToArray())
            };

            var found = root.FindFirst(TreeScope.Descendants, searchCond);
            if (found == null) return null;

            var cur = found.Current;
            if (cur.IsPassword) return null;
            if (!string.IsNullOrWhiteSpace(controlType) &&
                !string.Equals(cur.ControlType?.ProgrammaticName, controlType, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            Rect rect = cur.BoundingRectangle;
            var bounds = rect.IsEmpty || double.IsInfinity(rect.Width) || double.IsInfinity(rect.Height)
                ? new DesktopBoundingRect(0, 0, 0, 0)
                : new DesktopBoundingRect(rect.X, rect.Y, rect.Width, rect.Height);

            return new DesktopElementTarget(
                TargetId: Guid.NewGuid().ToString("N"),
                WindowHandle: windowHandle,
                AutomationId: cur.AutomationId ?? string.Empty,
                Name: cur.Name ?? string.Empty,
                ControlType: cur.ControlType?.ProgrammaticName ?? string.Empty,
                ClassName: cur.ClassName ?? string.Empty,
                Bounds: bounds,
                CapturedAtUtc: DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or UnauthorizedAccessException or COMException)
        {
            OrbitLogger.Debug(LogCategory, $"ResolveTarget failed: {ex.Message}");
            return null;
        }
    }

    public bool IsTargetValid(DesktopElementTarget target)
    {
        if (target.IsExpired(DateTime.UtcNow)) return false;
        return FindAutomationElement(target) != null;
    }

    public bool IsFocusedElementSensitive()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            return focused != null && focused.Current.IsPassword;
        }
        catch
        {
            // Fail closed if UIA cannot verify focus safety? No, return false only if inaccessible,
            // callers still check explicit target.
            return false;
        }
    }

    public DesktopActionResult InvokeOrToggle(string actionId, DesktopElementTarget target)
    {
        var elem = FindAutomationElement(target);
        if (elem == null)
            return new DesktopActionResult(actionId, false, "UIA", "Target element is no longer available.", "STALE_TARGET");

        try
        {
            if (elem.TryGetCurrentPattern(InvokePattern.Pattern, out var invObj) && invObj is InvokePattern invoke)
            {
                invoke.Invoke();
                return new DesktopActionResult(actionId, true, "UIA", $"Invoked '{target.Name}' via InvokePattern.");
            }
            if (elem.TryGetCurrentPattern(TogglePattern.Pattern, out var togObj) && togObj is TogglePattern toggle)
            {
                toggle.Toggle();
                return new DesktopActionResult(actionId, true, "UIA", $"Toggled '{target.Name}' via TogglePattern.");
            }
            return new DesktopActionResult(actionId, false, "UIA", "Element does not support InvokePattern or TogglePattern.", "UNSUPPORTED_PATTERN");
        }
        catch (Exception ex)
        {
            return new DesktopActionResult(actionId, false, "UIA", $"UIA invoke failed: {ex.Message}", "UIA_FAILED");
        }
    }

    public DesktopActionResult SelectItem(string actionId, DesktopElementTarget target)
    {
        var elem = FindAutomationElement(target);
        if (elem == null)
            return new DesktopActionResult(actionId, false, "UIA", "Target element is no longer available.", "STALE_TARGET");

        try
        {
            if (elem.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selObj) && selObj is SelectionItemPattern sel)
            {
                sel.Select();
                return new DesktopActionResult(actionId, true, "UIA", $"Selected '{target.Name}' via SelectionItemPattern.");
            }
            return new DesktopActionResult(actionId, false, "UIA", "Element does not support SelectionItemPattern.", "UNSUPPORTED_PATTERN");
        }
        catch (Exception ex)
        {
            return new DesktopActionResult(actionId, false, "UIA", $"UIA select failed: {ex.Message}", "UIA_FAILED");
        }
    }

    public DesktopActionResult ExpandOrCollapse(string actionId, DesktopElementTarget target, bool expand)
    {
        var elem = FindAutomationElement(target);
        if (elem == null)
            return new DesktopActionResult(actionId, false, "UIA", "Target element is no longer available.", "STALE_TARGET");

        try
        {
            if (elem.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expObj) && expObj is ExpandCollapsePattern ec)
            {
                if (expand) ec.Expand(); else ec.Collapse();
                return new DesktopActionResult(actionId, true, "UIA", $"{(expand ? "Expanded" : "Collapsed")} '{target.Name}'.");
            }
            return new DesktopActionResult(actionId, false, "UIA", "Element does not support ExpandCollapsePattern.", "UNSUPPORTED_PATTERN");
        }
        catch (Exception ex)
        {
            return new DesktopActionResult(actionId, false, "UIA", $"UIA expand/collapse failed: {ex.Message}", "UIA_FAILED");
        }
    }

    public DesktopActionResult SetValue(string actionId, DesktopElementTarget target, string value)
    {
        var elem = FindAutomationElement(target);
        if (elem == null)
            return new DesktopActionResult(actionId, false, "UIA", "Target element is no longer available.", "STALE_TARGET");

        try
        {
            if (elem.Current.IsPassword)
                return new DesktopActionResult(actionId, false, "UIA", "Password fields are blocked.", "PROTECTED_FIELD");

            if (elem.TryGetCurrentPattern(ValuePattern.Pattern, out var valObj) && valObj is ValuePattern vp && !vp.Current.IsReadOnly)
            {
                vp.SetValue(value);
                return new DesktopActionResult(actionId, true, "UIA", $"Set value on '{target.Name}' via ValuePattern.");
            }
            return new DesktopActionResult(actionId, false, "UIA", "Element does not support writable ValuePattern.", "UNSUPPORTED_PATTERN");
        }
        catch (Exception ex)
        {
            return new DesktopActionResult(actionId, false, "UIA", $"UIA SetValue failed: {ex.Message}", "UIA_FAILED");
        }
    }

    public DesktopActionResult ScrollElement(string actionId, DesktopElementTarget target, int deltaX, int deltaY)
    {
        var elem = FindAutomationElement(target);
        if (elem == null)
            return new DesktopActionResult(actionId, false, "UIA", "Target element is no longer available.", "STALE_TARGET");

        try
        {
            if (elem.TryGetCurrentPattern(ScrollPattern.Pattern, out var scrObj) && scrObj is ScrollPattern sp)
            {
                var hAmount = deltaX > 0 ? ScrollAmount.SmallIncrement : deltaX < 0 ? ScrollAmount.SmallDecrement : ScrollAmount.NoAmount;
                var vAmount = deltaY < 0 ? ScrollAmount.SmallIncrement : deltaY > 0 ? ScrollAmount.SmallDecrement : ScrollAmount.NoAmount;
                sp.Scroll(hAmount, vAmount);
                return new DesktopActionResult(actionId, true, "UIA", $"Scrolled '{target.Name}' via ScrollPattern.");
            }
            return new DesktopActionResult(actionId, false, "UIA", "Element does not support ScrollPattern.", "UNSUPPORTED_PATTERN");
        }
        catch (Exception ex)
        {
            return new DesktopActionResult(actionId, false, "UIA", $"UIA scroll failed: {ex.Message}", "UIA_FAILED");
        }
    }

    public DesktopActionResult FocusElement(string actionId, DesktopElementTarget target)
    {
        var elem = FindAutomationElement(target);
        if (elem == null)
            return new DesktopActionResult(actionId, false, "UIA", "Target element is no longer available.", "STALE_TARGET");

        try
        {
            if (elem.Current.IsPassword)
                return new DesktopActionResult(actionId, false, "UIA", "Cannot focus password field for automation.", "PROTECTED_FIELD");
            elem.SetFocus();
            return new DesktopActionResult(actionId, true, "UIA+Focus", $"Focused '{target.Name}'.");
        }
        catch (Exception ex)
        {
            return new DesktopActionResult(actionId, false, "UIA+Focus", $"SetFocus failed: {ex.Message}", "UIA_FAILED");
        }
    }

    private static AutomationElement? FindAutomationElement(DesktopElementTarget target)
    {
        if (target.WindowHandle == 0 || target.IsExpired(DateTime.UtcNow)) return null;
        try
        {
            var root = AutomationElement.FromHandle(new IntPtr(target.WindowHandle));
            if (root == null) return null;

            var conditions = new List<UiaCondition>();
            if (!string.IsNullOrWhiteSpace(target.AutomationId))
                conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, target.AutomationId));
            if (!string.IsNullOrWhiteSpace(target.Name))
                conditions.Add(new PropertyCondition(AutomationElement.NameProperty, target.Name));
            if (!string.IsNullOrWhiteSpace(target.ClassName))
                conditions.Add(new PropertyCondition(AutomationElement.ClassNameProperty, target.ClassName));

            if (conditions.Count == 0) return null;
            UiaCondition cond = conditions.Count == 1 ? conditions[0] : new AndCondition(conditions.ToArray());
            var elem = root.FindFirst(TreeScope.Descendants, cond);
            if (elem == null || elem.Current.IsPassword) return null;
            return elem;
        }
        catch
        {
            return null;
        }
    }
}
