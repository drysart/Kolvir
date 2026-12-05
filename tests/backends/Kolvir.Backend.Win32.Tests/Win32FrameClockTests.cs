using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The application's frame thread: when it exists, what one frame delivers, and what ends it.
/// </summary>
/// <remarks>
/// This is D11's resource claim measured as a state machine - the thread is created by the first
/// subscription anywhere in the application and joined when the last one is released - and it needs
/// no display, because the wait is <see cref="FakeWin32FrameInterop"/> and the claim is about a
/// count. Cadence, and whether the real <c>DwmFlush</c> runs at the panel's rate, is the hardware
/// pass: a fake's interval is whatever the test makes it.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32FrameClockTests
{
    [TestMethod]
    public void AClockNobodySubscribedToHasNoThread()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        // No subscription has been made, so no thread exists to make a later wait: Subscribe is the
        // only thing that starts one, and it starts it synchronously. There is no window to wait out.
        Assert.AreEqual(0, interop.Waits, "nothing has asked for a frame, so nothing is waiting for one");
    }

    [TestMethod]
    public void TheFirstSubscriptionStartsTheThread()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        using var subscription = clock.Subscribe(static () => { });

        Assert.IsTrue(interop.WaitEntered(), "the first registration starts the wait");
    }

    [TestMethod]
    [Timeout(10000)]
    public void EveryWindowSharesOneThreadAndOneFrameReachesEach()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);
        var first = 0;
        var second = 0;

        using var a = clock.Subscribe(() => Interlocked.Increment(ref first));
        using var b = clock.Subscribe(() => Interlocked.Increment(ref second));

        interop.ShowFrame();
        interop.ShowFrame();
        interop.ShowFrame();

        Assert.IsTrue(
            SpinWait.SpinUntil(
                () => Volatile.Read(ref first) >= 3 && Volatile.Read(ref second) >= 3,
                TimeSpan.FromSeconds(5)),
            "both subscriptions see the frames");

        Assert.AreEqual(
            Volatile.Read(ref first),
            Volatile.Read(ref second),
            "one wait serves every subscription, so one frame reaches each of them once");

        Assert.AreEqual(
            1,
            interop.WaiterThreadIds.Distinct().Count(),
            "the whole application has one frame thread, not one per window");
    }

    [TestMethod]
    public void TheLastReleaseJoinsTheThreadBeforeItReturns()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        var first = clock.Subscribe(static () => { });
        var second = clock.Subscribe(static () => { });
        var loop = clock.FrameThread;

        Assert.IsNotNull(loop, "the first registration started the loop's thread");
        Assert.IsTrue(loop.IsAlive, "and it is running, not a reference to a thread that already exited");

        first.Dispose();

        var waitsAfterFirst = interop.Waits;

        // The other window still wants frames, so the thread is still there.
        Assert.IsTrue(
            SpinWait.SpinUntil(() => interop.Waits > waitsAfterFirst, TimeSpan.FromSeconds(2)),
            "the thread keeps running while one window still has a handler");

        Assert.IsTrue(loop.IsAlive, "and that thread is the one the last release has to join");

        second.Dispose();

        // Join is a fact, not a window: after the last release returns, the loop's thread is gone.
        Assert.IsFalse(loop.IsAlive, "the last release ended the loop's thread before it returned");
    }

    [TestMethod]
    [Timeout(20000)]
    public void AddAndRemoveLeavesNoThreadBehind()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        for (var i = 0; i < 200; i++)
        {
            var subscription = clock.Subscribe(static () => { });
            var loop = clock.FrameThread;

            Assert.IsNotNull(loop, $"cycle {i + 1} started the thread");

            subscription.Dispose();

            Assert.IsFalse(loop.IsAlive, $"cycle {i + 1} released the thread it started");
        }
    }

    /// <summary>
    /// The churn the frame thread's lifetime is claimed to survive: a thousand add/remove cycles
    /// leave nothing spinning, no thread behind, and no CPU after the last release.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The claim is asserted as what a joined thread looks like from outside - the fake's wait count
    /// stops growing - rather than as a duration, which is the same rule the two-hundred-cycle test
    /// follows. The thread and processor figures are printed rather than asserted so a later reader
    /// can see the numbers this ran at without the test depending on the machine it runs on.
    /// </para>
    /// <para>
    /// The processor-time comparison is deliberately the one measurement in this family that stays
    /// wall-clock. It asks a rate question about the whole process over an interval - is anything
    /// still being scheduled - and no injected clock can answer that, because the thing being
    /// measured is the operating system's accounting of a thread rather than time passing in the
    /// code under test. The joined-thread checks above and in the other tests are the deterministic
    /// half; this one is the sampled half, and the pair is the point.
    /// </para>
    /// </remarks>
    [TestMethod]
    [Timeout(300000)]
    public void AThousandAddRemoveCyclesLeaveNothingSpinning()
    {
        var interop = new FakeWin32FrameInterop();
        var process = System.Diagnostics.Process.GetCurrentProcess();

        // The harness itself is not quiet - the runtime's own threads tick - so the claim is that the
        // clock adds nothing to what the process was already doing, measured the same way twice.
        process.Refresh();
        var idleBefore = process.TotalProcessorTime.TotalMilliseconds;
        Thread.Sleep(1500);
        process.Refresh();
        var idleMs = process.TotalProcessorTime.TotalMilliseconds - idleBefore;

        using var clock = new Win32FrameClock(interop);

        var threadsBefore = process.Threads.Count;
        var cpuBefore = process.TotalProcessorTime.TotalMilliseconds;

        for (var i = 0; i < 1000; i++)
        {
            using var subscription = clock.Subscribe(static () => { });
        }

        var waits = interop.Waits;
        var cpuAtRelease = process.TotalProcessorTime.TotalMilliseconds;

        Thread.Sleep(1500);

        process.Refresh();
        var cpuQuiet = process.TotalProcessorTime.TotalMilliseconds - cpuAtRelease;

        Console.WriteLine(
            $"1000 cycles: threads {threadsBefore} -> {process.Threads.Count}; "
            + $"cpu {cpuBefore:0.0} -> {cpuAtRelease:0.0} ms; "
            + $"quiet before {idleMs:0.0} ms and after {cpuQuiet:0.0} ms per 1.5 s");

        Assert.AreEqual(waits, interop.Waits, "every cycle released the thread it started");
        Assert.IsTrue(
            cpuQuiet <= idleMs + 100.0,
            $"nothing is spinning after the last release ({cpuQuiet:0.0} ms vs {idleMs:0.0} ms idle)");
    }

    [TestMethod]
    [Timeout(10000)]
    public void ARegistrationAfterTheLastReleaseStartsTheThreadAgain()
    {        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        clock.Subscribe(static () => { }).Dispose();

        var waits = interop.Waits;

        using var subscription = clock.Subscribe(static () => { });

        Assert.IsTrue(
            SpinWait.SpinUntil(() => interop.Waits > waits, TimeSpan.FromSeconds(2)),
            "the clock is reusable: the join ended a thread, not the clock");
    }
}
