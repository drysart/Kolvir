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
    /// leave nothing spinning and no thread behind.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The claim is "nothing is spinning", and a terminated thread is the observable that states it:
    /// a joined thread cannot make another wait, so the fake's count cannot grow either. That is a
    /// fact about a thread object rather than a measurement over a window, so it reads the same on an
    /// idle runner and on a loaded one.
    /// </para>
    /// <para>
    /// Every cycle's thread is captured before its subscription is released, so the assertion is
    /// about the thread that cycle started rather than about whatever the clock's slot holds at the
    /// end. That covers the one case a liveness check would otherwise miss: a thread that leaked but
    /// was idle rather than spinning would still be alive, and still named in the array.
    /// </para>
    /// <para>
    /// This replaces a processor-time comparison - CPU consumed over 1.5 s, sampled once before the
    /// churn and once after, allowed 100 ms of drift - which was a proxy for this state rather than
    /// the state itself. Two sleeps, and a rate question about the whole process that a busy machine
    /// or a paused VM could answer differently with nothing wrong in the code. The thread is the
    /// resource the clock owns, so the thread is what the test checks.
    /// </para>
    /// <para>
    /// The timeout is a hang guard rather than a threshold. The work is a thousand thread lifetimes,
    /// about half a second when the scheduler has a core to spare, and it is the one part of this
    /// that a fully saturated machine can slow down: with every core taken by other work, each wait
    /// costs a round of the scheduler. That is a duration and not a verdict - the assertions are the
    /// same either way - and two minutes is some two hundred times the idle figure.
    /// </para>
    /// </remarks>
    [TestMethod]
    [Timeout(120000)]
    public void AThousandAddRemoveCyclesLeaveNothingSpinning()
    {
        const int Cycles = 1000;

        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        var threads = new Thread?[Cycles];

        for (var cycle = 0; cycle < Cycles; cycle++)
        {
            var subscription = clock.Subscribe(static () => { });

            threads[cycle] = clock.FrameThread;

            Assert.IsNotNull(threads[cycle], $"cycle {cycle + 1} started the thread");

            subscription.Dispose();

            Assert.IsFalse(threads[cycle]!.IsAlive, $"cycle {cycle + 1} left its thread running");
        }

        Assert.IsNull(clock.FrameThread, "the last release left the clock with no thread to run");

        int alive = threads.Count(static thread => thread!.IsAlive);

        Assert.AreEqual(0, alive, $"{alive} of {Cycles} cycles left a thread running");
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
