using System.Windows;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services;
using Orbit.UI.Mascot;
using Xunit;

namespace Orbit.Tests;

[Collection("UITests")]
public class EyeMascotInteractionTests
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

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void NormalHover_DoesNotActivatePetting()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t0 = DateTime.UtcNow;

            // Hover without leaving
            mascot.HandlePettingMouseEnter(t0);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
            Assert.Equal(0, mascot.PettingStage);

            // Single hover enter + leave (1 stroke < threshold 2)
            mascot.HandlePettingMouseLeave(t0.AddMilliseconds(300));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
            Assert.Equal(0, mascot.PettingStage);
        });
    }

    [Fact]
    public void RepeatedPetting_ActivatesAndEscalatesThroughAllStages()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t = DateTime.UtcNow;

            // 2 strokes -> Stage 1
            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                t = t.AddMilliseconds(80);
                mascot.HandlePettingMouseLeave(t);
                t = t.AddMilliseconds(80);
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.PettingStage);

            // 4 strokes -> Stage 2
            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                t = t.AddMilliseconds(80);
                mascot.HandlePettingMouseLeave(t);
                t = t.AddMilliseconds(80);
            }
            Assert.Equal(2, mascot.PettingStage);

            // 6 strokes -> Stage 3
            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                t = t.AddMilliseconds(80);
                mascot.HandlePettingMouseLeave(t);
                t = t.AddMilliseconds(80);
            }
            Assert.Equal(3, mascot.PettingStage);
        });
    }

    [Fact]
    public void PettingStops_CooldownReturnsToPreviousState()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.InteractionConfig.PettingCooldown = TimeSpan.FromMilliseconds(80);
            var t = DateTime.UtcNow;

            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                mascot.HandlePettingMouseLeave(t.AddMilliseconds(40));
                t = t.AddMilliseconds(80);
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);

            PumpDispatcher(TimeSpan.FromMilliseconds(160));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
            Assert.Equal(0, mascot.PettingStage);
        });
    }

    [Fact]
    public void RapidClicking_EscalatesIrritationAndCoolsDown()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.InteractionConfig.IrritationCooldown = TimeSpan.FromMilliseconds(80);
            var t = DateTime.UtcNow;

            mascot.HandleMascotClick(t);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            // 2 clicks -> Stage 1 (mild)
            mascot.HandleMascotClick(t.AddMilliseconds(50));
            Assert.Equal(MascotInteractionOverlay.Irritated, mascot.ActiveOverlay);
            Assert.Equal(1, mascot.IrritationStage);

            // 3-4 clicks -> Stage 2 (annoyed)
            mascot.HandleMascotClick(t.AddMilliseconds(100));
            Assert.Equal(2, mascot.IrritationStage);
            mascot.HandleMascotClick(t.AddMilliseconds(150));
            Assert.Equal(2, mascot.IrritationStage);

            // 5+ clicks -> Stage 3 (extremely irritated)
            mascot.HandleMascotClick(t.AddMilliseconds(200));
            Assert.Equal(3, mascot.IrritationStage);

            PumpDispatcher(TimeSpan.FromMilliseconds(160));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
            Assert.Equal(0, mascot.IrritationStage);
        });
    }

    [Fact]
    public void PettingFollowedByRapidClicking_IrritationTakesPriority()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t = DateTime.UtcNow;

            // Activate petting
            for (int i = 0; i < 3; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                mascot.HandlePettingMouseLeave(t.AddMilliseconds(30));
                t = t.AddMilliseconds(60);
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);

            // Rapid clicks override petting
            mascot.HandleMascotClick(t);
            mascot.HandleMascotClick(t.AddMilliseconds(40));
            Assert.Equal(MascotInteractionOverlay.Irritated, mascot.ActiveOverlay);
            Assert.Equal(0, mascot.PettingStage);

            // Further petting strokes are ignored while irritated
            mascot.HandlePettingMouseEnter(t.AddMilliseconds(80));
            mascot.HandlePettingMouseLeave(t.AddMilliseconds(110));
            Assert.Equal(MascotInteractionOverlay.Irritated, mascot.ActiveOverlay);
        });
    }

    [Fact]
    public void WorkingStateDuringPetting_ResumesWorkingAfterward()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t = DateTime.UtcNow;

            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                mascot.HandlePettingMouseLeave(t.AddMilliseconds(30));
                t = t.AddMilliseconds(60);
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);

            // Underlying state transitions to Working while petting is active
            mascot.SetAiState(AgentState.Working, "Building");
            Assert.Equal(AgentState.Working, mascot.UnderlyingState);
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);

            // End petting -> Working visuals resume
            mascot.EndInteractionOverlay(immediate: true);
            PumpDispatcher(TimeSpan.FromMilliseconds(280));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            var leftWorking = mascot.FindName("LeftWorkingEye") as FrameworkElement;
            Assert.NotNull(leftWorking);
            Assert.Equal(1.0, leftWorking.Opacity);
        });
    }

    [Fact]
    public void CompletedStateDuringIrritation_ResumesCompletedAfterward()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t = DateTime.UtcNow;

            mascot.HandleMascotClick(t);
            mascot.HandleMascotClick(t.AddMilliseconds(40));
            mascot.HandleMascotClick(t.AddMilliseconds(80));
            Assert.Equal(MascotInteractionOverlay.Irritated, mascot.ActiveOverlay);

            // Underlying state transitions to Completed while irritated
            mascot.SetAiState(AgentState.Completed, "Done");
            Assert.Equal(AgentState.Completed, mascot.UnderlyingState);
            Assert.Equal(MascotInteractionOverlay.Irritated, mascot.ActiveOverlay);

            // End irritation -> Completed smiling eyes resume
            mascot.EndInteractionOverlay(immediate: true);
            PumpDispatcher(TimeSpan.FromMilliseconds(280));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            var leftSmiling = mascot.FindName("LeftSmilingEye") as FrameworkElement;
            Assert.NotNull(leftSmiling);
            Assert.Equal(1.0, leftSmiling.Opacity);
        });
    }

    [Fact]
    public void SleepingState_DisablesInteractionsAndClearsOverlays()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t = DateTime.UtcNow;

            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t);
                mascot.HandlePettingMouseLeave(t.AddMilliseconds(30));
                t = t.AddMilliseconds(60);
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);

            // Enter Sleeping state
            mascot.GracefullyCloseEyes(TimeSpan.Zero);
            Assert.True(mascot.IsSleeping);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            // Interactions ignored while sleeping
            mascot.HandleMascotClick(t.AddMilliseconds(100));
            mascot.HandleMascotClick(t.AddMilliseconds(140));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            // Wake up
            mascot.RestoreNormalEyes(TimeSpan.Zero);
            Assert.False(mascot.IsSleeping);
        });
    }

    [Fact]
    public void DragAndDrop_AnticipationTrackingAndSuccessDrop_RestoresPreviousState()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            Assert.True(mascot.InteractionConfig.DragDropReactionDuration <= TimeSpan.FromSeconds(3));
            mascot.InteractionConfig.DragDropReactionDuration = TimeSpan.FromMilliseconds(80);

            mascot.HandleDragEnter(DragContentKind.File);
            Assert.Equal(MascotInteractionOverlay.DragAndDrop, mascot.ActiveOverlay);
            Assert.Equal(DragContentKind.File, mascot.ActiveDragKind);

            // Smooth tracking within bounds
            mascot.HandleDragOver(new Point(48, 18), isSupported: true);
            Assert.Equal(MascotInteractionOverlay.DragAndDrop, mascot.ActiveOverlay);

            // Successful drop
            mascot.HandleDrop(isSupported: true);
            Assert.Equal(MascotInteractionOverlay.DragAndDrop, mascot.ActiveOverlay);

            PumpDispatcher(TimeSpan.FromMilliseconds(160));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
        });
    }

    [Fact]
    public void DragAndDrop_InvalidDropAndCancel_DoNotTriggerSuccessAndRestoreState()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.InteractionConfig.DragCancelReactionDuration = TimeSpan.FromMilliseconds(80);

            // Invalid drop
            mascot.HandleDrop(isSupported: false);
            Assert.Equal(MascotInteractionOverlay.DragAndDrop, mascot.ActiveOverlay);
            Assert.Equal(DragContentKind.Unsupported, mascot.ActiveDragKind);

            var happyEye = mascot.FindName("LeftHappyEye") as FrameworkElement;
            Assert.NotNull(happyEye);
            Assert.Equal(0.0, happyEye.Opacity);

            PumpDispatcher(TimeSpan.FromMilliseconds(160));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            // Cancelled drag
            mascot.HandleDragEnter(DragContentKind.Url);
            mascot.HandleDragLeaveOrCancel();
            PumpDispatcher(TimeSpan.FromMilliseconds(160));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
        });
    }

    [Fact]
    public void ClipboardReactions_RespectsSettingDefaultAndCategoriesWithThrottling()
    {
        var defaults = new OrbitSettings();
        Assert.True(defaults.ClipboardReactionsEnabled);

        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            mascot.InteractionConfig.ClipboardReactionDuration = TimeSpan.FromMilliseconds(70);
            mascot.InteractionConfig.ClipboardReactionThrottle = TimeSpan.FromMilliseconds(500);
            var t = DateTime.UtcNow;

            Assert.True(mascot.HandleClipboardReaction(ClipboardContentCategory.LargeText, sequenceNumber: 10, utcNow: t));
            Assert.Equal(MascotInteractionOverlay.Clipboard, mascot.ActiveOverlay);
            Assert.Equal(ClipboardContentCategory.LargeText, mascot.ActiveClipboardCategory);

            // Duplicate sequence number suppressed
            Assert.False(mascot.HandleClipboardReaction(ClipboardContentCategory.Url, sequenceNumber: 10, utcNow: t.AddMilliseconds(100)));

            // Rapid notification within throttle window suppressed
            Assert.False(mascot.HandleClipboardReaction(ClipboardContentCategory.Image, sequenceNumber: 11, utcNow: t.AddMilliseconds(200)));

            PumpDispatcher(TimeSpan.FromMilliseconds(150));
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            // After throttle window passes, new category reacts
            Assert.True(mascot.HandleClipboardReaction(ClipboardContentCategory.Url, sequenceNumber: 12, utcNow: t.AddMilliseconds(600)));
            Assert.Equal(ClipboardContentCategory.Url, mascot.ActiveClipboardCategory);
        });
    }

    [Fact]
    public void ExpressionPriority_EnforcesCriticalAttentionIrritatedDragPettingClipboard()
    {
        RunOnSta(() =>
        {
            var mascot = new EyeMascot();
            var t = DateTime.UtcNow;

            // Clipboard (#5) overridden by Petting (#4)
            Assert.True(mascot.HandleClipboardReaction(ClipboardContentCategory.Image, sequenceNumber: 1, utcNow: t));
            Assert.Equal(MascotInteractionOverlay.Clipboard, mascot.ActiveOverlay);

            for (int i = 0; i < 2; i++)
            {
                mascot.HandlePettingMouseEnter(t.AddMilliseconds(i * 40));
                mascot.HandlePettingMouseLeave(t.AddMilliseconds(i * 40 + 20));
            }
            Assert.Equal(MascotInteractionOverlay.Petting, mascot.ActiveOverlay);

            // Petting (#4) overridden by DragAndDrop (#3)
            mascot.HandleDragEnter(DragContentKind.Text);
            Assert.Equal(MascotInteractionOverlay.DragAndDrop, mascot.ActiveOverlay);

            // DragAndDrop (#3) overridden by Irritated (#2)
            mascot.HandleMascotClick(t.AddMilliseconds(100));
            mascot.HandleMascotClick(t.AddMilliseconds(140));
            Assert.Equal(MascotInteractionOverlay.Irritated, mascot.ActiveOverlay);

            // Critical Attention (#1) overrides everything
            mascot.SetAiState(AgentState.Attention, "Alert");
            Assert.Equal(AgentState.Attention, mascot.UnderlyingState);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);

            // Lower priority overlays cannot override Attention
            mascot.HandleDragEnter(DragContentKind.File);
            Assert.Equal(MascotInteractionOverlay.None, mascot.ActiveOverlay);
        });
    }

    [Fact]
    public void DragContentDetection_ClassifiesSupportedAndUnsupportedFormats()
    {
        RunOnSta(() =>
        {
            var fileData = new DataObject(DataFormats.FileDrop, new[] { @"C:\test.txt" });
            Assert.Equal(DragContentKind.File, ClipboardMetadataDetector.DetectDragContentKind(fileData));

            var urlData = new DataObject(DataFormats.UnicodeText, "https://example.com/orbit");
            Assert.Equal(DragContentKind.Url, ClipboardMetadataDetector.DetectDragContentKind(urlData));

            var textData = new DataObject(DataFormats.UnicodeText, "hello orbit");
            Assert.Equal(DragContentKind.Text, ClipboardMetadataDetector.DetectDragContentKind(textData));

            var unsupportedData = new DataObject("CustomUnsupportedFormat", 123);
            Assert.Equal(DragContentKind.Unsupported, ClipboardMetadataDetector.DetectDragContentKind(unsupportedData));
        });
    }
}
