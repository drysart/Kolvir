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
/// <b>The decode runs on a pool thread, not the thread that asked for it.</b> Decoding is CPU work
/// proportional to the file's pixel count, and the manager starts these loads from the UI thread as
/// each fetch completes, so decoding inline put one decode's worth of work into the middle of a
/// frame - every time, for as many images as the tree shows. Measured on an application with 198
/// remote avatars, that was 308ms of UI thread inside the first few seconds, 254ms of it in the
/// first second. The task here is started rather than run, and the manager's own continuation is
/// already on the UI thread, so the result is still applied there; nothing after the decode has to
/// know this changed.
/// </para>
/// <para>
/// <b>An animated <see cref="ImageData"/> is still safe to build here.</b> It takes the clock its
/// frames are computed from when a frame is asked for, not when it is created, and nothing in this
/// decode path touches one. What the composed handle's missing <c>ConfigureAwait(false)</c> was
/// protecting is the caller's context, and moving the whole decode into a task makes that moot rather
/// than wrong: the handle resumes where it was, and only the pixels are made elsewhere.
/// </para>
/// <para>
/// A synchronous throw from <c>LoadFromStream</c> is fine either way: it happens inside the task, so
/// it arrives as the task's exception rather than as an exception from the call that submitted it.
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
        Task.Run(() => _images.LoadFromStream(content.Stream), cancellationToken);
}
