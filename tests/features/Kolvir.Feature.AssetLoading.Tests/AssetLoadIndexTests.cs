using Kolvir.Backend.Headless;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// The index of what may start: what keeps a request in it, what takes it out, and what the walk does
/// when the index and the gates disagree (dev-docs/ASSET-MANAGER-PLAN.md, M4).
/// </summary>
/// <remarks>
/// The property under test is not "the queue is ordered" - the ordering suites cover that - but that a
/// walk which can start nothing costs one read instead of a pass, and that the derived state cannot
/// outlive the request it describes.
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading")]
public sealed class AssetLoadIndexTests : AssetLoadingTestBase
{
    [TestMethod]
    public void AGateThatOpensWithoutANotificationStartsWhenItIsTheHead()
    {
        IAssetLoadManager manager = CreateManager();

        var head = new FakeAssetLoader<string>(canLoadNow: false);
        manager.LoadAsync(head, null, CancellationToken.None);

        // No notification, so the index never heard about it: the head of the queue is the backstop.
        head.CanLoadNow = true;

        var second = new FakeAssetLoader<string>(canLoadNow: false);
        manager.LoadAsync(second, null, CancellationToken.None);

        Assert.AreEqual(1, head.LoadCount, "the head of the queue is asked directly when the index is empty");
        Assert.AreEqual(0, second.LoadCount, "and the request behind it is still queued");
    }

    [TestMethod]
    public void AGateThatOpensSilentlyBehindAClosedHeadWaitsForTheNextWalk()
    {
        IAssetLoadManager manager = CreateManager();

        var head = new FakeAssetLoader<string>(canLoadNow: false);
        var hidden = new FakeAssetLoader<string>(canLoadNow: false);

        manager.LoadAsync(head, null, CancellationToken.None);
        manager.LoadAsync(hidden, null, CancellationToken.None);

        hidden.CanLoadNow = true;

        manager.LoadAsync(new FakeAssetLoader<string>(canLoadNow: false), null, CancellationToken.None);

        Assert.AreEqual(0, head.LoadCount);
        Assert.AreEqual(
            0,
            hidden.LoadCount,
            "the documented limit of the head backstop: a silent opening that is not the head waits for the next walk");

        hidden.SetCanLoadNow(true);

        Assert.AreEqual(1, hidden.LoadCount, "and the notification that does arrive starts it");
    }

    [TestMethod]
    public void AStaleEntryIsDroppedAndTheNextStartableRequestStarts()
    {
        var backend = new HeadlessApplicationBackend();
        using var application = new Application(backend);

        IAssetLoadManager manager = CreateManager();

        var stale = new FakeAssetLoader<string>(AssetLoadPriority.Visible, canLoadNow: false);
        var behind = new FakeAssetLoader<string>(AssetLoadPriority.Background, canLoadNow: false);

        manager.LoadAsync(stale, null, CancellationToken.None);
        manager.LoadAsync(behind, null, CancellationToken.None);

        // Both gates open in one turn, so both are indexed and neither has started yet.
        stale.SetCanLoadNow(true);
        behind.SetCanLoadNow(true);

        // Then the top one closes again without saying so. The index still lists it, because the index is
        // a record of what was said rather than of what is true.
        stale.CanLoadNow = false;

        backend.DrainPending();

        Assert.AreEqual(0, stale.LoadCount, "the stale entry was not trusted");
        Assert.AreEqual(1, behind.LoadCount, "and the walk carried on to the next thing that could start");

        IReadOnlyList<AssetLoadSnapshot> snapshot = manager.Snapshot();

        Assert.AreEqual(2, snapshot.Count, "both are still held: one running, one queued");
        Assert.AreEqual(AssetLoadPhase.Queued, snapshot[0].Phase);
        Assert.IsFalse(snapshot[0].CanLoadNow);
    }

    [TestMethod]
    public void AStartedRequestIsNotStartedTwiceAndACancelledOneNeverStarts()
    {
        IAssetLoadManager manager = CreateManager();

        var running = new FakeAssetLoader<string>();
        var queued = new FakeAssetLoader<string>(canLoadNow: false);

        using var cancellation = new CancellationTokenSource();
        manager.LoadAsync(running, null, CancellationToken.None);
        Task<string> cancelled = manager.LoadAsync(queued, null, cancellation.Token);

        Assert.AreEqual(1, running.LoadCount);

        cancellation.Cancel();

        Assert.IsTrue(cancelled.IsCanceled, "a queued cancellation is answered without starting anything");

        // The walk that follows finds neither of them in the index: one left it by starting, the other by
        // being cancelled, and a request in neither structure cannot be started again.
        manager.LoadAsync(new FakeAssetLoader<string>(canLoadNow: false), null, CancellationToken.None);

        Assert.AreEqual(1, running.LoadCount, "the running request was not started a second time");
        Assert.AreEqual(0, queued.LoadCount, "and the cancelled one never reached its loader");
        Assert.AreEqual(1, manager.Snapshot().Count(snapshot => ReferenceEquals(snapshot.Loader, running)));
    }
}
