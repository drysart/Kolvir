using Kolvir.Backend.Headless;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// When the manager walks, and - more to the point - when it does not: a change that cannot alter what
/// may start is not a reason to scan the queue, and a burst of notifications from other threads is
/// read once rather than once each (dev-docs/ASSET-LOADING.md section 3.7,
/// dev-docs/ASSET-MANAGER-PLAN.md M3).
/// </summary>
/// <remarks>
/// The walks are counted through <see cref="FakeAssetLoader{TResult}.CanLoadNowReads"/>, because a
/// gate read is what a walk costs the queue: one read per queued request per pass, so an unchanged
/// count is a walk that did not happen rather than one that happened quickly.
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading")]
public sealed class AssetLoadWalkTests : AssetLoadingTestBase
{
    [TestMethod]
    public void APriorityChangeDoesNotWalk()
    {
        IAssetLoadManager manager = CreateManager();

        var first = new FakeAssetLoader<string>(AssetLoadPriority.Background, canLoadNow: false);
        var second = new FakeAssetLoader<string>(AssetLoadPriority.Background, canLoadNow: false);

        manager.LoadAsync(first, null, CancellationToken.None);
        manager.LoadAsync(second, null, CancellationToken.None);

        // Both gates stayed shut, so the walks that got them here settled the queue: nothing queued
        // can start, and a reorder touches no gate.
        first.CanLoadNowReads = 0;
        second.CanLoadNowReads = 0;

        second.SetPriority(AssetLoadPriority.Visible);
        first.SetPriority(AssetLoadPriority.Visible);

        Assert.AreEqual(0, first.CanLoadNowReads, "a reorder changes which request starts next, not whether any can");
        Assert.AreEqual(0, second.CanLoadNowReads);
        Assert.AreEqual(0, first.LoadCount);
        Assert.AreEqual(0, second.LoadCount);

        IReadOnlyList<AssetLoadSnapshot> snapshot = manager.Snapshot();

        Assert.AreSame(first, snapshot[0].Loader, "the order the reorder produced is the order the next walk reads");
        Assert.AreSame(second, snapshot[1].Loader, "and equal priorities still fall back to submission order");
    }

    [TestMethod]
    public void APriorityChangeDoesNotLoseASettledQueueItsNextStart()
    {
        IAssetLoadManager manager = CreateManager();

        var vetoed = new FakeAssetLoader<string>(AssetLoadPriority.Background, canLoadNow: false);

        manager.LoadAsync(vetoed, null, CancellationToken.None);

        // The gate opens without a notification, which is the state the previous walk left behind, and
        // then a reorder happens. The walk the reorder does not perform is not one the queue needed:
        // the notification that follows is what starts the request.
        vetoed.CanLoadNow = true;
        vetoed.SetPriority(AssetLoadPriority.Visible);

        Assert.AreEqual(0, vetoed.LoadCount, "nothing opened a gate as far as the manager was told");

        vetoed.SetCanLoadNow(true);

        Assert.AreEqual(1, vetoed.LoadCount, "and the notification that does arrive still starts it");
    }

    [TestMethod]
    public void ABurstOfNotificationsFromAnotherThreadIsReadOnce()
    {
        var backend = new HeadlessApplicationBackend();
        using var application = new Application(backend);

        IAssetLoadManager manager = CreateManager();

        var first = new FakeAssetLoader<string>(canLoadNow: false);
        var second = new FakeAssetLoader<string>(canLoadNow: false);

        manager.LoadAsync(first, null, CancellationToken.None);
        manager.LoadAsync(second, null, CancellationToken.None);

        first.CanLoadNowReads = 0;
        second.CanLoadNowReads = 0;

        // Both gates close from other threads. Each notification is one post, and one walk over the
        // two queued requests is two reads, so two walks would be four.
        OnAnotherThread(() => first.SetCanLoadNow(false));
        OnAnotherThread(() => second.SetCanLoadNow(false));

        backend.DrainPending();

        Assert.AreEqual(
            3,
            first.CanLoadNowReads + second.CanLoadNowReads,
            "one read per notification to index it, plus one asking the head of the queue after the index is " +
            "exhausted - where a walk per notification would have been two reads each");

        CollectionAssert.AreEqual(
            new[] { AssetLoadPhase.Queued, AssetLoadPhase.Queued },
            manager.Snapshot().Select(snapshot => snapshot.Phase).ToArray(),
            "and every gate is still shut");
    }

    [TestMethod]
    public void AHundredGateNotificationsInOneTurnCostOneWalk()
    {
        var backend = new HeadlessApplicationBackend();
        using var application = new Application(backend);

        IAssetLoadManager manager = CreateManager();
        var loaders = new List<FakeAssetLoader<string>>();

        // This is the shape the transport produces: one freed slot admits one start, and every handle
        // waiting on that host is told its gate may have opened.
        for (int index = 0; index < 100; index++)
        {
            var loader = new FakeAssetLoader<string>(canLoadNow: false);
            loaders.Add(loader);
            manager.LoadAsync(loader, null, CancellationToken.None);
        }

        foreach (FakeAssetLoader<string> loader in loaders)
        {
            loader.CanLoadNowReads = 0;
        }

        foreach (FakeAssetLoader<string> loader in loaders)
        {
            loader.SetCanLoadNow(false);
        }

        backend.DrainPending();

        // One read per notification to index it, plus one asking the head of the queue once the index is
        // exhausted - 101 here, where a walk per notification would have been ~100 reads for each of the
        // hundred notifications. The bound is what matters: it says the cost is per notification rather
        // than per notification times the queue.
        Assert.AreEqual(
            101,
            loaders.Sum(loader => loader.CanLoadNowReads),
            "a hundred notifications cost a hundred reads plus one, not ten thousand");
        Assert.AreEqual(0, loaders.Sum(loader => loader.LoadCount), "and every gate is still shut");
    }

    /// <summary>Runs an action on a thread that is not this one, and waits for it to finish.</summary>
    /// <param name="action">What a factory would do from the thread that finished a fetch.</param>
    private static void OnAnotherThread(Action action) => Task.Run(action).GetAwaiter().GetResult();
}
