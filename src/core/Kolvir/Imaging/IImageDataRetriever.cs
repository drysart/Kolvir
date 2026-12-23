namespace Kolvir;

/// <summary>
/// A recipe for obtaining an <see cref="ImageData"/> again after its pixels have been released.
/// </summary>
/// <remarks>
/// <para>
/// Only the code that loaded an image knows whether it can be obtained again: a <c>SourceUri</c>
/// integration knows the URI, a path load knows the path, and a byte array retained in memory is
/// itself the recipe. Attaching a retriever is what makes an <see cref="ImageData"/> reloadable; an
/// image with no retriever is one-shot and is never trimmed automatically.
/// </para>
/// <para>
/// <b>It must reproduce the same image.</b> A retrieval that produces a different natural size,
/// timeline or loop declaration is refused rather than replacing the image's fixed layout metadata.
/// </para>
/// <para>
/// <b>It is called off the paint path.</b> <see cref="RetrieveAsync"/> may run on a pool thread and
/// may do I/O or CPU work, but must not touch the UI thread synchronously. The result is committed
/// on the UI thread by <see cref="ImageData"/> once it completes.
/// </para>
/// </remarks>
public interface IImageDataRetriever
{
    /// <summary>
    /// Whether the recipe can currently produce the image. A retriever that has definitively lost
    /// its source (a deleted file, a failed permanent fetch) answers false; the image is then not
    /// trimmed further.
    /// </summary>
    bool CanRetrieve { get; }

    /// <summary>Obtains the image again.</summary>
    /// <param name="context">What the caller needs and why.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>A task that completes with a new <see cref="ImageData"/> describing the same image.</returns>
    ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken);
}
