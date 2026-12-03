using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The hop from the frame thread to the UI thread, with the UI thread represented by a queue the
/// test drains by hand.
/// </summary>
/// <remarks>
/// D10's table makes three claims that can be checked without a display: a frame is not queued for a
/// window that cannot show it, a busy UI thread queues one frame and not four, and a slow handler
/// stops the next wait rather than being raced by it. All three are the difference between a frame
/// clock and a frame piling machine, so all three are pinned here rather than inferred from the
/// demo. Cadence is not among them: a fake's interval is the test's, and only a real display can
/// answer what the compositor's is.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32FrameDeliveryTests
{
    [TestMethod]
    [Timeout(5000)]
    public void AQueuedFrameIsWaitedForUntilItsHandlersHaveRun()
    {
        var order = new List<string>();
        var (delivery, queued, _) = Create(dispatch: () => order.Add("handlers"));

        var worker = new Thread(() =>
        {
            delivery.FrameArrived();
            order.Add("arrived-returned");
        });

        worker.Start();

        Assert.IsTrue(
            SpinWait.SpinUntil(() => !queued.IsEmpty, TimeSpan.FromSeconds(2)),
            "the frame was queued");

        Assert.IsFalse(order.Contains("arrived-returned"), "the frame thread waits for the UI thread");

        queued.TryDequeue(out var frame);
        frame!();

        Assert.IsTrue(worker.Join(TimeSpan.FromSeconds(2)), "the wait ends when the frame ran");
        CollectionAssert.AreEqual(
            new[] { "handlers", "arrived-returned" },
            order,
            "the next wait starts only after the handlers returned");
    }

    [TestMethod]
    [Timeout(5000)]
    public void AFrameAlreadyInFlightIsNotQueuedAgain()
    {
        var (delivery, queued, _) = Create();

        var worker = new Thread(delivery.FrameArrived);
        worker.Start();

        Assert.IsTrue(
            SpinWait.SpinUntil(() => !queued.IsEmpty, TimeSpan.FromSeconds(2)),
            "the first frame was queued");

        // The UI thread is still busy with the first frame, so this one has nowhere to go.
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "a busy UI thread queues one frame and not four");

        queued.TryDequeue(out var frame);
        frame!();

        Assert.IsTrue(worker.Join(TimeSpan.FromSeconds(2)), "the first frame still completed");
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

        var worker = new Thread(delivery.FrameArrived);
        worker.Start();

        Assert.IsTrue(SpinWait.SpinUntil(() => !queued.IsEmpty, TimeSpan.FromSeconds(2)));

        isOpen.Value = false;
        queued.TryDequeue(out var frame);
        frame!();

        Assert.AreEqual(0, dispatched, "the gate is answered again before the handlers run");
        Assert.IsTrue(worker.Join(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    [Timeout(5000)]
    public void ResetReleasesAFrameThatWillNeverRun()
    {
        var dispatched = 0;
        var (delivery, _, _) = Create(dispatch: () => dispatched++);

        var worker = new Thread(delivery.FrameArrived);
        worker.Start();

        // What the last removal does: the queued frame has no window left to run for.
        delivery.Reset();

        Assert.IsTrue(
            worker.Join(TimeSpan.FromSeconds(2)),
            "a teardown cannot be left waiting on a frame it will never deliver");
        Assert.AreEqual(0, dispatched);
    }

    [TestMethod]
    [Timeout(5000)]
    public void AFrameThatCouldNotBeQueuedIsNotWaitedFor()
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
