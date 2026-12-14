using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// The memory and ownership rules: the transport keeps no request after it ends, the bytes outlive
/// neither the decode nor the handle that asked for them, and the body is closed exactly when it should
/// be (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D4, D7 and D8).
/// </summary>
/// <remarks>
/// <para>
/// The suite asserts what the transport is still holding rather than what the garbage collector has
/// already freed. A <see cref="WeakReference"/> plus a forced collection is the only test that could
/// observe the bytes themselves, and it is exactly the test that goes flaky in a debug build - which
/// would be worse than none. What is asserted instead is the structural fact that replaced the old "a
/// completed fetch leaves no bytes behind": with no shared fetch and no in-flight table there is nothing
/// to hold, so the transport's slot count is the whole answer.
/// </para>
/// <para>
/// The body-closing tests are here because a stream that is never closed is a stuck connection rather
/// than a wrong value, and nothing else would notice.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetLoadMemoryTests : HttpAssetLoadingTestBase
{
    private const string Uri = "https://example.test/logo.png";

    [TestMethod]
    public async Task ARequestStopsCountingTheMomentItsContentLeavesTheTransport()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);

        Task<ImageData> task = Load(provider, Uri);

        Assert.AreEqual(1, Transport(provider).InFlightSlotCount, "the request is counted while it runs");

        await handler.WaitForCountAsync(1);
        handler.Respond(0);
        await task;

        Assert.AreEqual(
            0,
            Transport(provider).InFlightSlotCount,
            "nothing is left behind for a later caller: there is no map to leave it in, and the slot came back at the handover");
    }

    [TestMethod]
    public async Task ASecondLoadOfTheSameUriMakesASecondRequest()
    {
        var handler = new FakeHttpMessageHandler();
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);

        await Load(provider, Uri);
        await Load(provider, Uri);

        Assert.AreEqual(
            2,
            handler.Count,
            "there is no cache and no sharing, so the second load is a request rather than a cache hit");
    }

    [TestMethod]
    public async Task TheBodyIsClosedWhenTheDecodeReturns()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        var body = new RecordingStream(TestPng.Bytes);

        Task<ImageData> task = Load(provider, Uri);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body));

        ImageData image = await task;

        Assert.AreEqual(2f, image.NaturalSize.Width, "the decode read the body");
        Assert.AreEqual(1, body.DisposeCount, "and the loader's using closed it exactly once, because the decoder did not detach");
    }

    [TestMethod]
    public async Task TheTransportHoldsNothingAfterARequestFails()
    {
        var handler = new FakeHttpMessageHandler { Body = "not an image at all"u8.ToArray() };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);

        // The body arrives, so the request ends, and the decode fails - which is the path where the
        // content is disposed by the loader's using rather than by a decode that finished.
        await Assert.ThrowsExactlyAsync<ImageFormatException>(async () => await Load(provider, Uri));

        Assert.AreEqual(0, Transport(provider).InFlightSlotCount, "nothing is left counting");
    }
}
