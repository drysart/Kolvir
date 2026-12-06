namespace Kolvir.Feature.AssetLoading;

/// <summary>An <see cref="IAssetDecoder"/> that turns bytes into a <typeparamref name="TResult"/>.
/// </summary>
/// <typeparam name="TResult">What the decode produces - <c>ImageData</c> or <c>AudioClip</c>.</typeparam>
/// <remarks>
/// <para>
/// One method and no cast: a decoder writes <c>Task.FromResult(images.LoadFromStream(content.Stream))</c>
/// and is done. There is deliberately no non-generic <c>DecodeAsync</c>, because the only caller is
/// the generic composed handle and a non-generic path would need a boxing wrapper for nothing
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D5).
/// </para>
/// <para>
/// <b>The stream rule, which is the one thing a decoder has to get right.</b> A decoder that consumes
/// the stream before returning does not detach - the loader's <c>using</c> over the
/// <see cref="AssetContent"/> closes it. A decoder that needs the stream after returning detaches it
/// with <see cref="AssetContent.TryDetach"/> and takes on closing it, including when the detach is
/// followed by a failure. A decoder that neither detaches nor finishes with the stream gets a closed
/// stream at the next read, which is loud and deterministic rather than a leaked socket (D4).
/// </para>
/// <para>
/// A decoder cannot decline after seeing the bytes: the stream has been read, and there is no way to
/// give it back to another decoder. The type is the routing key, and a decoder that cannot read the
/// bytes throws its format's exception, which the <c>Image</c> integration already reports as
/// <c>SourceLoadError</c>.
/// </para>
/// </remarks>
public interface IAssetDecoder<TResult> : IAssetDecoder
{
    /// <inheritdoc/>
    Type IAssetDecoder.ResultType => typeof(TResult);

    /// <summary>Turns one fetch's bytes into one result.</summary>
    /// <param name="content">The bytes. The decoder either consumes the stream and lets the loader
    /// close it, or detaches it and closes it itself; see the remarks on this interface.</param>
    /// <param name="cancellationToken">The caller's token, which a decoder may honour and need not:
    /// the manager answers a cancelled caller whatever the decoder does.</param>
    /// <returns>The decoded value, which belongs to the one caller that asked for it.</returns>
    Task<TResult> DecodeAsync(AssetContent content, CancellationToken cancellationToken);
}
