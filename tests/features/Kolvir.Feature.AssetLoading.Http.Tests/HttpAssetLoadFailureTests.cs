using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// What a caller hears when the request did not produce an image: a status, a transport failure, and
/// the shared case where one failed request answers every handle over it.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Http")]
public sealed class HttpAssetLoadFailureTests : HttpAssetLoadingTestBase
{
    [TestMethod]
    public async Task ANonSuccessStatusFailsTheCallerRatherThanLeavingItWaiting()
    {
        var handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.NotFound };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);

        Task<ImageData> task = Load(provider, "https://example.test/missing.png");

        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await task);
        Assert.AreEqual(1, handler.Count);
    }

    [TestMethod]
    public async Task BothHandlesOverTheSameUriHearTheFailureOfTheirOwnRequest()
    {
        var options = new HttpAssetTransportOptions { MaxConcurrentRequests = 1, MaxConcurrentRequestsPerHost = 1 };
        var handler = new FakeHttpMessageHandler
        {
            RespondAutomatically = false,
            StatusCode = HttpStatusCode.ServiceUnavailable,
        };

        using ServiceProvider provider = CreateProvider(options, handler);

        Task<ImageData> first = Load(provider, "https://example.test/logo.png");
        Task<ImageData> second = Load(provider, "https://example.test/logo.png");

        await handler.WaitForCountAsync(1);

        Assert.AreEqual(1, handler.Count, "one slot, so the second handle is queued behind the first rather than sharing it");

        handler.Respond(0);
        await handler.WaitForCountAsync(2);

        handler.Respond(1);

        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await first);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await second);
        Assert.AreEqual(2, handler.Count, "each handle asked, and each heard the failure of the request it owned");
    }

    [TestMethod]
    public async Task ATransportFailureFailsTheCallerWithTheReason()
    {
        var handler = new FakeHttpMessageHandler { SendError = new HttpRequestException("the host is unreachable") };
        using ServiceProvider provider = CreateProvider(new HttpAssetTransportOptions(), handler);

        Task<ImageData> task = Load(provider, "https://offline.test/logo.png");

        await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await task);
    }

    [TestMethod]
    public async Task ARequestThatOutlivesItsTimeoutFailsTheCallerWithATimeout()
    {
        // The deadline cannot be a tick any more: the send is started on a pool thread rather than
        // issued inline, so a deadline that short fires before the request exists and the assertions
        // below would be about a request that was never made. Two seconds is long enough for the work
        // item to run on any machine the suite runs on, and short enough that a test that has to wait
        // for a real deadline stays a test rather than a timeout.
        var options = new HttpAssetTransportOptions { Timeout = TimeSpan.FromSeconds(2) };
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(options, handler);

        Task<ImageData> task = Load(provider, "https://slow.test/logo.png");

        await handler.WaitForCountAsync(1);

        await Assert.ThrowsExactlyAsync<TimeoutException>(async () => await task);
        Assert.IsTrue(
            handler.Requests[0].Token.IsCancellationRequested,
            "the deadline cancels the request itself rather than only the caller's wait");
        Assert.AreEqual(
            0,
            Transport(provider).InFlightSlotCount,
            "a request that timed out gives its slot back like any other ending");
    }

    [TestMethod]
    public async Task ABodyThatStallsPastTheDeadlineFailsTheDecodeRatherThanHanging()
    {
        // The body is read by the decoder, after FetchAsync has returned, so this is the one path where a
        // deadline left on the request's own token would cover nothing: the request completed, the body
        // never arrives, and the decode would block for ever (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D3
        // and risk 3). The wait is the deadline's own - the test asserts the exception, not an interval.
        var options = new HttpAssetTransportOptions { Timeout = TimeSpan.FromMilliseconds(200) };
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        using ServiceProvider provider = CreateProvider(options, handler);
        var body = new StallingStream();

        Task<ImageData> task = Load(provider, "https://slow.test/dribble.png");

        await handler.WaitForCountAsync(1);
        handler.RespondWith(0, new StreamContent(body));

        await Assert.ThrowsExactlyAsync<TimeoutException>(async () => await task);
        Assert.IsTrue(body.IsClosed, "the deadline closed the body instead of waiting on the read it was blocked in");
        Assert.AreEqual(0, Transport(provider).InFlightSlotCount, "and the slot came back");
    }
}
