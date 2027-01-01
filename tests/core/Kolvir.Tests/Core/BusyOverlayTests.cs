using Kolvir;
using Kolvir.Backend.Headless;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The two halves of "the application is busy": the spinner that shows it and the layer that stops
/// the user from driving the window while it runs.
/// </summary>
/// <remarks>
/// The spinner is the second control after the marquee progress bar whose value is time, so the
/// timer is driven by hand (<see cref="TestApplicationBackend"/>) and the sweep's gaps come from a
/// clock the test owns (<see cref="TestClock"/>): nothing sleeps, and an assertion about the floor
/// is about the gap the test chose rather than about how long a sleep the runner produced.
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class BusyOverlayTests : HeadlessTestBase
{
    [TestMethod]
    public void ASpinnerInAWindowNobodyShowedRunsNoTimer()
    {
        var backend = new TestApplicationBackend();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(backend, spinner, 120f, 80f);

        // A harness paints a window it never showed; that is a frame, not the user seeing it.
        scene.Paint();

        Assert.IsFalse(backend.Timer.IsRunning, "nothing on screen has nothing to animate");
    }

    [TestMethod]
    public void ShowingTheWindowStartsTheSweepAndClearingBusyStopsIt()
    {
        var backend = new TestApplicationBackend();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(backend, spinner, 120f, 80f);

        scene.RunWhileShown(() =>
        {
            Assert.IsTrue(backend.Timer.IsRunning, "a spinner on screen should be going round");

            spinner.IsBusy = false;
            Assert.IsFalse(backend.Timer.IsRunning, "nothing is busy, so nothing has to animate");

            spinner.IsBusy = true;
            Assert.IsTrue(backend.Timer.IsRunning, "and it starts again when the work does");

            spinner.Visible = false;
            Assert.IsFalse(backend.Timer.IsRunning, "a hidden spinner has nothing to draw");
        });
    }

    [TestMethod]
    public void HidingAContainerStopsTheSpinnerInsideIt()
    {
        var backend = new TestApplicationBackend();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
        };
        panel.Controls.Add(spinner);

        using var scene = HeadlessScene.Create(backend, panel, 120f, 80f);

        scene.RunWhileShown(() =>
        {
            Assert.IsTrue(backend.Timer.IsRunning);

            panel.Visible = false;
            Assert.IsFalse(backend.Timer.IsRunning, "an invisible container hides the spinner");

            panel.Visible = true;
            Assert.IsTrue(backend.Timer.IsRunning, "and it sweeps again once the container is back");
        });
    }

    [TestMethod]
    public void TheSpinnerTakesNoInput()
    {
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(spinner, 120f, 80f);

        scene.Click(spinner);

        Assert.IsFalse(spinner.Focusable);
        Assert.IsFalse(spinner.TabStop);
        Assert.IsNull(scene.Host.FocusedControl, "a readout does not take the focus");
    }

    [TestMethod]
    public void AnAutoSizedSpinnerIsItsMinimumSize()
    {
        using var spinner = new BusyIndicator();

        Assert.AreEqual(new SKSize(16f, 16f), spinner.Measure(new SKSize(400f, 400f)));
        Assert.AreEqual(new SKSize(32f, 32f), spinner.Size, "and is created at the size it is usually drawn");
    }

    [TestMethod]
    public void TheOverlayTakesThePressMeantForTheControlUnderIt()
    {
        // Two Fill children of the same panel cover the same area, which is how a layer sits over
        // the page. A layer added beside a child docked to an edge would only get what is left.
        var content = Muted();
        var button = new Button("Save") { Dock = DockStyle.Top, AutoSize = true };
        content.Controls.Add(button);

        var root = Muted();
        root.Controls.Add(content);

        int clicks = 0;
        button.AddClickHandler((_, _) => clicks++);

        using var scene = HeadlessScene.Create(root, 300f, 200f);

        var overlay = new Overlay();
        root.Controls.Add(overlay);

        scene.Click(button);
        Assert.AreEqual(0, clicks, "the layer is above the button and takes the press");

        overlay.Visible = false;
        scene.Click(button);
        Assert.AreEqual(1, clicks, "and hiding it gives the button back");
    }

    [TestMethod]
    public void TheOverlaySwallowsTheKeyboardAndGivesItBack()
    {
        var root = Muted();
        var box = new TextBox { Dock = DockStyle.Top, Text = string.Empty };
        root.Controls.Add(box);

        using var scene = HeadlessScene.Create(root, 300f, 200f);

        box.Focus();

        scene.RunWhileShown(() =>
        {
            scene.Type("ab");
            Assert.AreEqual("ab", box.Text, "the field works before the overlay arrives");

            var overlay = new Overlay { Dock = DockStyle.Fill };
            root.Controls.Add(overlay);

            scene.Type("cd");
            scene.Key(Key.Backspace);

            Assert.AreEqual("ab", box.Text, "nothing typed reaches the field while the layer is up");
            Assert.IsTrue(
                scene.Host.ProcessKeyDown(Key.Tab),
                "nor does Tab move the focus out from under it");

            overlay.Visible = false;
            scene.Type("ef");

            Assert.AreEqual("abef", box.Text, "and hiding the layer gives the keyboard back");
        });
    }

    [TestMethod]
    public void ACentredChildSitsInTheMiddleOfTheLayer()
    {
        var overlay = new Overlay();
        var spinner = new BusyIndicator();
        overlay.Controls.Add(spinner);

        using var scene = HeadlessScene.Create(overlay, 300f, 200f);

        Assert.AreEqual(32f, (float)spinner.Width);
        Assert.AreEqual(150f, spinner.Left + (spinner.Width / 2f), "centred across the layer");
        Assert.AreEqual(100f, spinner.Top + (spinner.Height / 2f), "and down it");
    }

    [TestMethod]
    public void ADockedChildKeepsItsEdge()
    {
        var overlay = new Overlay { Dock = DockStyle.Fill };
        var message = new Label("Working") { Dock = DockStyle.Top, AutoSize = false, Height = 24f };
        var spinner = new BusyIndicator();

        overlay.Controls.Add(message);
        overlay.Controls.Add(spinner);

        using var scene = HeadlessScene.Create(overlay, 300f, 200f);

        Assert.AreEqual(0f, (float)message.Top, "a docked child stays at its edge");
        Assert.AreEqual(300f, (float)message.Width);
        Assert.AreEqual(
            24f + ((200f - 24f) / 2f),
            spinner.Top + (spinner.Height / 2f),
            "and the free child is centred in what the docked one left");
    }

    [TestMethod]
    public void TheDimmingCoversWhatIsUnderItWithoutHidingIt()
    {
        var root = Muted();
        root.BackColor = new SKColor(0xC0, 0x20, 0x20);

        using var scene = HeadlessScene.Create(root, 200f, 120f);

        var overlay = new Overlay { Dock = DockStyle.Fill, Dim = 0f };
        root.Controls.Add(overlay);

        Assert.AreEqual(new SKColor(0xC0, 0x20, 0x20), scene.PixelAt(20, 20), "no dimming shows the surface");

        overlay.Dim = 1f;
        Assert.AreEqual(Theme.Background, scene.PixelAt(20, 20), "full dimming is the window colour");

        overlay.Dim = 0.5f;
        var half = scene.PixelAt(20, 20);

        Assert.AreNotEqual(new SKColor(0xC0, 0x20, 0x20), half, "and half is neither extreme");
        Assert.AreNotEqual(Theme.Background, half);
    }

    [TestMethod]
    public void TheRingIsACircleInAControlThatIsNotSquare()
    {
        // The shorter side is the diameter and the spare room is split evenly, so the box the ring
        // is drawn in is square and sits in the middle of the control whichever way it is stretched.
        foreach (var (width, height) in new[] { (200f, 80f), (80f, 200f), (120f, 120f) })
        {
            var bounds = new SKRect(0f, 0f, width, height);
            var ring = BusyIndicator.RingBounds(bounds, 3f);

            Assert.AreEqual(ring.Width, ring.Height, 0.001f, $"{width}x{height}: the ring's box is square");
            Assert.AreEqual(MathF.Min(width, height) - 3f, ring.Width, 0.001f,
                $"{width}x{height}: and its diameter is the shorter side less the stroke");
            Assert.AreEqual(bounds.MidX, ring.MidX, 0.001f, $"{width}x{height}: the circle is centred across");
            Assert.AreEqual(bounds.MidY, ring.MidY, 0.001f, $"{width}x{height}: and down");
        }
    }

    [TestMethod]
    public void TheRingIsCentredInTheRoomTheControlIsGivenRatherThanAtItsOrigin()
    {
        var bounds = new SKRect(10f, 40f, 210f, 120f);
        var ring = BusyIndicator.RingBounds(bounds, 4f);

        Assert.AreEqual(bounds.MidX, ring.MidX, 0.001f);
        Assert.AreEqual(bounds.MidY, ring.MidY, 0.001f);
        Assert.AreEqual(80f - 4f, ring.Width, 0.001f, "the height is the shorter side, wherever the control sits");
    }

    [TestMethod]
    public void AWideSpinnerPaintsItsRingInsideASquareInTheMiddle()
    {
        var root = Muted();
        root.BackColor = new SKColor(0x20, 0x20, 0x20);

        var spinner = new BusyIndicator { Dock = DockStyle.Fill, Thickness = 6f };
        root.Controls.Add(spinner);

        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var background = new SKColor(0x20, 0x20, 0x20);
        using var bitmap = scene.Render();

        // The centre row of an 80-high control: an oval would reach within the stroke of x = 0 and
        // x = 200, a circle of diameter 80 sits between 60 and 140.
        int left = int.MaxValue, right = int.MinValue;
        for (int x = 0; x < bitmap.Width; x++)
        {
            if (bitmap.GetPixel(x, bitmap.Height / 2) != background)
            {
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }

        Assert.IsTrue(left < int.MaxValue, "the ring should have been painted");
        Assert.IsTrue(left >= 55, $"the ring starts at {left}, well inside the left edge");
        Assert.IsTrue(right <= 145, $"and ends at {right}, well inside the right edge");
        Assert.AreEqual(200, left + right, 6, "which puts its middle in the control's middle");
    }

    [TestMethod]
    public void ASpinnerWithAFrameClockTakesFramesAndRunsNoTimer()
    {
        var windows = new FrameWindows();
        var backend = new TestApplicationBackend();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(backend, Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();

            Assert.AreEqual(1, frames.Registrations, "the on-screen spinner took one frame request");
            Assert.IsTrue(spinner.HasFrameRequest);
            Assert.IsFalse(spinner.HasRunningTimer, "and no fallback timer is running beside it");
            Assert.IsFalse(backend.Timer.IsRunning);
        });
    }

    [TestMethod]
    public void FramesAdvanceTheSpinnerAndAPaintBetweenThemDoesNot()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill, Clock = clock };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The first paint registers, so this is also the registration-from-inside-a-paint case.
            scene.Paint();
            scene.Paint();
            Assert.IsFalse(scene.Host.IsUpdatePending, "a spinner that has not been advanced asks for nothing");

            for (var i = 0; i < 3; i++)
            {
                // One display's time, so each frame is a real gap rather than an instant.
                clock.Advance(TimeSpan.FromMilliseconds(16));
                frames.Dispatch();

                Assert.IsTrue(scene.Host.IsUpdatePending, $"frame {i + 1} turned the ring and asked for a repaint");

                scene.Paint();
                Assert.IsFalse(scene.Host.IsUpdatePending, "and the paint that followed it consumed the request");
            }

            Assert.AreEqual(1, frames.Registrations, "three frames and their paints did not register a second request");
        });
    }

    [TestMethod]
    public void AForcedTickTurnsTheSpinnerByTheTimeThatPassedAndTheNextAddsToIt()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill, Clock = clock };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-forced-tick"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The spinner takes its frame request from the paint, and the fake never fires on its
            // own: the facility is attached and silent, which is what a window whose clock has
            // paused looks like from here.
            scene.Paint();
            scene.Paint();

            Assert.AreEqual(1, frames.Registrations, "the on-screen spinner took one frame request");
            Assert.AreEqual(0f, spinner.SweepPhase, 0f);

            clock.Advance(TimeSpan.FromMilliseconds(500));
            frames.ForceTick();

            Assert.AreEqual(0.45f, spinner.SweepPhase, 1e-4f, "half a second of a turn that takes 1.11 s");

            scene.Paint();

            clock.Advance(TimeSpan.FromMilliseconds(300));
            frames.ForceTick();

            Assert.AreEqual(
                0.72f,
                spinner.SweepPhase,
                1e-4f,
                "the second tick adds 0.27 to what was there rather than replacing it");

            scene.Paint();
            Assert.AreEqual(1, frames.Registrations, "and neither forced tick disturbed the frame request");
        });
    }

    [TestMethod]
    public void AFrameSpeedIsAFloorOnHowOftenTheSpinnerAdvances()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var spinner = new BusyIndicator
        {
            Dock = DockStyle.Fill,
            AnimationSpeed = TimeSpan.FromMilliseconds(120),
            Clock = clock,
        };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The clock is stamped when the spinner starts, and every gap below is the test's: this
            // asserts the floor exactly instead of hoping a sleep landed under it.
            scene.Paint();
            scene.Paint();

            clock.Advance(TimeSpan.FromMilliseconds(130));
            frames.Dispatch();
            Assert.IsTrue(scene.Host.IsUpdatePending, "a frame past the floor advances and moves the clock's stamp");
            scene.Paint();

            clock.Advance(TimeSpan.FromMilliseconds(20));
            frames.Dispatch();
            Assert.IsFalse(scene.Host.IsUpdatePending, "20 ms is below the 120 ms floor");

            clock.Advance(TimeSpan.FromMilliseconds(120));
            frames.Dispatch();
            Assert.IsTrue(
                scene.Host.IsUpdatePending,
                "and the held frame's time was not lost: 140 ms has passed since the last advance");

            scene.Paint();
        });
    }

    [TestMethod]
    public void TheSpinnerNeverHoldsAFrameRequestAndATimerAtOnce()
    {
        var windows = new FrameWindows();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            AssertOnlyFrames(spinner);

            spinner.Visible = false;
            AssertNoClock(spinner);
            spinner.Visible = true;
            AssertOnlyFrames(spinner);

            spinner.IsBusy = false;
            AssertNoClock(spinner);
            spinner.IsBusy = true;
            AssertOnlyFrames(spinner);

            spinner.Enabled = false;
            AssertNoClock(spinner);
            spinner.Enabled = true;
            AssertOnlyFrames(spinner);

            Assert.AreEqual(1, frames.Registrations);
        });
    }

    [TestMethod]
    public void ClearingBusyReleasesTheFrameRequestAndSettingItAsksForAnother()
    {
        var windows = new FrameWindows();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.AreEqual(1, frames.Registrations);

            spinner.IsBusy = false;
            Assert.AreEqual(0, frames.Registrations, "an idle spinner holds no frame request");
            Assert.IsFalse(spinner.HasFrameRequest);

            spinner.IsBusy = true;
            Assert.AreEqual(1, frames.Registrations, "and going back to work asks again");

            scene.Paint();
            scene.Paint();
            Assert.AreEqual(1, frames.Registrations, "the paints in between did not register a third request");
        });
    }

    [TestMethod]
    public void ASpinnerMovedToAnotherWindowsClockTakesThatWindowsFrames()
    {
        var windows = new FrameWindows();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var first = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.AreEqual(1, first.Registrations);

            var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
            var second = new Window("frames", root) { ClientSize = new SKSize(120f, 80f) };
            var secondFrames = windows.Provide(second);
            second.Show();

            root.Controls.Add(spinner);
            PaintWindow(second);

            Assert.AreEqual(0, first.Registrations, "the old window's manager was not left holding a token");
            Assert.AreEqual(1, secondFrames.Registrations, "and the spinner took the new window's frames");
            Assert.IsTrue(spinner.HasFrameRequest);
            Assert.IsFalse(spinner.HasRunningTimer);
        });
    }

    [TestMethod]
    public void DisposingTheSpinnerReleasesTheFrameRequest()
    {
        var windows = new FrameWindows();
        var spinner = new BusyIndicator { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(spinner), 120f, 80f, options: windows.Options("busy-indicator-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.AreEqual(1, frames.Registrations);

            spinner.Dispose();

            Assert.AreEqual(0, frames.Registrations, "the token went with the control");
            Assert.IsFalse(spinner.HasFrameRequest);
            Assert.IsFalse(spinner.HasRunningTimer);

            frames.Dispatch();
        });
    }

    private static void AssertOnlyFrames(BusyIndicator spinner)
    {
        Assert.IsTrue(spinner.HasFrameRequest, "the spinner is on the window's frame clock");
        Assert.IsFalse(spinner.HasRunningTimer, "and the fallback timer is not also running");
    }

    private static void AssertNoClock(BusyIndicator spinner)
    {
        Assert.IsFalse(spinner.HasFrameRequest, "the spinner holds no frame request");
        Assert.IsFalse(spinner.HasRunningTimer, "and no timer");
    }

    private static Panel Hosting(Control control)
    {
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(control);
        return root;
    }

    /// <summary>Paints a window that the scene did not build, the way its own backend would.</summary>
    private static void PaintWindow(Window window)
    {
        var backend = (Kolvir.Backend.Headless.HeadlessWindowBackend)window.Backend;
        using var bitmap = new SKBitmap(120, 80);
        using var canvas = new SKCanvas(bitmap);
        backend.RenderTo(canvas);
    }

    private static Panel Muted() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
    };
}
