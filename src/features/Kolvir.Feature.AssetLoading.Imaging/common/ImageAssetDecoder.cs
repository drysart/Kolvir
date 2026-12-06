namespace Kolvir.Feature.AssetLoading.Imaging;

/// <summary>
/// Turns a fetch's bytes into the <see cref="ImageData"/> an <see cref="Image"/> draws.
/// </summary>
/// <remarks>
/// <para>
/// <b>It does not detach.</b> An <see cref="ImageData"/> owns decoded pixels, not the stream
/// (<c>ImageDataFactory</c>'s own remark: "a load produces self-contained data"), so the loader's
/// <c>using</c> over the <see cref="AssetContent"/> closes the response body the moment the decode
/// returns (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D9).
/// </para>
/// <para>
/// <b>It does not buffer.</b> <c>LoadFromStream</c> already buffers a non-seekable stream, bounded by
/// <c>BufferLimit</c>, because a provider has to look at the start twice. An HTTP body is exactly that
/// case, and putting a second copy here would double it. Before the split the transport read the whole
/// body into a <c>byte[]</c> and handed it to <c>LoadFromBytes</c>, which copied it into a
/// <c>MemoryStream</c>; after it there is one buffer instead of two.
/// </para>
/// <para>
/// <b>The decode stays on the calling thread</b>, which is the UI thread when the manager started the
/// load from one: the composed handle's await does not say <c>ConfigureAwait(false)</c>, and an
/// animated <see cref="ImageData"/> carries the clock its frames are computed from. Nothing here adds
/// one either. A synchronous throw from <c>LoadFromStream</c> is fine, because the composed
/// <c>LoadAsync</c> is <c>async</c> and turns it into the task's exception rather than an exception
/// from the call that submitted the handle.
/// </para>
/// <para>
/// <b>A truncated body now fails here</b>, as an <c>ImageFormatException</c> from the read rather than
/// an <c>HttpRequestException</c> from a completed body read. The control integration reports whatever
/// it gets through <c>SourceLoadError</c>, so the surface is unchanged; the exception type is not.
/// </para>
/// </remarks>
internal sealed class ImageAssetDecoder : IAssetDecoder<ImageData>
{
    private readonly IImageDataFactory _images;

    /// <summary>Makes the decoder over the application's image factory.</summary>
    /// <param name="images">The image decoder, composed from the application's format providers.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="images"/> is null.</exception>
    public ImageAssetDecoder(IImageDataFactory images)
    {
        ArgumentNullException.ThrowIfNull(images);

        _images = images;
    }

    /// <inheritdoc/>
    public Task<ImageData> DecodeAsync(AssetContent content, CancellationToken cancellationToken) =>
        Task.FromResult(_images.LoadFromStream(content.Stream));
}
