using System.Collections.Generic;
using Orbit.Services.Mobile.RemotePc;
using Xunit;

namespace Orbit.Tests;

public class RemotePcInputServiceTests
{
    private sealed class FakeInjector : IRemotePcInputInjector
    {
        public RemotePcDisplayBounds Primary { get; set; } = new(0, 0, 1920, 1200);
        public RemotePcDisplayBounds VirtualDesktop { get; set; } = new(0, 0, 1920, 1200);
        public List<string> Events { get; } = new();

        public RemotePcDisplayBounds GetPrimaryMonitorBounds() => Primary;
        public RemotePcDisplayBounds GetVirtualDesktopBounds() => VirtualDesktop;

        public void SendMouseMoveAbsolute(int absX, int absY) => Events.Add($"MOVE:{absX},{absY}");
        public void SendMouseMoveRelative(int dx, int dy) => Events.Add($"RELMOVE:{dx},{dy}");
        public void SendMouseButtonFlag(uint mouseDataFlags, int absX, int absY, bool includeMove) =>
            Events.Add($"BTN:0x{mouseDataFlags:X}:{absX},{absY}:move={includeMove}");
        public void SendMouseWheel(int wheelDelta, bool horizontal) =>
            Events.Add($"WHEEL:{(horizontal ? "H" : "V")}:{wheelDelta}");
        public void SendVirtualKey(ushort vkCode, bool keyUp) =>
            Events.Add($"VK:0x{vkCode:X}:{(keyUp ? "UP" : "DOWN")}");
        public void SendUnicodeChar(char ch, bool keyUp) =>
            Events.Add($"UNI:{ch}:{(keyUp ? "UP" : "DOWN")}");
    }

    [Fact]
    public void CoordinateMapper_HandlesPrimaryAndNegativeMultiMonitorBounds()
    {
        var primary = new RemotePcDisplayBounds(0, 0, 1920, 1200);
        var (x0, y0) = RemotePcCoordinateMapper.MapNormalizedToVirtualDesktopAbsolute(0.0, 0.0, primary, primary);
        var (x1, y1) = RemotePcCoordinateMapper.MapNormalizedToVirtualDesktopAbsolute(1.0, 1.0, primary, primary);
        Assert.Equal((0, 0), (x0, y0));
        Assert.Equal((65535, 65535), (x1, y1));

        // Left monitor at -1920..0, primary at 0..1920 => virtual desktop width 3840
        var virtualBounds = new RemotePcDisplayBounds(-1920, 0, 3840, 1200);
        var (px, py) = RemotePcCoordinateMapper.MapNormalizedToVirtualDesktopAbsolute(0.0, 0.5, primary, virtualBounds);
        Assert.InRange(px, 32700, 32850);
        Assert.InRange(py, 32700, 32850);
    }

    [Fact]
    public void MouseClickDoubleClickAndReleaseAll_SequenceCorrectly()
    {
        var fake = new FakeInjector();
        using var svc = new RemotePcInputService(fake);

        Assert.True(svc.HandleMouseButton(RemotePcMouseButton.Left, RemotePcMouseAction.Click, 0.5, 0.5));
        Assert.Equal(2, fake.Events.Count);
        Assert.StartsWith("BTN:0x2:", fake.Events[0]);
        Assert.StartsWith("BTN:0x4:", fake.Events[1]);

        fake.Events.Clear();
        Assert.True(svc.HandleMouseButton(RemotePcMouseButton.Left, RemotePcMouseAction.DoubleClick, 0.5, 0.5));
        Assert.Equal(4, fake.Events.Count);

        fake.Events.Clear();
        Assert.True(svc.HandleMouseButton(RemotePcMouseButton.Left, RemotePcMouseAction.Down, 0.5, 0.5));
        Assert.True(svc.IsLeftButtonDown);
        svc.ReleaseAll();
        Assert.False(svc.IsLeftButtonDown);
        Assert.Contains(fake.Events, e => e.StartsWith("BTN:0x4:"));
    }

    [Fact]
    public void KeyboardShortcutsAndUnicodeText_ReleaseTransientAndHeldKeys()
    {
        var fake = new FakeInjector();
        using var svc = new RemotePcInputService(fake);

        // Ctrl+C (VK_C = 0x43)
        Assert.True(svc.HandleKeyEvent(RemotePcKeyAction.Press, 0x43, RemotePcModifierFlags.Ctrl));
        Assert.Equal(new[] { "VK:0x11:DOWN", "VK:0x43:DOWN", "VK:0x43:UP", "VK:0x11:UP" }, fake.Events);

        // Held key released on ReleaseAll
        fake.Events.Clear();
        Assert.True(svc.HandleKeyEvent(RemotePcKeyAction.Down, 0x11, RemotePcModifierFlags.None));
        Assert.Equal(1, svc.HeldKeyCount);
        svc.ReleaseAll();
        Assert.Equal(0, svc.HeldKeyCount);
        Assert.Contains("VK:0x11:UP", fake.Events);

        // Unicode text
        fake.Events.Clear();
        Assert.True(svc.HandleTextInput("Hi"));
        Assert.Equal(new[] { "UNI:H:DOWN", "UNI:H:UP", "UNI:i:DOWN", "UNI:i:UP" }, fake.Events);
    }

    [Fact]
    public void InvalidInputs_AreRejectedSafely()
    {
        var fake = new FakeInjector();
        using var svc = new RemotePcInputService(fake);

        Assert.False(svc.HandleMouseMove(double.NaN, 0.5));
        Assert.False(svc.HandleMouseMove(2.0, 0.5));
        Assert.False(svc.HandleKeyEvent(RemotePcKeyAction.Press, 0, RemotePcModifierFlags.None));
        Assert.False(svc.HandleTextInput(new string('a', 600)));
        Assert.Empty(fake.Events);
    }

    [Fact]
    public void RelativeTrackpadMoveAndClick_DoNotUseAbsoluteCoordinates()
    {
        var fake = new FakeInjector();
        using var svc = new RemotePcInputService(fake);

        Assert.True(svc.HandleMouseMoveRelative(15, -20));
        Assert.True(svc.HandleMouseButtonAtCurrentPosition(RemotePcMouseButton.Right, RemotePcMouseAction.Click));

        Assert.Equal(new[]
        {
            "RELMOVE:15,-20",
            "BTN:0x8:0,0:move=False",
            "BTN:0x10:0,0:move=False"
        }, fake.Events);
    }
}
