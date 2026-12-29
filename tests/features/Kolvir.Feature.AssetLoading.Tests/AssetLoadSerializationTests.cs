namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// Hosts with no <see cref="Application"/>: there is no UI thread to marshal a loader's callback onto,
/// and the manager's lock is what keeps a callback arriving on another thread from touching the queue
/// while the caller's own call is in the middle of it.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading")]
public sealed class AssetLoadSerializationTests : AssetLoadingTestBase
{
    [TestMethod]
    public void ANotificationFromAnotherThreadWaitsForTheManagerCallInProgress()
    {
        IAssetLoadManager manager = CreateManager();
        var queued = new FakeAssetLoader<string>(canLoadNow: false);
        _ = manager.LoadAsync(queued, null, CancellationToken.None);
        Assert.AreEqual(0, queued.LoadCount, "the gate is shut, so the request is queued");

        using var go = new ManualResetEventSlim();
        using var notificationFinished = new ManualResetEventSlim();
        var background = new Thread(() =>
        {
            go.Wait();
            queued.SetCanLoadNow(true);
            notificationFinished.Set();
        })
        {
            IsBackground = true,
        };
        background.Start();

        var blocker = new FakeAssetLoader<string>(canLoadNow: true);
        blocker.OnCanLoadNowRead = () =>
        {
            // Only the first read, the one LoadAsync makes before walking.
            blocker.OnCanLoadNowRead = null;
            go.Set();

            // Without serialization the notification walks the queue on the background thread while
            // this call is still inside LoadAsync, mutating the list the walk is reading.
            Assert.IsFalse(
                notificationFinished.Wait(TimeSpan.FromMilliseconds(300)),
                "a notification from another thread must wait for the manager call in progress");
        };

        _ = manager.LoadAsync(blocker, null, CancellationToken.None);

        Assert.IsTrue(background.Join(TimeSpan.FromSeconds(5)), "the notification thread finished");
        Assert.IsTrue(notificationFinished.IsSet, "and the notification ran once the call returned");
        Assert.AreEqual(1, blocker.LoadCount, "the blocker started");
        Assert.AreEqual(1, queued.LoadCount, "and the opened gate admitted the queued load");
    }
}
