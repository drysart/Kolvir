using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// One handle, one request: what two controls asking for the same URI cost, and what cancelling one of
/// them does to the other (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D7 and D8).
/// </summary>
/// <remarks>
/// <para>
/// <b>This file is the cost, asserted.</b> Before the split one URI in flight was fetched once and every
/// handle attached; a stream cannot be shared, because a stream has a position and two decoders over it
/// would interleave. So two handles are two requests, two bodies and two decodes, and the tests here
/// assert the requests rather than merely that both loads succeeded - the number is the contract.
/// </para>
/// <para>
/// Two of the old sharing assertions are gone with the situation that produced them: "an earlier handle
/// leaving does not abort a request another handle is waiting on" and "the last handle aborts the
/// underlying request". Neither can arise when no request has two handles. What replaces them asserts
/// the stronger property the split actually buys: one handle's cancellation cannot reach another's
/// request at all.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetLoadConcurrencyTests : HttpAssetLoadingTestBase
{
    private const string Uri = "https://example.test/logo.png";

    [TestMethod]
    public async Task TwoHandlesOnOneUriMakeTwoRequestsAndTwoIndependentDecodes()
    {
        var handler = new FakeHttpMessageHandler();
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);

        Task<ImageData> first = Load(provider, Uri);
        Task<ImageData> second = Load(provider, Uri);

        ImageData firstImage = await first;
        ImageData secondImage = await second;

        Assert.AreEqual(
            2,
            handler.Count,
            "a stream has a position and two decoders over one would interleave, so the second handle is a " +
            "second request - the cost the split records rather than hides (D7)");
        Assert.AreEqual(2, handler.Requests.Count(request => request.Uri!.AbsoluteUri == Uri), "both of them for this URI");
        Assert.AreEqual(2f, firstImage.NaturalSize.Width, "and each produced a real image");
        Assert.AreEqual(2f, secondImage.NaturalSize.Width);
        Assert.AreNotSame(firstImage, secondImage, "two requests, two bodies, two decoded values");
    }

    [TestMethod]
    public async Task TwoHandlesOnOneUriEachOccupyTheirOwnSlot()
    {
        var options = new HttpAssetTransportOptions { MaxConcurrentRequests = 2, MaxConcurrentRequestsPerHost = 2 };
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(options, handler);

        Task<ImageData> first = Load(provider, Uri);
        Task<ImageData> second = Load(provider, Uri);

        await handler.WaitForCountAsync(2);

        Assert.AreEqual(2, handler.Count, "each handle is a request");
        Assert.AreEqual(2, Transport(provider).InFlightSlotCount, "and each request owns a slot of its own (D8)");

        handler.RespondToEverything();

        await first;
        await second;

        Assert.AreEqual(0, Transport(provider).InFlightSlotCount, "both slots come back when their content is done");
    }

    [TestMethod]
    public async Task CancellingOneHandleLeavesTheOthersRequestRunning()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        // Waited for one at a time: a send is started on a pool thread, so two loads submitted back to
        // back can reach the transport in either order. This test is about which request belongs to which
        // handle, so the order is established rather than hoped for.
        Task<ImageData> first = Load(provider, Uri, firstCancellation.Token);

        await handler.WaitForCountAsync(1);

        Task<ImageData> second = Load(provider, Uri, secondCancellation.Token);

        await handler.WaitForCountAsync(2);

        Assert.AreEqual(2, handler.Count, "two handles, two requests");

        firstCancellation.Cancel();

        Assert.IsTrue(first.IsCanceled, "the caller that cancelled is answered at cancellation time");
        Assert.IsTrue(
            handler.Requests[0].Token.IsCancellationRequested,
            "and the request it owned is aborted, because no other handle shares it");
        Assert.IsFalse(
            handler.Requests[1].Token.IsCancellationRequested,
            "the other handle's request is untouched, which is the hazard the old shared fetch had to manage and this one cannot have");
        Assert.IsFalse(second.IsCompleted);

        handler.Respond(1);

        ImageData image = await second;

        Assert.IsTrue(image.NaturalSize.Width > 0f, "the handle that stayed gets its image");
    }

    [TestMethod]
    public async Task APerHostLimitOfOneQueuesTheSecondRequestForTheSameUri()
    {
        var options = new HttpAssetTransportOptions { MaxConcurrentRequests = 10, MaxConcurrentRequestsPerHost = 1 };
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(options, handler);

        Task<ImageData> first = Load(provider, Uri);
        Task<ImageData> second = Load(provider, Uri);

        await handler.WaitForCountAsync(1);

        Assert.AreEqual(1, handler.Count, "a duplicate is a request, so the per-host limit queues it instead of sharing it");
        Assert.IsFalse(second.IsCompleted);

        handler.Respond(0);
        await handler.WaitForCountAsync(2);

        Assert.AreEqual(Uri, handler.Requests[1].Uri!.AbsoluteUri, "the freed slot starts the queued duplicate");

        handler.RespondAutomatically = true;
        handler.Respond(1);

        ImageData firstImage = await first;
        ImageData secondImage = await second;

        Assert.AreEqual(2, handler.Count, "exactly two requests for two handles, and no more");
        Assert.AreNotSame(firstImage, secondImage);
    }
}
