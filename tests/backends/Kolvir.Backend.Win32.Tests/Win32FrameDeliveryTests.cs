using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The hop from the frame thread to the UI thread, with the UI thread represented by a queue the
/// test drains by hand.
/// </summary>
/// <remarks>
/// <para>
/// D10's table makes claims that can be checked without a display: a frame is not queued for a
/// window that cannot show it, a busy UI thread queues one frame and not four, and the frame thread is
/// not held for a delivery it has only just asked for. All of them are the difference between a frame
/// clock and a frame piling machine, so all of them are pinned here rather than inferred from the
/// demo.
/// </para>
/// <para>
/// The third used to be the opposite - the loop waited for the handlers before its next
/// <c>DwmFlush</c> - and the wait was removed because it quantised the delivered rate to whole
/// compositor passes. <see cref="TheLoopIsNotHeldForAFrameItHasJustQueued"/> is the invariant that
/// replaced it: the frame thread asks for the next frame whether or not the UI thread has taken the
/// last one, and the pending flag is what keeps the total at one.
/// </para>
/// <para>
/// Cadence is not among them: a fake's interval is the test's, and only a real display can answer
/// what the compositor's is.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32FrameDeliveryTests
{
    [TestMethod]
    [Timeout(5000)]
    public void TheLoopIsNotHeldForAFrameItHasJustQueued()
    {
        var dispatched = 0;
        var (delivery, queued, _) = Create(dispatch: () => dispatched++);

        // Nothing drains the queue: this is a UI thread that is busy painting. The frame thread must
        // still return, which is what stops delivery being snapped to a whole compositor pass.
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "the frame was queued");

        // A second arrival while the first is still queued is a coalesced frame.
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "a busy UI thread queues one frame and not four");

        queued.TryDequeue(out var frame);
        frame!();

        Assert.AreEqual(1, dispatched, "the queued frame ran its handlers exactly once");
    }

    [TestMethod]
    [Timeout(5000)]
    public void AFrameAlreadyInFlightIsNotQueuedAgain()
    {
        var (delivery, queued, _) = Create();

        delivery.FrameArrived();
        delivery.FrameArrived();
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "three arrivals on a busy UI thread are one frame");

        queued.TryDequeue(out var frame);
        frame!();

        // The flag is down again, so the next compositor pass can queue one more.
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "a delivered frame lets the next one through");
    }

    [TestMethod]
    public void AHiddenWindowQueuesNoFrame()
    {
        var (delivery, queued, isOpen) = Create();

        isOpen.Value = false;

        delivery.FrameArrived();

        Assert.IsTrue(queued.IsEmpty, "a window that cannot show a frame does not reach the UI thread");
    }

    [TestMethod]
    [Timeout(5000)]
    public void AWindowHiddenWhileItsFrameIsQueuedIsNotDelivered()
    {
        var dispatched = 0;
        var (delivery, queued, isOpen) = Create(dispatch: () => dispatched++);

        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count);

        isOpen.Value = false;
        queued.TryDequeue(out var frame);
        frame!();

        Assert.AreEqual(0, dispatched, "the gate is answered again before the handlers run");
    }

    [TestMethod]
    [Timeout(5000)]
    public void ResetLetsTheNextFrameBeQueued()
    {
        var (delivery, queued, _) = Create();

        // A frame the window will never show, abandoned when its last handler is removed.
        delivery.FrameArrived();
        Assert.AreEqual(1, queued.Count);

        delivery.Reset();

        // A registration made after the last one was removed must be able to ask for a frame of its
        // own: the flag alone is what would otherwise hold it back for ever.
        delivery.FrameArrived();

        Assert.AreEqual(2, queued.Count, "a reset frame does not hold the next registration back");
    }

    [TestMethod]
    [Timeout(5000)]
    public void AFrameQueuedWhenTheWindowClosedDispatchesNothing()
    {
        // The window closed between the post and the delivery. That is two things in order - the
        // manager's close handler forgets the handle, and the last removal resets the hop - so the
        // callback this left in the UI queue must find the gate shut and do nothing.
        var dispatched = 0;
        var (delivery, queued, isOpen) = Create(dispatch: () => dispatched++);

        delivery.FrameArrived();
        Assert.AreEqual(1, queued.Count);

        isOpen.Value = false;
        delivery.Reset();

        queued.TryDequeue(out var frame);
        frame!();

        Assert.AreEqual(0, dispatched, "a frame for a window that closed mid-flight dispatches nothing");

        delivery.FrameArrived();

        Assert.IsTrue(queued.IsEmpty, "and a closed window queues nothing after that");
    }

    [TestMethod]
    [Timeout(5000)]
    public void AFrameThatCouldNotBeQueuedLetsTheNextOneTry()
    {
        var posted = 0;
        var delivery = new Win32FrameDelivery(
            static () => true,
            _ => { posted++; return false; },
            static () => Assert.Fail("a frame that was not queued cannot dispatch"));

        delivery.FrameArrived();
        delivery.FrameArrived();

        Assert.AreEqual(
            2,
            posted,
            "a window with no UI thread to queue on drops the frame and can try again on the next");
    }

    private static (Win32FrameDelivery Delivery, ConcurrentQueue<Action> Queued, StrongBox<bool> IsOpen)
        Create(Action? dispatch = null)
    {
        var queued = new ConcurrentQueue<Action>();
        var isOpen = new StrongBox<bool>(true);

        var delivery = new Win32FrameDelivery(
            () => isOpen.Value,
            frame =>
            {
                queued.Enqueue(frame);
                return true;
            },
            dispatch ?? (static () => { }));

        return (delivery, queued, isOpen);
    }
}
