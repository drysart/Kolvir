namespace Kolvir.Feature.Audio;

/// <summary>
/// A format provider that can also stream: the second, optional interface a provider opts into when
/// its decoder can read a stream as it plays.
/// </summary>
/// <remarks>
/// <para>
/// <b>Opting in is separate from claiming.</b> The factory's claim search stays one search - the
/// provider that claimed the bytes is the provider that is asked to stream - and a format that cannot
/// stream is decoded whole instead, so <see cref="AudioClipFactory.OpenAsync"/> never fails on a
/// format <c>Load</c> can read. A provider that cannot stream simply does not implement this.
/// </para>
/// <para>
/// It receives the same stream <see cref="IAudioFormatProvider.Create"/> would: positioned at the
/// beginning, and seekable exactly when the source was. It borrows it - the clip owns whatever the
/// caller's ownership rule says - and it must not dispose it.
/// </para>
/// <para>
/// <b>The method is asynchronous because opening reads.</b> A format's rate and channel count have to
/// be known before a sample is read, so an open reads at least a header, and on a live stream that
/// read may block for as long as the first bytes take. Going through the stream's own
/// <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> is what gives the token something
/// to cancel: without it, opening a stream that never delivers its first bytes would be a task nobody
/// could abandon.
/// </para>
/// </remarks>
public interface IAudioStreamProvider
{
    /// <summary>Opens a decoder over the stream this provider claimed.</summary>
    /// <param name="stream">The stream, positioned at the beginning, which this does not own.</param>
    /// <param name="extensionHint">
    /// The file extension of the path the open came from, without the dot and in lower case, or null.
    /// A hint only, as everywhere else.
    /// </param>
    /// <param name="options">The same options the claim saw, or null.</param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte is read.</param>
    /// <returns>The decoder, which the clip disposes when the clip is disposed.</returns>
    /// <exception cref="AudioFormatException">The bytes cannot be streamed after all.</exception>
    ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken);
}