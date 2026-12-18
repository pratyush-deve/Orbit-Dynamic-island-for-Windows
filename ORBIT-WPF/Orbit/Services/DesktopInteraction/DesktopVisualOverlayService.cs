using System;
using System.Collections.Generic;
using System.Windows;
using Orbit.UI;

namespace Orbit.Services.DesktopInteraction;

public interface IDesktopVisualOverlayService
{
    bool HasVisibleOverlay => false;
    void ShowLabel(int normX, int normY, string text, string? color = null);
    void ShowBox(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null);
    void ShowCircle(int normX, int normY, int normWidth, int normHeight, string? text = null, string? color = null) { }
    void ShowLine(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null);
    void ShowArrow(int normX1, int normY1, int normX2, int normY2, string? text = null, string? color = null) { }
    string BeginColorableShape(
        string shapeKind,
        int normX,
        int normY,
        int normWidth,
        int normHeight,
        string? text = null,
        string? color = null,
        IReadOnlyList<(int NormX, int NormY)>? polygonPoints = null,
        bool drawOutline = false)
        => Guid.NewGuid().ToString("N");
    void AddColoringBrushStroke(string shapeId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null) { }
    void CompleteColorableShape(string shapeId) { }
    string BeginAnimatedPath(string? text = null, string? color = null, double thickness = 4.0)
        => Guid.NewGuid().ToString("N");
    void AddAnimatedPathSegment(string pathId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null, double thickness = 4.0) { }
    void CompleteAnimatedPath(string pathId, bool withArrowHead = false, int tailNormX = 0, int tailNormY = 0, int tipNormX = 0, int tipNormY = 0) { }
    void Clear();
}

/// <summary>
/// Manages OpenSky-style live click-through visual cards, labels, highlight boxes, circles,
/// arrows, lines, and progressive cursor-painted shape fills on the Windows desktop.
/// </summary>
public sealed class DesktopVisualOverlayService : IDesktopVisualOverlayService
{
    private DesktopVisualOverlayWindow? _window;
    private volatile bool _hasVisibleOverlay;

    public bool HasVisibleOverlay => _hasVisibleOverlay;

    public void ShowLabel(int normX, int normY, string text, string? color = null)
    {
        _hasVisibleOverlay = true;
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
        _hasVisibleOverlay = true;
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
        _hasVisibleOverlay = true;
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
        _hasVisibleOverlay = true;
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
        _hasVisibleOverlay = true;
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
        string? color = null,
        IReadOnlyList<(int NormX, int NormY)>? polygonPoints = null,
        bool drawOutline = false)
    {
        _hasVisibleOverlay = true;
        string shapeId = Guid.NewGuid().ToString("N");
        var app = Application.Current;
        if (app?.Dispatcher == null) return shapeId;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.BeginColorableShape(shapeId, shapeKind, normX, normY, normWidth, normHeight, text, color, polygonPoints, drawOutline);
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

    public string BeginAnimatedPath(string? text = null, string? color = null, double thickness = 4.0)
    {
        _hasVisibleOverlay = true;
        string pathId = Guid.NewGuid().ToString("N");
        var app = Application.Current;
        if (app?.Dispatcher == null) return pathId;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window ??= new DesktopVisualOverlayWindow();
            _window.BeginAnimatedPath(pathId, text, color, thickness);
        });
        return pathId;
    }

    public void AddAnimatedPathSegment(string pathId, int fromNormX, int fromNormY, int toNormX, int toNormY, string? color = null, double thickness = 4.0)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window?.AddAnimatedPathSegment(pathId, fromNormX, fromNormY, toNormX, toNormY, color, thickness);
        });
    }

    public void CompleteAnimatedPath(string pathId, bool withArrowHead = false, int tailNormX = 0, int tailNormY = 0, int tipNormX = 0, int tipNormY = 0)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window?.CompleteAnimatedPath(pathId, withArrowHead, tailNormX, tailNormY, tipNormX, tipNormY);
        });
    }

    public void Clear()
    {
        _hasVisibleOverlay = false;
        var app = Application.Current;
        if (app?.Dispatcher == null) return;

        app.Dispatcher.InvokeAsync(() =>
        {
            _window?.ClearAll();
        });
    }
}
