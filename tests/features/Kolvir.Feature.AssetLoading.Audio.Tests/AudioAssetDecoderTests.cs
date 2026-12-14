using System.Net;
using Kolvir.Feature.AssetLoading.Http;
using Kolvir.Feature.AssetLoading.Imaging;
using Kolvir.Feature.Audio;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Audio.Tests;

/// <summary>
/// The audio decoder over the seam: what a clip does and does not take from the transport, and which
/// half closes the stream (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D10 and the stage 1 criteria).
/// </summary>
/// <remarks>
/// <para>
/// <b>Every test here is about ownership.</b> Every clip streams, so the decoder detaches the content
/// and the clip closes the body on disposal. Getting that backwards is a stuck connection, which is
/// why a body that counts its own disposals is the witness.
/// </para>
/// <para>
/// The bytes are a WAV and an MP3 - two formats with different decoders and the same ownership rule.
/// Nothing is played on a device: the engine is the manual one over no platform.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading.Audio")]
public sealed class AudioAssetDecoderTests : AudioAssetLoadingTestBase
{
    private const string WavUri = "https://example.test/beep.wav";
    private const string Mp3Uri = "https://example.test/tune.mp3";

    [TestMethod]
    public async Task AWavBecomesAStreamedClipWhoseBodyStaysOpenUntilTheClipIsDisposed()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        IAudioEngine engine = CreateEngine();
        using ServiceProvider provider = CreateProvider(engine, new HttpAssetTransportOptions(), handler);
        var body = new RecordingStream(AudioFixtures.Wav(samples: 200));

        Task<AudioClip> load = Load(provider, WavUri);

        await handler.WaitForCountAsync(1);
        handler.Requests[0].Respond(HttpStatusCode.OK, new StreamContent(body));

        AudioClip clip = await load;

        try
        {
            Assert.AreEqual("WAV", clip.Codec);
            Assert.AreEqual(TimeSpan.FromSeconds(200d / 8000), clip.Duration);
            Assert.IsTrue(body.IsOpen, "the clip owns the body now, because every clip streams");
            Assert.AreEqual(0, body.DisposeCount);
        }
        finally
        {
            clip.Dispose();
        }

        Assert.AreEqual(1, body.DisposeCount, "disposing the clip closes the body exactly once");
    }

    [TestMethod]
    public async Task AMp3BecomesAStreamedClipWhoseBodyIsStillOpenWhenTheLoadReturns()
    {
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        IAudioEngine engine = CreateEngine();
        using ServiceProvider provider = CreateProvider(engine, new HttpAssetTransportOptions(), handler);
        var body = new RecordingStream(AudioFixtures.Mp3());

        Task<AudioClip> load = Load(provider, Mp3Uri);

        await handler.WaitForCountAsync(1);
        handler.Requests[0].Respond(HttpStatusCode.OK, new StreamContent(body));

        AudioClip clip = await load;

        try
        {
            Assert.AreEqual("MP3", clip.Codec);
            Assert.IsTrue(body.IsOpen, "the clip owns the stream now, and nothing closed it on the way out");
            Assert.AreEqual(0, body.DisposeCount);
        }
        finally
        {
            clip.Dispose();
        }

        Assert.AreEqual(1, body.DisposeCount, "disposing the clip closes the body exactly once");
    }

    [TestMethod]
    public async Task AStreamedClipStillRefusesASecondVoice()
    {
        // The audio package's own rule, reasserted through the asset path: a decoder has one position, so
        // a streamed clip has one voice at a time. Reaching it through the manager must not have relaxed it.
        var handler = new FakeHttpMessageHandler { Body = AudioFixtures.Mp3() };
        IAudioEngine engine = CreateEngine();
        using ServiceProvider provider = CreateProvider(engine, new HttpAssetTransportOptions(), handler);

        using AudioClip clip = await Load(provider, Mp3Uri);
        using Voice first = clip.Start();

        Assert.ThrowsExactly<InvalidOperationException>(
            () => clip.Start(),
            "a streamed clip that already has a voice is read twice if a second one is allowed");
    }

    [TestMethod]
    public async Task CancellingBeforeTheFirstBytesAnswersCancelledAndLeavesNothingOpen()
    {
        var options = new HttpAssetTransportOptions { MaxConcurrentRequests = 1, MaxConcurrentRequestsPerHost = 1 };
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        IAudioEngine engine = CreateEngine();
        using ServiceProvider provider = CreateProvider(engine, options, handler);
        using var cancellation = new CancellationTokenSource();

        Task<AudioClip> load = Load(provider, Mp3Uri, cancellation.Token);

        await handler.WaitForCountAsync(1);

        Assert.AreEqual(1, handler.Count, "the request was started");

        cancellation.Cancel();

        Assert.IsTrue(load.IsCanceled, "the caller is answered at cancellation time, whatever the transport does next");
        Assert.IsTrue(handler.Requests[0].Token.IsCancellationRequested, "and the request itself was aborted");
        Assert.AreEqual(1, handler.Count, "no body ever arrived, so nothing was opened to leak");

        // The slot the aborted request took is what the next load needs, and the release is what tells the
        // manager to walk again - so this completing at all is the evidence that nothing stayed occupied.
        handler.RespondAutomatically = true;
        handler.Body = AudioFixtures.Wav(samples: 200);

        using AudioClip next = await Load(provider, WavUri);

        Assert.AreEqual("WAV", next.Codec, "the transport is usable again, at the same limit of one");
        Assert.AreEqual(2, handler.Count);
    }

    [TestMethod]
    public async Task AFormatThatWillNotOpenLeavesNothingOpen()
    {
        // OpenAsync throws after reading the prefix, and its own contract says the stream is still the
        // caller's when that happens - so the content owns it and the loader's using must close it. This is
        // the failing half of D4: a decoder that cannot finish must not leave a connection behind.
        var handler = new FakeHttpMessageHandler { RespondAutomatically = false };
        IAudioEngine engine = CreateEngine();
        using ServiceProvider provider = CreateProvider(engine, new HttpAssetTransportOptions(), handler);
        var body = new RecordingStream(AudioFixtures.BrokenWav());

        Task<AudioClip> load = Load(provider, WavUri);

        await handler.WaitForCountAsync(1);
        handler.Requests[0].Respond(HttpStatusCode.OK, new StreamContent(body));

        await Assert.ThrowsExactlyAsync<AudioFormatException>(async () => await load);

        Assert.AreEqual(1, body.DisposeCount, "the body was closed by the loader even though the open failed");
    }

    [TestMethod]
    public void AddHttpAudioLoadingAfterAddHttpAssetLoadingRegistersOneTransportAndBothDecoders()
    {
        IAudioEngine engine = CreateEngine();
        var services = new ServiceCollection();

        services.AddSingleton<IImageDataFactory>(static _ => new ImageDataFactory());
        services.AddSingleton<IAudioEngine>(engine);
        services.AddHttpAssetLoading();
        services.AddHttpAudioLoading();

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.AreEqual(
            1,
            provider.GetServices<IAssetTransport>().Count(),
            "one transport, because every registration is a TryAdd keyed on the implementation type");
        CollectionAssert.AreEquivalent(
            new[] { typeof(ImageData), typeof(AudioClip) },
            provider.GetServices<IAssetDecoder>().Select(static decoder => decoder.ResultType).ToArray(),
            "and two decoders, which is the cross product: one transport, every result type that has a decoder");
    }
}
