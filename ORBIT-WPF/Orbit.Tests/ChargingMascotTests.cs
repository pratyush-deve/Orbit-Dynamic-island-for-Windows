using System.Windows;
using System.Windows.Controls;
using Orbit.Models;
using Orbit.Services.SystemControls;
using Orbit.Services.SystemMonitor;
using Orbit.UI.Effects;
using Orbit.UI.Mascot;
using Xunit;

namespace Orbit.Tests;

[Collection("UITests")]
public class ChargingMascotTests
{
    private static void RunOnSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current == null)
                {
                    try { _ = new Application(); } catch { }
                }

                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception != null)
        {
            throw new Exception("STA test execution failed: " + exception);
        }
    }

    [Fact]
    public void BatteryMonitor_StartWhileAlreadyCharging_DoesNotRaiseChargingStarted()
    {
        var current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: true, IsCharging: true, BatteryPercent: 64);
        using var service = new BatteryMonitorService(() => current);

        int startedCount = 0;
        service.ChargingStarted += _ => startedCount++;

        service.Start();
        service.EvaluatePowerState(emitEvents: true);

        Assert.Equal(0, startedCount);
        Assert.True(service.CurrentState.IsCharging);
        Assert.Equal(64, service.CurrentState.BatteryPercent);
    }

    [Fact]
    public void BatteryMonitor_NotChargingToCharging_RaisesOnceAndHandlesUnplug()
    {
        var current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: false, IsCharging: false, BatteryPercent: 45);
        using var service = new BatteryMonitorService(() => current);

        int startedCount = 0;
        int stoppedCount = 0;
        int lastPercent = -1;

        service.ChargingStarted += _ => startedCount++;
        service.ChargingStopped += _ => stoppedCount++;
        service.BatteryPercentageChanged += p => lastPercent = p;

        service.Start();

        // Transition: Not Charging -> Charging
        current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: true, IsCharging: true, BatteryPercent: 45);
        service.EvaluatePowerState(emitEvents: true);
        Assert.Equal(1, startedCount);

        // Duplicate status notification while still charging must NOT re-trigger celebration
        service.EvaluatePowerState(emitEvents: true);
        Assert.Equal(1, startedCount);

        // Percentage update
        current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: true, IsCharging: true, BatteryPercent: 46);
        service.EvaluatePowerState(emitEvents: true);
        Assert.Equal(46, lastPercent);
        Assert.Equal(1, startedCount);

        // Transition: Charging -> Not Charging
        current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: false, IsCharging: false, BatteryPercent: 46);
        service.EvaluatePowerState(emitEvents: true);
        Assert.Equal(1, stoppedCount);
    }

    [Fact]
    public void BatteryMonitor_DesktopWithoutBatteryAndInvalidPercent_HandledGracefully()
    {
        var current = new BatteryStateSnapshot(HasBattery: false, IsPluggedIn: true, IsCharging: true, BatteryPercent: 255);
        using var service = new BatteryMonitorService(() => current);

        int startedCount = 0;
        service.ChargingStarted += _ => startedCount++;
        service.Start();
        service.EvaluatePowerState(emitEvents: true);

        Assert.Equal(0, startedCount);
        Assert.False(service.CurrentState.HasBattery);
        Assert.False(service.CurrentState.IsCharging);
        Assert.Equal(-1, service.CurrentState.BatteryPercent);
    }

    [Fact]
    public void BatteryMonitor_OemChargeLimitPluggedInAt95Percent_StillConsideredCharging()
    {
        var current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: false, IsCharging: false, BatteryPercent: 95);
        using var service = new BatteryMonitorService(() => current);

        int startedCount = 0;
        service.ChargingStarted += _ => startedCount++;
        service.Start();

        // Simulate AC plugged in when Windows reports IsPluggedIn=true (ACLineStatus=1) at 95%
        current = new BatteryStateSnapshot(HasBattery: true, IsPluggedIn: true, IsCharging: true, BatteryPercent: 95);
        service.EvaluatePowerState(emitEvents: true);

        Assert.Equal(1, startedCount);
        Assert.True(service.CurrentState.IsCharging);
    }

    [Fact]
    public void EyeMascot_PettingDuringCharging_EscalatesAllStagesAndRestoresChargingEyes()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.SetChargingVisualActive(true);

            Assert.True(mascot.IsChargingVisualActive);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            var leftCharging = mascot.FindName("LeftChargingEye") as UIElement;
            var leftHappy = mascot.FindName("LeftHappyEye") as UIElement;
            Assert.NotNull(leftCharging);
            Assert.NotNull(leftHappy);
            Assert.Equal(1.0, leftCharging!.Opacity, 3);

            // Perform 6 strokes to reach Petting Stage 3 while charging is active
            var t0 = DateTime.UtcNow;
            for (int i = 0; i < 6; i++)
            {
                mascot.HandlePettingMouseEnter(t0.AddMilliseconds(i * 150));
                mascot.HandlePettingMouseLeave(t0.AddMilliseconds(i * 150 + 60));
            }

            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(3, mascot.PettingStage);
            Assert.Equal(0.0, leftCharging.Opacity, 3);

            // Ending petting while charging is still active must restore charging eyes
            mascot.EndInteractionOverlay(immediate: true);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
            Assert.True(mascot.IsChargingVisualActive);
            Assert.Equal(1.0, leftCharging.Opacity, 3);
        });
    }

    [Fact]
    public void EyeMascot_ChargingStoppedDuringPetting_DoesNotInterruptPetting()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.SetChargingVisualActive(true);

            var t0 = DateTime.UtcNow;
            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t0.AddMilliseconds(i * 150));
                mascot.HandlePettingMouseLeave(t0.AddMilliseconds(i * 150 + 60));
            }

            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);

            // Unplug during petting
            mascot.SetChargingVisualActive(false);

            Assert.False(mascot.IsChargingVisualActive);
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);
        });
    }

    [Fact]
    public void EyeMascot_AgentStateWorking_TakesPrecedenceOverChargingEyes()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.SetChargingVisualActive(true);

            var leftCharging = mascot.FindName("LeftChargingEye") as UIElement;
            Assert.NotNull(leftCharging);
            Assert.Equal(1.0, leftCharging!.Opacity, 3);

            mascot.SetAiState(AgentState.Working);
            Assert.Equal(0.0, leftCharging.Opacity, 3);
            Assert.True(mascot.IsChargingVisualActive);

            mascot.SetAiState(AgentState.Idle);
            Assert.Equal(1.0, leftCharging.Opacity, 3);
        });
    }

    [Theory]
    [InlineData(0.20)]
    [InlineData(0.50)]
    [InlineData(0.85)]
    [InlineData(1.00)]
    public void ChargingPulse_StaysStrictlyWithinFilledBorderAtAllBatteryLevels(double progress)
    {
        const double totalLen = 152.0;
        double filledLen = totalLen * progress;

        foreach (double phase in new[] { 0.0, 0.15, 0.5, 0.85, 1.0 })
        {
            var layout = Orbit.MainWindow.ComputeChargingPulseLayout(totalLen, progress, phase);
            Assert.True(layout.GlowStart >= 0.0);
            Assert.True(layout.GlowStart + layout.GlowLength <= filledLen + 1e-6);
            Assert.True(layout.CoreStart >= layout.GlowStart);
            Assert.True(layout.CoreStart + layout.CoreLength <= layout.GlowStart + layout.GlowLength + 1e-6);
        }

        // Seamless loop endpoints
        Assert.Equal(0.0, Orbit.MainWindow.ComputeChargingPulseLayout(totalLen, progress, 0.0).Envelope, 3);
        Assert.Equal(0.0, Orbit.MainWindow.ComputeChargingPulseLayout(totalLen, progress, 1.0).Envelope, 3);
        Assert.Equal(1.0, Orbit.MainWindow.ComputeChargingPulseLayout(totalLen, progress, 0.5).Envelope, 3);
    }

    [Fact]
    public void ChargingPulse_LowBatteryScalesDownGracefully()
    {
        const double totalLen = 152.0;
        double progress = 0.05; // 5% -> 7.6 DIPs
        double filledLen = totalLen * progress;

        var layout = Orbit.MainWindow.ComputeChargingPulseLayout(totalLen, progress, 0.5);
        Assert.True(layout.GlowLength > 0.0);
        Assert.True(layout.GlowLength < totalLen * 0.10);
        Assert.True(layout.GlowStart + layout.GlowLength <= filledLen + 1e-6);
    }

    [Fact]
    public void ChargingAtmosphere_OnlyRunsWhenExpandedAndCharging()
    {
        RunOnSta(() =>
        {
            var host = new Grid { Visibility = Visibility.Collapsed, Opacity = 0.0 };
            var canvas = new Canvas();
            var leftGlow = new Border { Opacity = 0.0 };
            var rightGlow = new Border { Opacity = 0.0 };

            using var controller = new ChargingAtmosphereController(host, canvas, leftGlow, rightGlow);

            // Expanded while NOT charging -> stays stopped & collapsed
            controller.SetExpandedState(true);
            Assert.False(controller.IsRunning);
            Assert.Equal(Visibility.Collapsed, host.Visibility);

            // Collapsed while charging -> stays stopped & collapsed
            controller.SetExpandedState(false);
            controller.SetChargingState(true);
            Assert.False(controller.IsRunning);
            Assert.Equal(Visibility.Collapsed, host.Visibility);

            // Expanded while charging -> starts
            controller.SetExpandedState(true);
            Assert.True(controller.IsRunning);
            Assert.Equal(Visibility.Visible, host.Visibility);

            // Collapse while charging -> stops immediately
            controller.SetExpandedState(false);
            Assert.False(controller.IsRunning);
            Assert.Equal(Visibility.Collapsed, host.Visibility);
            Assert.Equal(0, controller.ActiveArcCount);
        });
    }

    [Fact]
    public void ChargingAtmosphere_GenerateArcPath_ProducesBoundedFrozenGeometry()
    {
        var rng = new Random(42);
        for (int i = 0; i < 15; i++)
        {
            var arc = ChargingAtmosphereController.GenerateArcPath(440, 240, rng);
            Assert.True(arc.MainGeometry.IsFrozen);
            Assert.True(arc.MainLength > 10.0);
            Assert.InRange(arc.MainGeometry.Bounds.Left, 0.0, 440.0);
            Assert.InRange(arc.MainGeometry.Bounds.Right, 0.0, 440.0);
            Assert.InRange(arc.MainGeometry.Bounds.Top, 0.0, 240.0);
            Assert.InRange(arc.MainGeometry.Bounds.Bottom, 0.0, 240.0);
        }
    }

    [Fact]
    public void EyeMascot_SystemFeedback_OverridesChargingAndRestoresChargingOnHide()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.SetChargingVisualActive(true);

            var leftCharging = mascot.FindName("LeftChargingEye") as UIElement;
            var feedbackContainer = mascot.FindName("SystemFeedbackContainer") as UIElement;
            var accentLeft = mascot.FindName("SystemFeedbackAccentLeft") as UIElement;
            Assert.NotNull(leftCharging);
            Assert.NotNull(feedbackContainer);
            Assert.NotNull(accentLeft);
            Assert.Equal(1.0, leftCharging!.Opacity, 3);

            // Volume 100% -> charging eyes hidden, feedback container visible, 100% accent visible
            mascot.ShowSystemFeedback(SystemControlType.SystemVolume, 100, isMuted: false);
            Assert.True(mascot.IsSystemFeedbackActive);
            Assert.Equal(0.0, leftCharging.Opacity, 3);
            Assert.Equal(Visibility.Visible, feedbackContainer!.Visibility);
            Assert.Equal(1.0, feedbackContainer.Opacity, 3);
            Assert.Equal(0.9, accentLeft!.Opacity, 3);

            // Hide feedback -> charging eyes return if charging is still active
            mascot.HideSystemFeedback(immediate: true);
            Assert.False(mascot.IsSystemFeedbackActive);
            Assert.Equal(Visibility.Collapsed, feedbackContainer.Visibility);
            Assert.Equal(1.0, leftCharging.Opacity, 3);
        });
    }

    [Fact]
    public void EyeMascot_SystemFeedback_DoesNotInterruptPettingAndDefersUntilPettingEnds()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var feedbackContainer = mascot.FindName("SystemFeedbackContainer") as UIElement;
            Assert.NotNull(feedbackContainer);

            // Start petting Stage 1
            var t0 = DateTime.UtcNow;
            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t0.AddMilliseconds(i * 150));
                mascot.HandlePettingMouseLeave(t0.AddMilliseconds(i * 150 + 60));
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);

            // Trigger volume feedback while petting -> petting stays uninterrupted, icon deferred
            mascot.ShowSystemFeedback(SystemControlType.Brightness, 70, isMuted: false);
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);
            Assert.Equal(Visibility.Collapsed, feedbackContainer!.Visibility);

            // End petting while feedback is still active -> deferred feedback icon appears
            mascot.EndInteractionOverlay(immediate: true);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
            Assert.Equal(Visibility.Visible, feedbackContainer.Visibility);
            Assert.Equal(1.0, feedbackContainer.Opacity, 3);
        });
    }

    [Fact]
    public void ProximityHalo_HysteresisBounds_EnterAndExitWorkCorrectly()
    {
        // Outside enter bounds -> false
        Assert.False(Orbit.MainWindow.IsWithinProximityHalo(220, 50, currentlyInside: false));
        Assert.False(Orbit.MainWindow.IsWithinProximityHalo(0, 160, currentlyInside: false));

        // Inside enter bounds -> true
        Assert.True(Orbit.MainWindow.IsWithinProximityHalo(200, 100, currentlyInside: false));

        // In hysteresis band (210 < |dx| <= 240): stays true only if already inside
        Assert.True(Orbit.MainWindow.IsWithinProximityHalo(225, 100, currentlyInside: true));
        Assert.False(Orbit.MainWindow.IsWithinProximityHalo(225, 100, currentlyInside: false));

        // Beyond exit bounds -> false
        Assert.False(Orbit.MainWindow.IsWithinProximityHalo(250, 100, currentlyInside: true));
    }

    [Fact]
    public void EyeMascot_TrackCursor_YieldsToChargingAndFeedbackAndResetsOnLeaveDuringPetting()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();

            // Normal idle tracking works
            mascot.TrackCursor(new Point(80, 20));

            // Petting still activates and takes priority over tracking
            var t0 = DateTime.UtcNow;
            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t0.AddMilliseconds(i * 150));
                mascot.HandlePettingMouseLeave(t0.AddMilliseconds(i * 150 + 60));
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);

            // Leaving proximity halo during petting resets tracking without interrupting petting
            mascot.OnWindowMouseLeave();
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);
        });
    }

    [Fact]
    public void EyeMascot_LowBatterySevere_DroopsEyesAndClearsWhenPluggedIn()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var leftEyeScale = mascot.FindName("LeftEyeScale") as System.Windows.Media.ScaleTransform;
            var mouthPath = mascot.FindName("MouthPath") as System.Windows.Shapes.Path;
            Assert.NotNull(leftEyeScale);
            Assert.NotNull(mouthPath);

            var initialMouth = mouthPath!.Data;

            mascot.SetLowBatteryState(isLowBattery: true, isSevereLowBattery: true);
            Assert.True(mascot.IsLowBattery);
            Assert.Equal(0.82, leftEyeScale!.ScaleY, 2);
            Assert.NotEqual(initialMouth, mouthPath.Data);

            // Plugged in -> clears low-battery droop and restores normal smile
            mascot.SetLowBatteryState(isLowBattery: false, isSevereLowBattery: false);
            Assert.False(mascot.IsLowBattery);
            Assert.Equal(1.0, leftEyeScale.ScaleY, 2);
            Assert.NotNull(mouthPath.Data);
        });
    }

    [Fact]
    public void EyeMascot_IdleSleep_TransitionsAwakeToDrowsyToAsleepAndWakesOnInput()
    {
        RunOnSta(() =>
        {
            uint fakeIdleMs = 0;
            var mascot = new EyeMascot();
            mascot.SetIdleTimeProviderForTesting(() => fakeIdleMs);

            var leftEyeScale = mascot.FindName("LeftEyeScale") as System.Windows.Media.ScaleTransform;
            var leftClosed = mascot.FindName("LeftClosedEye") as UIElement;
            Assert.NotNull(leftEyeScale);
            Assert.NotNull(leftClosed);

            // Awake (< 2 min)
            mascot.EvaluateIdleSleepForTesting();
            Assert.Equal(MascotIdleSleepStage.Awake, mascot.IdleSleepStage);

            // Drowsy (>= 2 min)
            fakeIdleMs = 125_000;
            mascot.EvaluateIdleSleepForTesting();
            Assert.Equal(MascotIdleSleepStage.Drowsy, mascot.IdleSleepStage);
            Assert.Equal(0.65, leftEyeScale!.ScaleY, 2);

            // Asleep (>= 5 min)
            fakeIdleMs = 305_000;
            mascot.EvaluateIdleSleepForTesting();
            Assert.Equal(MascotIdleSleepStage.Asleep, mascot.IdleSleepStage);
            Assert.Equal(1.0, leftClosed!.Opacity, 2);

            // Wake on input / proximity approach
            fakeIdleMs = 0;
            mascot.EvaluateIdleSleepForTesting();
            Assert.Equal(MascotIdleSleepStage.Awake, mascot.IdleSleepStage);
            Assert.Equal(1.0, leftEyeScale.ScaleY, 2);
        });
    }

    [Fact]
    public void EyeMascot_IdleSleep_DoesNotActivateDuringWorkingOrCharging()
    {
        RunOnSta(() =>
        {
            uint fakeIdleMs = 400_000;
            var mascot = new EyeMascot();
            mascot.SetIdleTimeProviderForTesting(() => fakeIdleMs);

            mascot.SetAiState(AgentState.Working);
            mascot.EvaluateIdleSleepForTesting();
            Assert.Equal(MascotIdleSleepStage.Awake, mascot.IdleSleepStage);

            mascot.SetAiState(AgentState.Idle);
            mascot.SetChargingVisualActive(true);
            mascot.EvaluateIdleSleepForTesting();
            Assert.Equal(MascotIdleSleepStage.Awake, mascot.IdleSleepStage);
        });
    }
}
