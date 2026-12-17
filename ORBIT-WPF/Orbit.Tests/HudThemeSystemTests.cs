using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Orbit.Core;
using Orbit.Integrations.Desktop;
using Orbit.Models;
using Orbit.Platform.Windows;
using Orbit.Services;
using Orbit.Services.SystemControls;
using Orbit.UI.Panels;
using Xunit;

namespace Orbit.Tests;

[Collection("SystemControlsUI")]
public class HudThemeSystemTests
{
    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                try
                {
                    if (Application.Current == null)
                    {
                        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    }
                }
                catch (InvalidOperationException)
                {
                    // Application already exists in AppDomain from another test
                }
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
        {
            throw new Exception($"STA test execution failed: {captured.Message}", captured);
        }
    }

    [Theory]
    [InlineData(null, HudTheme.OldHud)]
    [InlineData("", HudTheme.OldHud)]
    [InlineData("invalid", HudTheme.OldHud)]
    [InlineData("OldHud", HudTheme.OldHud)]
    [InlineData("oldhud", HudTheme.OldHud)]
    [InlineData("NewHud", HudTheme.NewHud)]
    [InlineData("newhud", HudTheme.NewHud)]
    public void ParseOrDefault_HandlesValidAndInvalidValues(string? raw, HudTheme expected)
    {
        Assert.Equal(expected, HudThemeExtensions.ParseOrDefault(raw));
    }

    [Fact]
    public void OrbitSettings_Clone_PreservesHudTheme()
    {
        var original = new OrbitSettings { HudTheme = HudThemeExtensions.NewHudKey };
        var clone = original.Clone();
        Assert.Equal(HudThemeExtensions.NewHudKey, clone.HudTheme);
    }

    [Fact]
    public void SettingsService_UpdateHudTheme_PersistsAndNotifies()
    {
        var monitorService = new FakeMonitorService();
        var settingsService = new SettingsService(monitorService);
        var originalTheme = settingsService.CurrentHudTheme;

        try
        {
            settingsService.UpdateHudTheme(HudTheme.OldHud);

            HudTheme? notified = null;
            settingsService.HudThemeChanged += t => notified = t;

            settingsService.UpdateHudTheme(HudTheme.NewHud);
            Assert.Equal(HudTheme.NewHud, settingsService.CurrentHudTheme);
            Assert.Equal(HudTheme.NewHud, notified);

            // Reload from disk in a fresh SettingsService instance
            var reloaded = new SettingsService(monitorService);
            Assert.Equal(HudTheme.NewHud, reloaded.CurrentHudTheme);

            // Switch back to OldHud
            settingsService.UpdateHudTheme(HudTheme.OldHud);
            Assert.Equal(HudTheme.OldHud, settingsService.CurrentHudTheme);
        }
        finally
        {
            settingsService.UpdateHudTheme(originalTheme);
        }
    }

    [Fact]
    public void ExpandedIsland_ThemeSwitch_SwapsHomeSurfaceAndDimensions()
    {
        RunOnSta(() =>
        {
            var monitorService = new FakeMonitorService();
            var settingsService = new SettingsService(monitorService);
            var originalTheme = settingsService.CurrentHudTheme;

            try
            {
                settingsService.UpdateHudTheme(HudTheme.OldHud);

                var island = new ExpandedIsland();
                island.Initialize(
                    new FakeWindowManager(),
                    settingsService: settingsService);

                Assert.Equal(HudTheme.OldHud, island.CurrentHudTheme);
                Assert.Equal(480.0, island.CurrentHomeExpandedWidth);
                Assert.Equal(168.0, island.CurrentHomeExpandedHeight);

                // Switch to NewHud live
                settingsService.UpdateHudTheme(HudTheme.NewHud);
                Assert.Equal(HudTheme.NewHud, island.CurrentHudTheme);
                Assert.Equal(NewHudHomeView.DefaultExpandedWidth, island.CurrentHomeExpandedWidth);
                Assert.Equal(NewHudHomeView.DefaultExpandedHeight, island.CurrentHomeExpandedHeight);

                // Navigate to ORBIT Settings from Controls
                island.NavigateToOrbitSettings();
                Assert.True(island.IsInOrbitSettingsView);

                island.ResetToHomeView(notifyModeChange: false);
                Assert.False(island.IsInOrbitSettingsView);
                Assert.True(island.IsOnHomeView);
            }
            finally
            {
                settingsService.UpdateHudTheme(originalTheme);
            }
        });
    }

    private sealed class FakeMonitorService : IMonitorService
    {
        private static readonly MonitorInfo Primary = new()
        {
            DeviceName = @"\\.\DISPLAY1",
            Bounds = new MonitorBounds(0, 0, 1920, 1080),
            WorkArea = new MonitorBounds(0, 0, 1920, 1040),
            IsPrimary = true,
            DpiScaleX = 1.0,
            DpiScaleY = 1.0
        };

        public IReadOnlyList<MonitorInfo> GetAllMonitors() => new[] { Primary };
        public MonitorInfo GetPrimaryMonitor() => Primary;
        public (double X, double Y) GetTopCenterPosition(MonitorInfo monitor, double windowWidth, double topMargin = 14.0)
            => ((monitor.WorkArea.Width - windowWidth) / 2.0, topMargin);
        public (double X, double Y) ClampToWorkArea(double x, double y, double width, double height, MonitorInfo? preferredMonitor = null)
            => (x, y);
    }

    private sealed class FakeWindowManager : IWindowManager
    {
        public event Action? WindowsChanged { add { } remove { } }
        public void StartMonitoring() { }
        public void StopMonitoring() { }
        public Task<IReadOnlyList<WindowInfo>> GetOpenWindowsAsync() => Task.FromResult<IReadOnlyList<WindowInfo>>(Array.Empty<WindowInfo>());
        public Task<WindowInfo?> GetActiveWindowAsync() => Task.FromResult<WindowInfo?>(null);
        public Task<bool> ActivateWindowAsync(IntPtr hwnd) => Task.FromResult(true);
        public Task<bool> MinimizeWindowAsync(IntPtr hwnd) => Task.FromResult(true);
        public Task<bool> CloseWindowAsync(IntPtr hwnd) => Task.FromResult(true);
        public void Dispose() { }
    }
}
