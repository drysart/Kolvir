using Kolvir;
using Kolvir.Backend.Headless;

namespace Kolvir.Tests;

/// <summary>
/// The frame request contract: the token's edges, the registration state machine a manager has to
/// honour, and the rules handlers are dispatched under.
/// </summary>
/// <remarks>
/// <para>
/// There is no native implementation in this layer, so these tests use a
/// <see cref="FakeFrameRequestManager"/> whose attach and detach stand for the platform facility.
/// Everything it does with a handler - the order, the per-handler guard, the token identity - is
/// <see cref="FrameRequestHandlers"/>, the same code a backend manager uses, so what is asserted
/// here is the shipped behaviour rather than a stand-in's.
/// </para>
/// <para>
/// The token is a value, so its edges are the part most likely to be got wrong: a double dispose, a
/// dispose after a removal, <c>default</c>, and a token whose manager went with its window. Every
/// one of them has to be a no-op, because a handler that disposes late is an ordinary race.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class FrameRequestTests : HeadlessTestBase
{
    [TestMethod]
    public void ATokenIsPendingUntilItIsRemoved()
    {
        using var manager = new FakeFrameRequestManager();
        int frames = 0;

        var request = manager.AddFrameRequestedHandler(() => frames++);

        Assert.IsTrue(request.IsPending);
        Assert.AreEqual(1, manager.Registrations);

        manager.Dispatch();
        Assert.AreEqual(1, frames);

        request.Dispose();

        Assert.IsFalse(request.IsPending);
        Assert.AreEqual(0, manager.Registrations);
    }

    [TestMethod]
    public void RemovingATokenIsIdempotent()
    {
        using var manager = new FakeFrameRequestManager();
        int frames = 0;

        var request = manager.AddFrameRequestedHandler(() => frames++);

        request.Dispose();
        request.Dispose();

        Assert.IsFalse(request.IsPending);
        Assert.AreEqual(0, manager.Registrations);
        Assert.AreEqual(1, manager.Detaches, "the facility was released exactly once");

        manager.Dispatch();
        Assert.AreEqual(0, frames);
    }

    [TestMethod]
    public void RemovingATokenThatWasAlreadyRemovedDoesNothing()
    {
        using var manager = new FakeFrameRequestManager();

        var request = manager.AddFrameRequestedHandler(() => { });
        manager.RemoveFrameRequestedHandler(request);

        Assert.IsFalse(request.IsPending);
        Assert.AreEqual(0, manager.Registrations);

        manager.RemoveFrameRequestedHandler(request);
        request.Dispose();

        Assert.AreEqual(1, manager.Detaches, "the second removal did not release a facility twice");
    }

    [TestMethod]
    public void TheDefaultTokenIsLegalAndDoesNothing()
    {
        using var manager = new FakeFrameRequestManager();
        var request = default(FrameRequest);

        Assert.IsFalse(request.IsPending, "the default token names no registration");

        request.Dispose();
        manager.RemoveFrameRequestedHandler(request);

        Assert.AreEqual(0, manager.Registrations);
        Assert.AreEqual(0, manager.Detaches);
    }

    [TestMethod]
    public void ATokenFromADisposedManagerIsANoOp()
    {
        var manager = new FakeFrameRequestManager();
        var request = manager.AddFrameRequestedHandler(() => { });

        manager.Dispose();

        Assert.IsFalse(request.IsPending, "the window's manager went, so the registration did too");

        request.Dispose();
        request.Dispose();

        Assert.AreEqual(0, manager.Registrations);
        Assert.AreEqual(1, manager.Detaches);
    }

    [TestMethod]
    public void CopiesOfATokenNameOneRegistration()
    {
        using var manager = new FakeFrameRequestManager();
        int frames = 0;

        var request = manager.AddFrameRequestedHandler(() => frames++);
        var copy = request;

        copy.Dispose();

        Assert.IsFalse(request.IsPending, "a copy carries the identity, not a second registration");
        Assert.AreEqual(1, manager.Detaches);

        request.Dispose();
        Assert.AreEqual(1, manager.Detaches, "whichever copy removes first is the one that removes it");
    }

    [TestMethod]
    public void NoHandlerMeansNoFacilityAndTheFirstRegistrationAttaches()
    {
        using var manager = new FakeFrameRequestManager();

        Assert.IsFalse(manager.IsAttached, "a manager with no handler holds no platform facility");
        Assert.AreEqual(0, manager.Attaches);

        var first = manager.AddFrameRequestedHandler(() => { });

        Assert.IsTrue(manager.IsAttached);
        Assert.AreEqual(1, manager.Attaches);

        var second = manager.AddFrameRequestedHandler(() => { });

        Assert.AreEqual(1, manager.Attaches, "a second registration does not attach a second facility");

        first.Dispose();

        Assert.IsTrue(manager.IsAttached, "one handler is still registered");

        second.Dispose();

        Assert.IsFalse(manager.IsAttached, "the last removal releases the facility before it returns");
        Assert.AreEqual(1, manager.Detaches);
    }

    [TestMethod]
    public void AThousandAddRemoveCyclesLeaveNothingBehind()
    {
        using var manager = new FakeFrameRequestManager();

        for (var i = 0; i < 1000; i++)
        {
            var request = manager.AddFrameRequestedHandler(() => { });
            request.Dispose();
        }

        Assert.AreEqual(1000, manager.Attaches);
        Assert.AreEqual(1000, manager.Detaches);
        Assert.AreEqual(0, manager.Registrations);
        Assert.IsFalse(manager.IsAttached, "no facility, no handler and no registration are left");
    }

    [TestMethod]
    public void TwoRegistrationsOfTheSameDelegateAreTwoRegistrations()
    {
        using var manager = new FakeFrameRequestManager();
        int calls = 0;

        Action handler = () => calls++;

        var first = manager.AddFrameRequestedHandler(handler);
        _ = manager.AddFrameRequestedHandler(handler);

        manager.Dispatch();
        Assert.AreEqual(2, calls, "the same delegate registered twice runs twice");

        first.Dispose();
        manager.Dispatch();

        Assert.AreEqual(3, calls, "one token removed one registration and left the other");
        Assert.AreEqual(1, manager.Registrations);
        Assert.IsTrue(manager.IsAttached);
    }

    [TestMethod]
    public void HandlersRunInRegistrationOrder()
    {
        using var manager = new FakeFrameRequestManager();
        var order = new List<int>();

        manager.AddFrameRequestedHandler(() => order.Add(1));
        manager.AddFrameRequestedHandler(() => order.Add(2));
        manager.AddFrameRequestedHandler(() => order.Add(3));

        manager.Dispatch();

        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, order.ToArray());
    }

    [TestMethod]
    public void AHandlerCanRemoveItselfMidFrameWithoutDisturbingTheOthers()
    {
        using var manager = new FakeFrameRequestManager();
        bool after = false;
        FrameRequest self = default;

        self = manager.AddFrameRequestedHandler(() => self.Dispose());
        manager.AddFrameRequestedHandler(() => after = true);

        manager.Dispatch();

        Assert.IsTrue(after, "the handler after the one that removed itself still ran");
        Assert.IsFalse(self.IsPending);
        Assert.AreEqual(1, manager.Registrations);

        manager.Dispatch();
        Assert.AreEqual(1, manager.Registrations, "and the removed handler is not called again");
    }

    [TestMethod]
    public void AThrowingHandlerIsReportedAndTheRestOfTheFrameStillRuns()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        Exception? reported = null;

        application.AddUnhandledExceptionHandler((_, e) =>
        {
            reported = e.Exception;
            e.Handled = true;
        });

        using var manager = new FakeFrameRequestManager();
        bool after = false;

        manager.AddFrameRequestedHandler(() => throw new InvalidOperationException("boom"));
        manager.AddFrameRequestedHandler(() => after = true);

        manager.Dispatch();

        Assert.IsNotNull(reported, "the failure reached the application's unhandled-exception handler");
        Assert.IsInstanceOfType<InvalidOperationException>(reported);
        Assert.IsTrue(after, "one throwing handler does not stop the rest of the frame");
        Assert.AreEqual(2, manager.Registrations, "a throwing handler is not silently unregistered");
    }

    [TestMethod]
    public void AThrowingHandlerIsReportedAgainNextFrame()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        int reported = 0;

        application.AddUnhandledExceptionHandler((_, e) =>
        {
            reported++;
            e.Handled = true;
        });

        using var manager = new FakeFrameRequestManager();
        manager.AddFrameRequestedHandler(() => throw new InvalidOperationException("boom"));

        manager.Dispatch();
        manager.Dispatch();

        Assert.AreEqual(2, reported, "it stays registered and throws again, which is how it is diagnosed");
    }

    [TestMethod]
    public void EveryHandlerRunsOnTheCallingThread()
    {
        using var manager = new FakeFrameRequestManager();
        int expected = Environment.CurrentManagedThreadId;
        int seen = 0;

        manager.AddFrameRequestedHandler(() => seen = Environment.CurrentManagedThreadId);

        manager.Dispatch();

        Assert.AreEqual(expected, seen, "a fake has no thread of its own to marshal from");
    }

    [TestMethod]
    public void AFrameAskedForFromInsideAFrameIsNotDeliveredTwice()
    {
        using var manager = new FakeFrameRequestManager();
        int calls = 0;

        // A handler that opens a modal dialog hands control to a nested loop, and GTK and AppKit
        // both deliver frames from inside it. The handlers are already running for this frame.
        manager.AddFrameRequestedHandler(() =>
        {
            calls++;
            manager.Dispatch();
        });

        manager.Dispatch();

        Assert.AreEqual(1, calls, "a nested loop does not advance every registration twice");
    }

    [TestMethod]
    public void AForcedTickRunsEveryHandlerOnceInRegistrationOrder()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        using var manager = new FakeFrameRequestManager();
        var order = new List<int>();

        manager.AddFrameRequestedHandler(() => order.Add(1));
        manager.AddFrameRequestedHandler(() => order.Add(2));

        manager.ForceTick();

        CollectionAssert.AreEqual(new[] { 1, 2 }, order.ToArray(), "one call is one dispatch of each handler");
        Assert.AreEqual(0, manager.Frames, "and it is not a frame the display announced");

        manager.ForceTick();

        CollectionAssert.AreEqual(
            new[] { 1, 2, 1, 2 },
            order.ToArray(),
            "a second call is a second tick rather than a repeat of the first");
        Assert.AreEqual(0, manager.Frames);
    }

    [TestMethod]
    public void AForcedTickFromInsideADispatchThrowsRatherThanRecursing()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        using var manager = new FakeFrameRequestManager();
        int calls = 0;
        Exception? thrown = null;

        manager.AddFrameRequestedHandler(() =>
        {
            calls++;

            try
            {
                manager.ForceTick();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        });

        manager.ForceTick();

        Assert.AreEqual(1, calls, "the dispatch already running is not entered a second time");
        Assert.IsNotNull(thrown, "a forced tick does not nest");
        Assert.IsInstanceOfType<InvalidOperationException>(thrown);
        StringAssert.Contains(thrown.Message, "does not nest");
    }

    [TestMethod]
    public void AForcedTickOffTheUiThreadThrowsAndRunsNothing()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        using var manager = new FakeFrameRequestManager();
        int calls = 0;
        Exception? thrown = null;

        manager.AddFrameRequestedHandler(() => calls++);

        var thread = new Thread(() =>
        {
            try
            {
                manager.ForceTick();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        });

        thread.Start();

        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "the foreign thread returned");
        Assert.AreEqual(0, calls, "no handler ran on a thread that cannot paint");
        Assert.IsNotNull(thrown);
        Assert.IsInstanceOfType<InvalidOperationException>(thrown);
        StringAssert.Contains(thrown.Message, "UI thread", "the message names the rule it broke");
    }

    [TestMethod]
    public void AForcedTickWithNoApplicationThrowsRatherThanTrustingTheCaller()
    {
        using var manager = new FakeFrameRequestManager();
        Exception? thrown = null;

        try
        {
            manager.ForceTick();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        Assert.IsNotNull(thrown, "with no application there is no UI thread to own");
        Assert.IsInstanceOfType<InvalidOperationException>(thrown);
        StringAssert.Contains(thrown.Message, "no application");
    }

    [TestMethod]
    public void AForcedTickWithNoHandlersDoesNothing()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        using var manager = new FakeFrameRequestManager();

        manager.ForceTick();

        Assert.AreEqual(0, manager.Registrations);
        Assert.AreEqual(0, manager.Attaches, "a forced tick attaches no facility of its own");
        Assert.AreEqual(0, manager.Frames);
    }

    [TestMethod]
    public void AForcedTickAndARealTickEachDeliverOnceWhicheverComesFirst()
    {
        using var application = new Application(new HeadlessApplicationBackend());
        using var manager = new FakeFrameRequestManager();
        int calls = 0;

        manager.AddFrameRequestedHandler(() => calls++);

        manager.ForceTick();
        manager.Dispatch();

        Assert.AreEqual(2, calls, "a forced tick followed by a frame is two ticks, not one and not three");

        manager.Dispatch();
        manager.ForceTick();

        Assert.AreEqual(4, calls, "and a frame followed by a forced tick is two more: neither replaces the other");
        Assert.AreEqual(2, manager.Frames, "the display's own frames are still the only frames counted");
        Assert.AreEqual(1, manager.Registrations, "and both went through one registration");
        Assert.IsTrue(manager.IsAttached, "the facility was left attached by the forced ticks");
        Assert.AreEqual(1, manager.Attaches);
    }
}