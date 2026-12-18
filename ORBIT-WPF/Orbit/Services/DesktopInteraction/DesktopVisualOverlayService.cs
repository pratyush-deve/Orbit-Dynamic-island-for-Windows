using System;
using System.Windows;
using Orbit.UI;

namespace Orbit.Services.DesktopInteraction;

public interface IDesktopVisualOverlayService
{
    void ShowLabel(int normX, int normY, string text, string? color = null);
    void ShowBox(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null);
    void ShowCircle(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null) { }
    void ShowLine(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null);
    void ShowArrow(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null) { }
    string BeginColorableShape(string shapeKind, int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null)
        => Guid.NewGuid().ToString("N");
    void AddColoringBrushStroke(string shapeId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null) { }
    void CompleteColorableShape(string shapeId) { }
    void Clear();
}

/// <summary>
/// Manages OpenSky-style live click-through visual cards, labels, highlight boxes, circles,
/// arrows, lines, and progressive cursor-painted shape fills on the Windows desktop.
/// </summary>
public sealed class DesktopVisualOverlayService : IDesktopVisualOverlayService
{
    private DesktopVisualOverlayWindow? _window;

    public void ShowLabel(int normX, int normY, string text, string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.AddLabel(normX, normY, text, color);
        });
    }

    public void ShowBox(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.AddBox(normX, normY, normWidth, normHeight, text, color);
        });
    }

    public void ShowCircle(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.AddCircle(normX, normY, normWidth, normHeight, text, color);
        });
    }

    public void ShowLine(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.AddLine(normX1, normY1, normX2, normY2, text, color, withArrowHead: false);
        });
    }

    public void ShowArrow(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.AddLine(normX1, normY1, normX2, normY2, text, color, withArrowHead: true);
        });
    }

    public string BeginColorableShape(
        string shapeKind,
        int normX,
        int normY,
        int normWidth,
        int normHeight,
        string? text = null,
        string? color = null)
    {
        string shapeId = Guid.NewGuid().ToString("N");
        var app = Application.Current;
        if (app?.Dispatcher == null) return shapeId;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.BeginColorableShape(shapeId, shapeKind, normX, normY, normWidth, normHeight, text, color);
        });
        return shapeId;
    }

    public void AddColoringBrushStroke(
        string shapeId,
        int fromNormX,
        int fromNormY,
        int toNormX,
        int toNormY,
        string? color = null)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window?.AddColoringBrushStroke(shapeId, fromNormX, fromNormY, toNormX, toNormY, color);
        });
    }

    public void CompleteColorableShape(string shapeId)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window?.CompleteColorableShape(shapeId);
        });
    }

    public void Clear()
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window?.ClearAll();
        });
    }
}
