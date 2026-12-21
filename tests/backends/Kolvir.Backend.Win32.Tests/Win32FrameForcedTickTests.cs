using Kolvir;
using Kolvir.Backend.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// A forced tick beside the compositor's own frames: the pending flag is what bounds the hop from the
/// frame thread to the UI thread at one, and a tick the caller asked for must neither clear it nor be
/// swallowed by it.
/// </summary>
/// <remarks>
/// <para>
/// The manager's <c>ForceTick</c> is one call into the shared dispatch and touches nothing else, so
/// the invariant is stated where it can be broken rather than where it is convenient: a real
/// <see cref="Win32FrameDelivery"/> driven by hand, the shipped <see cref="FrameRequestHandlers"/>
/// behind it, and a queue standing in for the UI thread's message loop. That is the same
/// collaboration the Win32 manager assembles, minus the window handle and the compositor.
/// </para>
/// <para>
/// The application is the headless one, because the thread rule is the contract's and not a
/// platform's: <see cref="IFrameRequestManager.ForceTick"/> refuses a thread that is not the UI
/// thread, and an application is what names one.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32FrameForcedTickTests
{
    [TestMethod]
    [Timeout(5000)]
    public void AForcedTickBesideAQueuedFrameDeliversEachOnce()
    {
        using var application = new Application(new HeadlessApplicationBackend());

        var manager = new TestManager();
        var queued = new Queue<Action>();
        var calls = 0;

        manager.AddFrameRequestedHandler(() => calls++);

        var delivery = new Win32FrameDelivery(
            canDeliver: static () => true,
            post: frame =>
            {
                queued.Enqueue(frame);
                return true;
            },
            dispatch: manager.Dispatch);

        // A compositor frame is queued and the UI thread has not reached it yet.
        delivery.FrameArrived();
        Assert.AreEqual(1, queued.Count, "the real frame is waiting for the UI thread");

        manager.ForceTick();

        Assert.AreEqual(1, calls, "the forced tick ran the handlers on the calling thread");
        Assert.AreEqual(1, queued.Count, "it neither dropped the queued frame nor queued one of its own");

        queued.Dequeue()();

        Assert.AreEqual(2, calls, "and the queued frame delivered its own tick when it arrived");

        // The flag is down, so the next composition pass queues a frame exactly as it would have
        // without the force in between.
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "the next frame after both is queued as usual");
        queued.Dequeue()();
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    [Timeout(5000)]
    public void AForcedTickDoesNotClearThePendingFlag()
    {
        using var application = new Application(new HeadlessApplicationBackend());

        var manager = new TestManager();
        var queued = new Queue<Action>();

        manager.AddFrameRequestedHandler(static () => { });

        var delivery = new Win32FrameDelivery(
            canDeliver: static () => true,
            post: frame =>
            {
                queued.Enqueue(frame);
                return true;
            },
            dispatch: manager.Dispatch);

        delivery.FrameArrived();
        manager.ForceTick();

        // A second arrival while the first is still queued is a coalesced frame. If the forced tick
        // had reset the flag this would queue a second one and the UI thread would draw twice.
        delivery.FrameArrived();

        Assert.AreEqual(1, queued.Count, "the pending flag still bounds the hop at one frame");
    }

    /// <summary>
    /// The two manager members the delivery needs, over the shipped handler set: a delivered frame is
    /// <see cref="FrameRequestHandlers.Dispatch"/>, and a forced tick is
    /// <see cref="FrameRequestHandlers.ForceDispatch"/>, which is what every backend's manager does.
    /// </summary>
    private sealed class TestManager : IFrameRequestManager
    {
        private readonly FrameRequestHandlers _handlers;

        internal TestManager() => _handlers = new FrameRequestHandlers(this);

        public bool HasRegisteredHandlers => _handlers.Count > 0;

        public FrameRequest AddFrameRequestedHandler(Action handler) => _handlers.Add(handler);

        public void RemoveFrameRequestedHandler(FrameRequest request) => _handlers.Remove(request);

        public void ForceTick() => _handlers.ForceDispatch();

        internal void Dispatch() => _handlers.Dispatch();
    }
}
