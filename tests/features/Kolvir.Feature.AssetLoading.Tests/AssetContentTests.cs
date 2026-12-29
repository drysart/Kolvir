using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// <see cref="AssetContent"/>'s ownership rules, and the loader's <c>using</c> over them: the stream
/// leaves exactly one way, and the transport is told when it has.
/// </summary>
/// <remarks>
/// <para>
/// These are the assertions dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D3 and D4 make: the content detaches
/// once, refuses a second detach, closes on disposal while it is still owned, does nothing on disposal
/// after a detach, and closes when the decoder throws. They exist because every one of those failures is
/// a stuck connection rather than a wrong value, and nothing about a returned image would notice one
/// (risk 2).
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("AssetLoading")]
public sealed class AssetContentTests : AssetLoadingTestBase
{
    [TestMethod]
    public void DisposingOwnedContentClosesTheStreamExactlyOnce()
    {
        var stream = new DisposalRecordingStream();
        var content = new AssetContent(stream);

        Assert.IsFalse(content.IsDetached);

        content.Dispose();
        content.Dispose();

        Assert.AreEqual(1, stream.DisposeCount, "disposal closes it, and a second disposal is a no-op rather than a second close");
    }

    [TestMethod]
    public void DetachingTransfersTheStreamAndLeavesDisposalWithNothingToDo()
    {
        var stream = new DisposalRecordingStream();
        var content = new AssetContent(stream);

        Assert.IsTrue(content.TryDetach(out Stream detached));
        Assert.AreSame(stream, detached);
        Assert.IsTrue(content.IsDetached);

        content.Dispose();

        Assert.AreEqual(
            0,
            stream.DisposeCount,
            "after a detach the decoder owns the stream, so the loader's using must not close it");
        Assert.IsTrue(stream.IsOpen, "and the decoder can still read it");
    }

    [TestMethod]
    public void ASecondDetachIsRefused()
    {
        var content = new AssetContent(new DisposalRecordingStream());

        Assert.IsTrue(content.TryDetach(out _));
        Assert.IsFalse(content.TryDetach(out Stream second), "there is no detach-back");
        Assert.AreSame(Stream.Null, second, "and the failed detach hands back no stream to read");
    }

    [TestMethod]
    public void TheStreamPropertyThrowsAfterADetach()
    {
        var content = new AssetContent(new DisposalRecordingStream());

        content.TryDetach(out _);

        Assert.ThrowsExactly<InvalidOperationException>(
            () => content.Stream.ReadByte(),
            "a decoder that detached and kept the property is a bug that reports itself here, not a disposed socket a layer down");
    }

    [TestMethod]
    public void TheStreamPropertyThrowsAfterDisposal()
    {
        var content = new AssetContent(new DisposalRecordingStream());

        content.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => content.Stream.ReadByte());
    }

    [TestMethod]
    public void TheTransportIsToldWhenTheContentLeavesIt()
    {
        int released = 0;
        int detached = 0;

        var kept = new AssetContent(
            new DisposalRecordingStream(),
            released: () => released++,
            detached: () => detached++);

        using (kept)
        {
        }

        Assert.AreEqual(1, released, "a disposal gives the slot back");
        Assert.AreEqual(0, detached, "and is not a detach");

        var transferred = new AssetContent(
            new DisposalRecordingStream(),
            released: () => released++,
            detached: () => detached++);

        transferred.TryDetach(out _);
        transferred.Dispose();

        Assert.AreEqual(2, released, "a detach gives the slot back too, and a following disposal does not give it back twice");
        Assert.AreEqual(1, detached, "the detach is reported before the stream is handed over");
    }

    [TestMethod]
    public async Task ADecoderThatThrowsStillLeavesTheStreamClosed()
    {
        var transport = new StubAssetTransport();
        var stream = new DisposalRecordingStream();
        var failure = new InvalidOperationException("the bytes were not what the decoder expected");

        using ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(transport);
            services.AddAssetDecoder(new ThrowingDecoder(failure));
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();
        Assert.IsTrue(loaderProvider.TryCreateAssetLoader<string>("any", out IAssetLoader<string>? loader));
        Assert.IsNotNull(loader);

        transport.Last!.Content = () => new AssetContent(stream);

        Task<string> load = loader.LoadAsync(CancellationToken.None);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await load);
        Assert.AreEqual(
            1,
            stream.DisposeCount,
            "the loader disposes the content on the failing path too, which is the case that would otherwise be a stuck connection");
    }

    [TestMethod]
    public async Task ABodyThatThrowsOnDisposeStillAnswersTheCaller()
    {
        var transport = new StubAssetTransport();
        var failure = new InvalidOperationException("the body failed to close");
        var decoder = new StubAssetDecoder<string> { OnDecode = _ => "value" };

        using ServiceProvider provider = CreateProvider(services =>
        {
            services.AddAssetLoading();
            services.AddAssetTransport(transport);
            services.AddAssetDecoder(decoder);
        });

        IAssetLoaderProvider loaderProvider = provider.GetRequiredService<IAssetLoaderProvider>();
        Assert.IsTrue(loaderProvider.TryCreateAssetLoader<string>("any", out IAssetLoader<string>? loader));
        Assert.IsNotNull(loader);

        transport.Last!.Content = () => new AssetContent(new ThrowingDisposeStream(failure));

        Task<string> load = loader.LoadAsync(CancellationToken.None);
        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => load.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.AreSame(failure, thrown, "the failure is delivered rather than leaving the caller waiting");
    }

    /// <summary>A stream whose close fails, which used to escape the discarded completion task.</summary>
    private sealed class ThrowingDisposeStream : MemoryStream
    {
        private readonly Exception _failure;

        public ThrowingDisposeStream(Exception failure) => _failure = failure;

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (disposing)
            {
                throw _failure;
            }
        }
    }

    /// <summary>A decoder that fails without ever reading, so the failure is the decoder's own.</summary>
    private sealed class ThrowingDecoder : IAssetDecoder<string>
    {
        private readonly Exception _failure;

        public ThrowingDecoder(Exception failure) => _failure = failure;

        public Task<string> DecodeAsync(AssetContent content, CancellationToken cancellationToken) =>
            Task.FromException<string>(_failure);
    }

    /// <summary>A stream that counts how many times it was closed.</summary>
    private sealed class DisposalRecordingStream : MemoryStream
    {
        /// <summary>How many times this stream was disposed.</summary>
        public int DisposeCount { get; private set; }

        /// <summary>True while nothing has closed it.</summary>
        public bool IsOpen => DisposeCount == 0;

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing && IsOpen)
            {
                DisposeCount++;
            }

            base.Dispose(disposing);
        }
    }
}
