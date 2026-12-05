using Kolvir;
using Kolvir.Backend.Headless;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The marquee bar's clock: frames from the window's display when the backend offers them, and its
/// own timer when it does not.
/// </summary>
/// <remarks>
/// <para>
/// These are the first tests this control has had, and the ones that matter are about which clock it
/// holds and what its floor means rather than about the arithmetic inside a frame - that arithmetic
/// is unchanged from the timer path, and the sweep's speed on a real display is still a hardware
/// observation (<c>FRAME-REQUESTS.md</c> section 10). The floor itself is asserted against a clock
/// the test owns (<see cref="TestClock"/>), so the gap a frame sees is the gap the test chose.
/// </para>
/// <para>
/// An advance is observed as <see cref="UiHost.IsUpdatePending"/>: the effect of an advance is an
/// <c>Invalidate</c>, and the host's own pending-update answer is the public form of "something asked
/// for a repaint". Counting <c>OnPaint</c> calls cannot answer it in a headless scene, because the
/// host paints its whole surface when nothing is dirty - so every unprompted paint would count.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class ProgressBarTests : HeadlessTestBase
{
    [TestMethod]
    public void AMarqueeTakesFramesFromTheWindowAndRunsNoTimer()
    {
        var windows = new FrameWindows();
        var backend = new TestApplicationBackend();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(backend, Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        // A harness paints a window it never showed; that is a frame, not the user seeing it.
        scene.Paint();
        Assert.AreEqual(0, frames.Registrations, "nothing on screen asks the display for nothing");

        scene.RunWhileShown(() =>
        {
            scene.Paint();

            Assert.AreEqual(1, frames.Registrations, "the on-screen bar took one frame request");
            Assert.IsTrue(bar.HasFrameRequest);
            Assert.IsFalse(bar.HasRunningTimer, "and no fallback timer is running beside it");
            Assert.IsFalse(backend.Timer.IsRunning);
        });
    }

    [TestMethod]
    public void AFramesAdvanceInvalidatesTheBarOnceAndThePaintBetweenThemDoesNot()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, Clock = clock };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The first paint is where the request is registered, so this is also the
            // registration-from-inside-a-paint case: the frame that follows it must not advance
            // twice and must not register again.
            scene.Paint();
            scene.Paint();
            Assert.IsFalse(scene.Host.IsUpdatePending, "a bar that has not been advanced asks for nothing");

            for (var i = 0; i < 3; i++)
            {
                // One display's time, so each frame is a real gap rather than an instant.
                clock.Advance(TimeSpan.FromMilliseconds(16));
                frames.Dispatch();

                Assert.IsTrue(scene.Host.IsUpdatePending, $"frame {i + 1} advanced the sweep and asked for a repaint");

                scene.Paint();
                Assert.IsFalse(scene.Host.IsUpdatePending, "and the paint that followed it consumed the request");
            }

            Assert.AreEqual(1, frames.Registrations, "three frames and their paints did not register a second request");
        });
    }

    [TestMethod]
    public void AFrameSpeedIsAFloorOnHowOftenTheBarAdvances()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var bar = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = TimeSpan.FromMilliseconds(250),
            Clock = clock,
        };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The clock is stamped when the marquee starts, and every gap below is the test's, so
            // the floor is asserted exactly rather than hoped for through a sleep.
            scene.Paint();
            scene.Paint();

            clock.Advance(TimeSpan.FromMilliseconds(300));
            frames.Dispatch();
            Assert.IsTrue(scene.Host.IsUpdatePending, "a frame past the floor advances and moves the clock's stamp");
            scene.Paint();

            frames.Dispatch();
            Assert.IsFalse(scene.Host.IsUpdatePending, "a frame with no gap inside the speed the application asked for advances nothing");

            clock.Advance(TimeSpan.FromMilliseconds(300));
            frames.Dispatch();
            Assert.IsTrue(scene.Host.IsUpdatePending, "and a frame past it spends the time that passed");

            scene.Paint();
        });
    }

    [TestMethod]
    public void AThrottledFrameLeavesItsTimeForTheNextAdvance()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var bar = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = TimeSpan.FromMilliseconds(120),
            Clock = clock,
        };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The clock is stamped when the marquee starts, and every gap below is the test's: this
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
    public void AForcedTickAdvancesTheMarqueeByTheTimeThatPassedAndTheNextAddsToIt()
    {
        var windows = new FrameWindows();
        var clock = new TestClock();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, Clock = clock };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-forced-tick"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            // The bar takes its frame request from the paint, and nothing dispatches after it: the
            // facility is attached and silent, which is where a minimised window's clock leaves it.
            scene.Paint();
            scene.Paint();

            Assert.AreEqual(1, frames.Registrations, "the on-screen bar took one frame request");
            Assert.AreEqual(0, frames.Frames, "and the display has delivered no frame to advance it");
            Assert.AreEqual(0f, bar.MarqueePhase, 0f);

            clock.Advance(TimeSpan.FromMilliseconds(500));
            frames.ForceTick();

            Assert.AreEqual(0.4f, bar.MarqueePhase, 1e-4f, "half a second of a sweep that takes 1.25 s");

            scene.Paint();

            clock.Advance(TimeSpan.FromMilliseconds(300));
            frames.ForceTick();

            Assert.AreEqual(
                0.64f,
                bar.MarqueePhase,
                1e-4f,
                "the second tick adds 0.24 to what was there rather than replacing it");

            scene.Paint();
            Assert.AreEqual(1, frames.Registrations, "and neither forced tick disturbed the frame request");
        });
    }

    [TestMethod]
    public void HidingTheBarReleasesTheFrameRequestAndShowingItAsksForAnother()
    {
        var windows = new FrameWindows();
        var backend = new TestApplicationBackend();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(backend, Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.AreEqual(1, frames.Registrations);

            bar.Visible = false;
            Assert.AreEqual(0, frames.Registrations, "a bar nobody can see holds no frame request");
            Assert.IsFalse(bar.HasFrameRequest);
            Assert.IsFalse(bar.HasRunningTimer);

            bar.Visible = true;
            Assert.AreEqual(1, frames.Registrations, "and showing it asks again");
            Assert.IsTrue(bar.HasFrameRequest);

            scene.Paint();
            scene.Paint();
            Assert.AreEqual(1, frames.Registrations, "the paints in between did not register a third request");
        });
    }

    [TestMethod]
    public void DisablingTheBarReleasesTheFrameRequestAndEnablingItAsksForAnother()
    {
        var windows = new FrameWindows();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.IsTrue(bar.HasFrameRequest);

            bar.Enabled = false;
            Assert.IsFalse(bar.HasFrameRequest, "a disabled readout has nothing to animate");
            Assert.IsFalse(bar.HasRunningTimer);

            bar.Enabled = true;
            Assert.IsTrue(bar.HasFrameRequest);
        });
    }

    [TestMethod]
    public void TheBarNeverHoldsAFrameRequestAndATimerAtOnce()
    {
        var windows = new FrameWindows();
        var backend = new TestApplicationBackend();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(backend, Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            AssertOnlyFrames(bar);

            bar.Visible = false;
            AssertNoClock(bar);
            bar.Visible = true;
            AssertOnlyFrames(bar);

            bar.Enabled = false;
            AssertNoClock(bar);
            bar.Enabled = true;
            AssertOnlyFrames(bar);

            bar.Style = ProgressBarStyle.Continuous;
            AssertNoClock(bar);
            bar.Style = ProgressBarStyle.Marquee;
            AssertOnlyFrames(bar);
        });
    }

    [TestMethod]
    public void DisposingTheBarReleasesTheFrameRequest()
    {
        var windows = new FrameWindows();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.AreEqual(1, frames.Registrations);

            bar.Dispose();

            Assert.AreEqual(0, frames.Registrations, "the token went with the control");
            Assert.IsFalse(bar.HasFrameRequest);
            Assert.IsFalse(bar.HasRunningTimer);

            frames.Dispatch();
        });
    }

    [TestMethod]
    public void ClosingTheWindowWhileTheSweepRunsReleasesTheFrameRequest()
    {
        var windows = new FrameWindows();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var frames = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.IsTrue(bar.HasFrameRequest);

            // Closed from outside a paint, so the window's teardown - and its scope, which owns the
            // manager - runs now rather than on the next loop turn.
            scene.Window.Dispose();

            Assert.AreEqual(0, frames.Registrations, "a closed window's scope took the registration with it");
            Assert.IsFalse(bar.HasFrameRequest);
            Assert.IsFalse(bar.HasRunningTimer);
            frames.Dispatch();
        });
    }

    [TestMethod]
    public void AMarqueeMovedToAWindowWithAFrameClockTakesThatWindowsFrames()
    {
        var windows = new FrameWindows();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(new HeadlessApplicationBackend(), Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var first = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.AreEqual(1, first.Registrations);

            Window second = OpenSecondWindow(windows, out var secondFrames, out var secondRoot);

            secondRoot.Controls.Add(bar);
            Paint(second);

            Assert.AreEqual(0, first.Registrations, "the old window's manager was not left holding a token");
            Assert.AreEqual(1, secondFrames.Registrations, "and the bar took the new window's frames");
            Assert.IsTrue(bar.HasFrameRequest);
            Assert.IsFalse(bar.HasRunningTimer);
        });
    }

    [TestMethod]
    public void AMarqueeMovedToAWindowWithoutAFrameClockFallsBackToTheTimerAndBack()
    {
        var windows = new FrameWindows();
        var backend = new TestApplicationBackend();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(backend, Hosting(bar), 200f, 40f, options: windows.Options("progress-bar-frames"));
        var first = windows.Provide(scene.Window);

        scene.RunWhileShown(() =>
        {
            scene.Paint();
            Assert.IsTrue(bar.HasFrameRequest);

            // A window this test did not name: its scope has no manager, which is what a backend
            // without a frame facility answers.
            var plainRoot = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
            var plain = new Window("no frames", plainRoot) { ClientSize = new SKSize(200f, 40f) };
            plain.Show();

            plainRoot.Controls.Add(bar);
            Paint(plain);

            Assert.AreEqual(0, first.Registrations, "no token is held on the window it left");
            Assert.IsTrue(bar.HasRunningTimer, "and the fallback timer took over");
            Assert.IsFalse(bar.HasFrameRequest);
            Assert.IsTrue(backend.Timer.IsRunning);

            var secondRoot = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
            var second = new Window("frames", secondRoot) { ClientSize = new SKSize(200f, 40f) };
            var secondFrames = windows.Provide(second);
            second.Show();

            secondRoot.Controls.Add(bar);
            Paint(second);

            Assert.IsTrue(bar.HasFrameRequest, "back on a clock, the bar takes frames again");
            Assert.IsFalse(bar.HasRunningTimer, "and the fallback timer stopped");
            Assert.IsFalse(backend.Timer.IsRunning);
            Assert.AreEqual(1, secondFrames.Registrations);
        });
    }

    [TestMethod]
    public void AMarqueeWithNoFrameClockKeepsTheTimer()
    {
        var backend = new TestApplicationBackend();
        var bar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };

        using var scene = HeadlessScene.Create(backend, Hosting(bar), 200f, 40f);

        scene.RunWhileShown(() =>
        {
            scene.Paint();

            Assert.IsTrue(bar.HasRunningTimer, "no manager means the timer, which is a supported path");
            Assert.IsFalse(bar.HasFrameRequest);
            Assert.IsTrue(backend.Timer.IsRunning);
        });
    }

    private static void AssertOnlyFrames(ProgressBar bar)
    {
        Assert.IsTrue(bar.HasFrameRequest, "the bar is on the window's frame clock");
        Assert.IsFalse(bar.HasRunningTimer, "and the fallback timer is not also running");
    }

    private static void AssertNoClock(ProgressBar bar)
    {
        Assert.IsFalse(bar.HasFrameRequest, "the bar holds no frame request");
        Assert.IsFalse(bar.HasRunningTimer, "and no timer");
    }

    private static Panel Hosting(Control control)
    {
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(control);
        return root;
    }

    private static Window OpenSecondWindow(
        FrameWindows windows,
        out FakeFrameRequestManager frames,
        out Panel root)
    {
        root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };

        var window = new Window("frames", root) { ClientSize = new SKSize(200f, 40f) };

        frames = windows.Provide(window);
        window.Show();
        return window;
    }

    /// <summary>Paints a window that the scene did not build, the way its own backend would.</summary>
    private static void Paint(Window window)
    {
        var backend = (HeadlessWindowBackend)window.Backend;
        using var bitmap = new SKBitmap(200, 40);
        using var canvas = new SKCanvas(bitmap);
        backend.RenderTo(canvas);
    }
}
