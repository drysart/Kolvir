using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// Stage 1 of the HTTP cache plan: one in-flight request per cacheable URI, shared by every consumer
/// with its own reader, and cancellation ref-counted across those consumers.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetLoadSharingTests : HttpAssetLoadingTestBase
{
    private const string Uri = "https://example.test/shared.png";

    [TestMethod]
    public async Task TwoHandlesOnOneCacheableUriMakeOneRequestAndReadTheSameBytes()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        byte[] bytes = CreateBody(1024);
        var body = new GatedStream(bytes, 128);

        IAssetFetch firstFetch = Fetch(provider, Uri);
        Task<AssetContent> firstTask = firstFetch.FetchAsync(CancellationToken.None);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body), Cacheable);
        AssetContent first = await firstTask;
        await body.FirstReadCompleted;

        IAssetFetch secondFetch = Fetch(provider, Uri);
        AssetContent second = await secondFetch.FetchAsync(CancellationToken.None);

        Assert.AreEqual(1, handler.Count, "the second handle joins the in-flight cacheable fetch");
        Assert.AreNotSame(first.Stream, second.Stream, "each consumer reads its own stream");

        byte[] firstHead = new byte[128];
        await first.Stream.ReadExactlyAsync(firstHead.AsMemory());

        body.Release();

        byte[] firstAll = [.. firstHead, .. await ReadToEndAsync(first.Stream)];
        byte[] secondAll = await ReadToEndAsync(second.Stream);

        CollectionAssert.AreEqual(bytes, firstAll, "the initiating consumer read the full body");
        CollectionAssert.AreEqual(bytes, secondAll, "the joiner read the same bytes independently");
        Assert.AreEqual(
            0,
            Transport(provider).InFlightSlotCount,
            "the one shared slot comes back when the body has been fully read, not per content");

        first.Dispose();
        second.Dispose();
    }

    [TestMethod]
    public async Task OneConsumerCancellingLeavesTheOtherToComplete()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        byte[] bytes = CreateBody(1024);
        var body = new GatedStream(bytes, 64);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        IAssetFetch firstFetch = Fetch(provider, Uri);
        Task<AssetContent> firstTask = firstFetch.FetchAsync(firstCancellation.Token);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body), Cacheable);
        AssetContent first = await firstTask;
        await body.FirstReadCompleted;

        IAssetFetch secondFetch = Fetch(provider, Uri);
        AssetContent second = await secondFetch.FetchAsync(secondCancellation.Token);

        Assert.AreEqual(1, handler.Count, "both consumers share the one request");

        firstCancellation.Cancel();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await first.Stream.ReadExactlyAsync(new byte[16].AsMemory()));
        Assert.IsFalse(
            handler.Requests[0].Token.IsCancellationRequested,
            "one consumer cancelling leaves the shared request running for the other");
        Assert.IsFalse(body.IsClosed, "and leaves the body open");

        body.Release();

        byte[] secondAll = await ReadToEndAsync(second.Stream, secondCancellation.Token);

        CollectionAssert.AreEqual(bytes, secondAll, "the consumer that stayed read the complete body");
        Assert.AreEqual(1, handler.Count, "still one request");

        first.Dispose();
        second.Dispose();
    }

    [TestMethod]
    public async Task LastConsumerCancellingAbortsTheRequestAndClosesTheBody()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        byte[] bytes = CreateBody(1024);
        var body = new GatedStream(bytes, 64);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        IAssetFetch firstFetch = Fetch(provider, Uri);
        Task<AssetContent> firstTask = firstFetch.FetchAsync(firstCancellation.Token);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body), Cacheable);
        AssetContent first = await firstTask;
        await body.FirstReadCompleted;

        IAssetFetch secondFetch = Fetch(provider, Uri);
        AssetContent second = await secondFetch.FetchAsync(secondCancellation.Token);

        Assert.AreEqual(1, handler.Count);

        firstCancellation.Cancel();

        Assert.IsFalse(
            handler.Requests[0].Token.IsCancellationRequested,
            "the first cancellation must not abort the shared request");
        Assert.IsFalse(body.IsClosed, "or close the body while a consumer remains");

        secondCancellation.Cancel();

        Assert.IsTrue(
            body.LastReadToken.IsCancellationRequested,
            "the last consumer cancelling aborts the shared request's token");
        Assert.IsTrue(body.IsClosed, "and closes the body so the work stops");

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await second.Stream.ReadExactlyAsync(new byte[16].AsMemory()));

        first.Dispose();
        second.Dispose();
    }

    [TestMethod]
    public async Task AJoinerArrivingMidBodyReadsFromZero()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        byte[] bytes = CreateBody(1024);
        var body = new GatedStream(bytes, 64);

        IAssetFetch firstFetch = Fetch(provider, Uri);
        Task<AssetContent> firstTask = firstFetch.FetchAsync(CancellationToken.None);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body), Cacheable);
        AssetContent first = await firstTask;
        await body.FirstReadCompleted;

        IAssetFetch secondFetch = Fetch(provider, Uri);
        AssetContent second = await secondFetch.FetchAsync(CancellationToken.None);

        Assert.AreEqual(1, handler.Count, "the joiner arrives while the first body is still gated open");

        byte[] secondHead = new byte[64];
        await second.Stream.ReadExactlyAsync(secondHead.AsMemory());

        CollectionAssert.AreEqual(body.FirstBytes, secondHead, "the joiner starts at position 0");
        Assert.IsFalse(body.IsClosed, "and reads while the body is still arriving");

        body.Release();

        byte[] firstAll = await ReadToEndAsync(first.Stream);
        byte[] secondAll = [.. secondHead, .. await ReadToEndAsync(second.Stream)];

        CollectionAssert.AreEqual(bytes, firstAll);
        CollectionAssert.AreEqual(bytes, secondAll);
        Assert.AreEqual(1, handler.Count);

        first.Dispose();
        second.Dispose();
    }

    [TestMethod]
    [DataRow("no-store")]
    [DataRow("vary-star")]
    public async Task ANonShareableResponseKeepsOneRequestPerHandle(string kind)
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);
        byte[] bytes = CreateBody(256);

        IAssetFetch firstFetch = Fetch(provider, Uri);
        Task<AssetContent> firstTask = firstFetch.FetchAsync(CancellationToken.None);

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new ByteArrayContent(bytes), response =>
        {
            response.Headers.CacheControl = new CacheControlHeaderValue
            {
                MaxAge = TimeSpan.FromMinutes(1),
                NoStore = kind == "no-store",
            };

            if (kind == "vary-star")
            {
                response.Headers.Vary.Add("*");
            }
        });

        AssetContent first = await firstTask;

        IAssetFetch secondFetch = Fetch(provider, Uri);
        Task<AssetContent> secondTask = secondFetch.FetchAsync(CancellationToken.None);

        await handler.WaitForCountAsync(2);
        handler.Respond(1);

        AssetContent second = await secondTask;

        Assert.AreEqual(
            2,
            handler.Count,
            "a no-store or Vary: * response is not shared and keeps today's per-handle requests");

        first.Dispose();
        second.Dispose();
    }

    private static Action<HttpResponseMessage> Cacheable => response =>
        response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(1) };

    private static IAssetFetch Fetch(IServiceProvider provider, string uri)
    {
        Assert.IsTrue(Transport(provider).TryCreateFetch(uri, out IAssetFetch? fetch));

        return fetch!;
    }

    private static byte[] CreateBody(int length)
    {
        var bytes = new byte[length];

        for (int index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)((index * 31) + 7);
        }

        return bytes;
    }

    private static async Task<byte[]> ReadToEndAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        byte[] buffer = new byte[256];
        int read;

        while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            copy.Write(buffer, 0, read);
        }

        return copy.ToArray();
    }
}
