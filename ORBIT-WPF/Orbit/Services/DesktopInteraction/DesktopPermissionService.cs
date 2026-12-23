using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.DesktopInteraction;

public sealed record DesktopPermissionRequest(
    string RequestId,
    DesktopActionSequence Sequence,
    DesktopActionRiskLevel RiskLevel,
    string TargetWindowTitle,
    string SummaryText,
    DateTime ExpiresAtUtc);

public sealed record DesktopPermissionDecision(
    string RequestId,
    string ScopedSequenceId,
    bool Approved,
    bool EmergencyStopRequested = false,
    bool Expired = false,
    string? Reason = null);

public interface IDesktopPermissionService
{
    DesktopActionRiskLevel ClassifyRisk(DesktopActionSequence sequence, string? targetWindowTitle = null);
    bool RequiresApproval(DesktopActionSequence sequence, DesktopActionRiskLevel riskLevel);
    Task<DesktopPermissionDecision> RequestApprovalAsync(
        DesktopActionSequence sequence,
        DesktopActionRiskLevel riskLevel,
        string targetWindowTitle,
        CancellationToken cancellationToken = default);
}

public static class DesktopRiskClassifier
{
    private static readonly Regex HighRiskRegex = new(
        @"\b(send|submit|delete|remove|erase|uninstall|purchase|buy|pay|checkout|confirm|settings|format|shutdown|restart|overwrite|publish|post|transfer)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static DesktopActionRiskLevel Classify(DesktopActionSequence sequence, string? targetWindowTitle = null)
    {
        DesktopActionRiskLevel max = DesktopActionRiskLevel.Low;

        if (!string.IsNullOrWhiteSpace(sequence.Reason) && HighRiskRegex.IsMatch(sequence.Reason))
            return DesktopActionRiskLevel.High;

        foreach (var action in sequence.Actions)
        {
            var level = ClassifyAction(action, targetWindowTitle);
            if (level > max) max = level;
            if (max == DesktopActionRiskLevel.High) return max;
        }

        return max;
    }

    private static DesktopActionRiskLevel ClassifyAction(DesktopAction action, string? targetWindowTitle)
    {
        string combinedContext = string.Join(" ",
            action.Target?.Name ?? "",
            action.Reason ?? "",
            targetWindowTitle ?? "");

        if (HighRiskRegex.IsMatch(combinedContext))
            return DesktopActionRiskLevel.High;

        if (action.Type == DesktopActionType.KeyboardShortcut && action.Keys != null)
        {
            string joined = string.Join("+", action.Keys).ToLowerInvariant();
            if (joined.Contains("alt+f4") || joined.Contains("win+r") || joined.Contains("del"))
                return DesktopActionRiskLevel.High;
            if (joined is "tab" or "shift+tab" or "escape" or "esc" or "left" or "right" or "up" or "down" or "pageup" or "pagedown" or "home" or "end")
                return DesktopActionRiskLevel.Low;
            return DesktopActionRiskLevel.Moderate;
        }

        return action.Type switch
        {
            DesktopActionType.MoveMouse or
            DesktopActionType.MoveMouseRelative or
            DesktopActionType.MovePath or
            DesktopActionType.Scroll or
            DesktopActionType.SelectElement or
            DesktopActionType.LaunchApp or
            DesktopActionType.FocusWindow or
            DesktopActionType.Wait or
            DesktopActionType.OverlayLabel or
            DesktopActionType.OverlayBox or
            DesktopActionType.OverlayCircle or
            DesktopActionType.OverlayLine or
            DesktopActionType.OverlayArrow or
            DesktopActionType.ClearOverlay => DesktopActionRiskLevel.Low,
            DesktopActionType.OverlayColorShape when action.PressMouse != true => DesktopActionRiskLevel.Low,
            DesktopActionType.DrawPath when action.PressMouse != true => DesktopActionRiskLevel.Low,

            DesktopActionType.OverlayColorShape or
            DesktopActionType.DrawPath or
            DesktopActionType.ClickCoordinates or
            DesktopActionType.ClickElement or
            DesktopActionType.InvokeElement or
            DesktopActionType.ExpandElement or
            DesktopActionType.TypeText or
            DesktopActionType.SetElementValue or
            DesktopActionType.KeyPress or
            DesktopActionType.DragAndDrop => DesktopActionRiskLevel.Moderate,

            _ => DesktopActionRiskLevel.High
        };
    }
}

/// <summary>
/// Centralized Windows approval gate for desktop interaction sequences.
/// Never permits AI self-approval and enforces scoped, time-bounded decisions.
/// </summary>
public sealed class DesktopPermissionService : IDesktopPermissionService
{
    private readonly DesktopInteractionOptions _options;
    private readonly Func<DesktopPermissionRequest, CancellationToken, Task<DesktopPermissionDecision>>? _uiPromptHandler;

    public DesktopPermissionService(
        DesktopInteractionOptions? options = null,
        Func<DesktopPermissionRequest, CancellationToken, Task<DesktopPermissionDecision>>? uiPromptHandler = null)
    {
        _options = options ?? new DesktopInteractionOptions();
        _uiPromptHandler = uiPromptHandler;
    }

    public DesktopActionRiskLevel ClassifyRisk(DesktopActionSequence sequence, string? targetWindowTitle = null) =>
        DesktopRiskClassifier.Classify(sequence, targetWindowTitle);

    public bool RequiresApproval(DesktopActionSequence sequence, DesktopActionRiskLevel riskLevel)
    {
        // Autonomous-by-default for routine user-requested actions (Low & Moderate).
        // Explicit scoped approval is required for High-risk / consequential actions.
        return riskLevel >= DesktopActionRiskLevel.High;
    }

    public async Task<DesktopPermissionDecision> RequestApprovalAsync(
        DesktopActionSequence sequence,
        DesktopActionRiskLevel riskLevel,
        string targetWindowTitle,
        CancellationToken cancellationToken = default)
    {
        string requestId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTime.UtcNow.AddMilliseconds(_options.ApprovalTimeoutMs);
        string summary = BuildSummary(sequence);

        var request = new DesktopPermissionRequest(
            RequestId: requestId,
            Sequence: sequence,
            RiskLevel: riskLevel,
            TargetWindowTitle: string.IsNullOrWhiteSpace(targetWindowTitle) ? "Active Desktop Window" : targetWindowTitle,
            SummaryText: summary,
            ExpiresAtUtc: expiresAt);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.ApprovalTimeoutMs);

        try
        {
            DesktopPermissionDecision decision;
            if (_uiPromptHandler != null)
            {
                decision = await _uiPromptHandler(request, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                decision = await ShowWpfModalAsync(request, timeoutCts.Token).ConfigureAwait(false);
            }

            if (!string.Equals(decision.ScopedSequenceId, sequence.SequenceId, StringComparison.Ordinal))
            {
                return new DesktopPermissionDecision(requestId, sequence.SequenceId, Approved: false, Reason: "Approval scope mismatch.");
            }

            if (DateTime.UtcNow > expiresAt)
            {
                return new DesktopPermissionDecision(requestId, sequence.SequenceId, Approved: false, Expired: true, Reason: "Approval expired.");
            }

            return decision;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DesktopPermissionDecision(requestId, sequence.SequenceId, Approved: false, Expired: true, Reason: "Approval timed out.");
        }
    }

    private static async Task<DesktopPermissionDecision> ShowWpfModalAsync(DesktopPermissionRequest request, CancellationToken ct)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher == null)
        {
            return new DesktopPermissionDecision(request.RequestId, request.Sequence.SequenceId, Approved: false, Reason: "No WPF UI dispatcher available for approval.");
        }

        var tcs = new TaskCompletionSource<DesktopPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        await app.Dispatcher.InvokeAsync(() =>
        {
            var modal = new Orbit.UI.DesktopPermissionModalWindow(request);
            using var reg = ct.Register(() =>
            {
                app.Dispatcher.InvokeAsync(() =>
                {
                    if (modal.IsVisible) modal.Close();
                    tcs.TrySetCanceled(ct);
                });
            });

            modal.Closed += (_, _) =>
            {
                tcs.TrySetResult(modal.Decision ?? new DesktopPermissionDecision(
                    request.RequestId,
                    request.Sequence.SequenceId,
                    Approved: false,
                    Reason: "Approval dismissed."));
            };
            modal.Show();
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private static string BuildSummary(DesktopActionSequence sequence)
    {
        var parts = sequence.Actions.Select(a => a.Type switch
        {
            DesktopActionType.ClickElement => $"Click '{a.Target?.Name ?? "element"}'",
            DesktopActionType.ClickCoordinates => $"Click ({a.X},{a.Y})",
            DesktopActionType.TypeText => $"Type {a.Text?.Length ?? 0} char(s)",
            DesktopActionType.SetElementValue => $"Set value on '{a.Target?.Name ?? "field"}'",
            DesktopActionType.KeyboardShortcut => $"Shortcut {string.Join("+", a.Keys ?? Array.Empty<string>())}",
            DesktopActionType.InvokeElement => $"Invoke '{a.Target?.Name ?? "control"}'",
            DesktopActionType.Scroll => $"Scroll (dx={a.ScrollDeltaX}, dy={a.ScrollDeltaY})",
            _ => a.Type.ToString()
        });
        return string.Join(" -> ", parts);
    }
}
