using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Kolvir.Backend.Headless;

namespace Kolvir.Feature.Animations.Tests;

/// <summary>
/// The scheduler's per-window clocks: one source per window, a source's tick advancing only its
/// window's sets, the timer as the fallback, and a closing window ending what it was driving.
/// </summary>
/// <remarks>
/// <para>
/// Every window here is real and every manager is a <see cref="FakeFrameRequestManager"/> registered
/// window-scoped, which is the same shape a backend provides: the scheduler asks the window's scope
/// for the interface and finds either a manager or nothing. That makes the fallback a case the tests
/// can build by simply not registering one, rather than a branch that has to be simulated.
/// </para>
/// <para>
/// The clock is the harness's <see cref="TestClock"/> and the fallback is its
/// <see cref="ManualFrameSource"/>, so time is moved by hand and a frame is delivered when the test
/// says so. A window's frames are delivered by its manager's <c>Dispatch</c>, which is what proves
/// that the scheduler advanced the right sets and only those.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Animations")]
public sealed class WindowFrameSourceTests : AnimationsTestBase
{
    private static readonly TimeSpan Hundred = TimeSpan.FromMilliseconds(100);

    [TestMethod]
    public void TwoWindowsEachAdvanceOnlyTheirOwnSets()
    {
        using var scene = new WindowedAnimationScene(provideManager: true);
        var first = scene.AddWindow("first");
        var second = scene.AddWindow("second");
        var firstManager = Manager(first);
        var secondManager = Manager(second);

        float firstValue = -1f;
        float secondValue = -1f;

        var firstSet = scene.Set(first);
        firstSet.Add(ValueAnimation.Create(0f, 1f, Hundred, value => firstValue = value));

        var secondSet = scene.Set(second);
        secondSet.Add(ValueAnimation.Create(0f, 1f, Hundred, value => secondValue = value));

        firstSet.Start();
        secondSet.Start();

        Assert.IsTrue(firstManager.IsAttached);
        Assert.IsTrue(secondManager.IsAttached);
        Assert.AreEqual(0, scene.Harness.Frames.Starts, "a window with a manager does not need the timer");
        Assert.IsTrue(scene.Harness.Scheduler.IsRunning);

        scene.Harness.Clock.Advance(40);
        firstManager.Dispatch();
        secondManager.Dispatch();

        Assert.AreEqual(0.4f, firstValue, 1e-4f);
        Assert.AreEqual(0.4f, secondValue, 1e-4f);

        scene.Harness.Clock.Advance(20);
        firstManager.Dispatch();
        firstManager.Dispatch();
        secondManager.Dispatch();

        Assert.AreEqual(0.6f, firstValue, 1e-4f);
        Assert.AreEqual(0.6f, secondValue, 1e-4f);

        scene.Harness.Clock.Advance(40);
        firstManager.Dispatch();

        Assert.AreEqual(1f, firstValue, 1e-4f);
        Assert.IsTrue(firstSet.IsFinished);
        Assert.AreEqual(0.6f, secondValue, 1e-4f, "the first window's frame did not advance the second set");
        Assert.IsTrue(secondSet.IsRunning);

        secondManager.Dispatch();

        Assert.AreEqual(1f, secondValue, 1e-4f);
        Assert.IsFalse(scene.Harness.Scheduler.IsRunning, "both windows are idle, so nothing runs");
    }

    [TestMethod]
    public void AWindowWithoutAManagerUsesTheTimerAtTheSchedulerInterval()
    {
        using var scene = new WindowedAnimationScene(provideManager: false);
        var window = scene.AddWindow();
        float value = -1f;

        var set = scene.Set(window);
        set.Add(ValueAnimation.Create(0f, 1f, Hundred, v => value = v));

        scene.Harness.Scheduler.FrameInterval = TimeSpan.FromMilliseconds(10);
        set.Start();

        Assert.IsTrue(
            scene.Harness.Frames.IsRunning,
            "a window whose scope has no frame request manager keeps the clock that always works");
        Assert.AreEqual(TimeSpan.FromMilliseconds(10), scene.Harness.Frames.Interval);

        scene.Harness.Frame(100);

        Assert.AreEqual(1f, value, 1e-4f);
        Assert.IsFalse(scene.Harness.Frames.IsRunning);
    }

    [TestMethod]
    public void ASetWithNoWindowStaysOnTheFallbackForItsWholeLife()
    {
        using var harness = new AnimationHarness();
        float value = -1f;

        var set = harness.Set();
        set.Add(ValueAnimation.Create(0f, 1f, Hundred, v => value = v));

        Assert.IsNull(set.Window, "the constructor that said nothing said no window");

        set.Start();
        Assert.AreEqual(1, harness.Frames.Starts);
        Assert.AreEqual(AnimationScheduler.DefaultFrameInterval, harness.Frames.Interval);

        set.Pause();
        Assert.AreEqual(1, harness.Frames.Stops);

        set.Resume();
        Assert.AreEqual(2, harness.Frames.Starts, "a resume asks the fallback again");

        set.Restart();
        Assert.AreEqual(3, harness.Frames.Starts, "and so does a restart");

        harness.Frame(100);

        Assert.AreEqual(1f, value, 1e-4f);
        Assert.IsFalse(harness.Frames.IsRunning);
    }

    [TestMethod]
    public void PausingAWindowSetReleasesTheManagerAndResumingAsksItAgain()
    {
        using var scene = new WindowedAnimationScene(provideManager: true);
        var window = scene.AddWindow();
        var manager = Manager(window);

        var set = scene.Set(window);
        set.Add(ValueAnimation.Create(0f, 1f, Hundred, _ => { }));

        Assert.AreSame(window, set.Window);

        set.Start();
        Assert.AreEqual(1, manager.Attaches);
        Assert.AreEqual(1, manager.Registrations);

        set.Pause();

        Assert.AreEqual(0, manager.Registrations, "a paused set is not asking for frames");
        Assert.AreEqual(1, manager.Detaches);

        set.Resume();

        Assert.AreEqual(2, manager.Attaches, "the resumed set is on the same window and the same manager");
        Assert.AreEqual(0, scene.Harness.Frames.Starts, "the fallback never took over");
    }

    [TestMethod]
    public void ChangingTheFrameIntervalDoesNotRestartAWindowClock()
    {
        using var scene = new WindowedAnimationScene(provideManager: true);
        var window = scene.AddWindow();
        var manager = Manager(window);

        var set = scene.Set(window);
        set.Add(ValueAnimation.Create(0f, 1f, Hundred, _ => { }));
        set.Start();

        Assert.AreEqual(1, manager.Attaches);

        scene.Harness.Scheduler.FrameInterval = TimeSpan.FromMilliseconds(5);

        Assert.AreEqual(1, manager.Attaches, "the display's rate is not retuned by a fallback interval");
        Assert.AreEqual(1, manager.Registrations);
        Assert.AreEqual(0, scene.Harness.Frames.Starts);
    }

    [TestMethod]
    public void AClosingWindowEndsItsSetsAndRunsTheFinishedHandler()
    {
        using var scene = new WindowedAnimationScene(provideManager: true);
        var window = scene.AddWindow();
        var manager = Manager(window);
        float value = -1f;
        int finished = 0;

        var set = scene.Set(window);
        set.Add(ValueAnimation.Create(0f, 1f, TimeSpan.FromMilliseconds(200), v => value = v));
        set.AddFinishedHandler(_ => finished++);

        set.Start();
        scene.Harness.Clock.Advance(50);
        manager.Dispatch();

        Assert.IsTrue(set.IsRunning);
        Assert.AreEqual(0.25f, value, 1e-4f);

        window.Dispose();

        Assert.IsTrue(set.IsFinished, "a closing window ends the sets attached to it");
        Assert.AreEqual(1, finished, "and the finished handler ran once");
        Assert.AreEqual(1f, value, 1e-4f, "on the end value, so nothing is left mid-glide");
        Assert.AreEqual(0, manager.Registrations, "the adapter's token went with the set");
        Assert.IsFalse(manager.IsAttached);
    }

    [TestMethod]
    public void ASetBuiltFromAWindowFindsTheApplicationScheduler()
    {
        using var scene = new WindowedAnimationScene(provideManager: true);
        var window = scene.AddWindow();

        var set = new AnimationSet(window);

        Assert.AreSame(scene.Harness.Scheduler, set.Scheduler);
        Assert.AreSame(window, set.Window);
    }

    private static FakeFrameRequestManager Manager(Window window) =>
        (FakeFrameRequestManager)window.Services.GetRequiredService<IFrameRequestManager>();

    /// <summary>
    /// A headless application, a real window, and a frame request manager per window when the test
    /// asks for one - the same registration a backend makes.
    /// </summary>
    private sealed class WindowedAnimationScene : IDisposable
    {
        private readonly Application _application;

        public WindowedAnimationScene(bool provideManager)
        {
            Harness = new AnimationHarness();

            var options = new ApplicationOptions
            {
                ConfigureServices = services =>
                {
                    services.AddSingleton(Harness.Scheduler).AddAnimations();

                    if (provideManager)
                    {
                        services.AddWindowScoped<IFrameRequestManager>((_, _) => new FakeFrameRequestManager());
                    }
                },
            };

            _application = new Application(new HeadlessApplicationBackend(), options);
        }

        public AnimationHarness Harness { get; }

        public Window AddWindow(string title = "window")
        {
            var window = new Window(title, new Panel { Dock = DockStyle.Fill })
            {
                ClientSize = new SKSize(320f, 200f),
            };

            window.Host.PerformLayout();
            return window;
        }

        public AnimationSet Set(Window window) => new(Harness.Scheduler, window);

        public void Dispose()
        {
            _application.Dispose();
            Harness.Dispose();
        }
    }
}
