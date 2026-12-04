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

        Thread.Sleep(50);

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

        first.Dispose();

        var waitsAfterFirst = interop.Waits;

        // The other window still wants frames, so the thread is still there.
        Assert.IsTrue(
            SpinWait.SpinUntil(() => interop.Waits > waitsAfterFirst, TimeSpan.FromSeconds(2)),
            "the thread keeps running while one window still has a handler");

        second.Dispose();

        var waits = interop.Waits;
        Thread.Sleep(100);

        Assert.AreEqual(waits, interop.Waits, "the last release ended the loop before it returned");
    }

    [TestMethod]
    [Timeout(20000)]
    public void AddAndRemoveLeavesNoThreadBehind()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        for (var i = 0; i < 200; i++)
        {
            using var subscription = clock.Subscribe(static () => { });
        }

        var waits = interop.Waits;
        Thread.Sleep(100);

        Assert.AreEqual(waits, interop.Waits, "every cycle released the thread it started");
    }

    [TestMethod]
    [Timeout(10000)]
    public void ARegistrationAfterTheLastReleaseStartsTheThreadAgain()
    {
        var interop = new FakeWin32FrameInterop();
        using var clock = new Win32FrameClock(interop);

        clock.Subscribe(static () => { }).Dispose();

        var waits = interop.Waits;

        using var subscription = clock.Subscribe(static () => { });

        Assert.IsTrue(
            SpinWait.SpinUntil(() => interop.Waits > waits, TimeSpan.FromSeconds(2)),
            "the clock is reusable: the join ended a thread, not the clock");
    }
}
