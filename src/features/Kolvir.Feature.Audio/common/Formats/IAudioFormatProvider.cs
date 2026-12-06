namespace Kolvir.Feature.Audio;

/// <summary>
/// Turns an encoded stream into a clip's decoder: the seam a format package plugs into
/// <see cref="AudioClipFactory"/> with.
/// </summary>
/// <remarks>
/// <para>
/// It is <c>IImageFormatProvider</c> with audio's nouns, and every rule it carries is carried because
/// the image version fought for it. A provider is asked two questions in order. <see cref="CanDecode"/>
/// is a cheap look at the start of the bytes - or, when the caller declared a format, a test of that
/// declaration - and <see cref="OpenAsync"/> is the decode, called only for the one provider that won.
/// That split is what keeps a format in a package of its own, and an application that never registers
/// one free of it.
/// </para>
/// <para>
/// <b>Claiming is a commitment.</b> Once <see cref="CanDecode"/> says yes, a failure in
/// <see cref="OpenAsync"/> is that provider's failure and the open ends there: it does not fall
/// through to another parser. Handing a refused file to a different parser is how a refused file gets
/// read anyway, and for audio the failure mode is worse than for images - a half-decoded file handed
/// to the next candidate can produce a few seconds of loud noise rather than a visibly wrong picture.
/// Declining is free, and the next provider is asked.
/// </para>
/// <para>
/// <b><see cref="CanDecode"/> must not throw its way out of the search.</b> A provider that throws
/// there has answered "not mine": the exception is swallowed and the search continues, because
/// identifying a stream must not be able to fail an open. A bug there costs that provider the format,
/// not the application.
/// </para>
/// <para>
/// <b>Every clip streams, so every provider streams.</b> There is no whole-file decode to fall back
/// on: a provider that cannot produce a decoder cannot produce a clip. The method is asynchronous
/// because opening reads - a format's rate and channel count have to be known before a sample is
/// played, and on a live stream that first read may block for as long as the first bytes take. Going
/// through the stream's own <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> is what
/// gives the token something to cancel.
/// </para>
/// <para>
/// Registration belongs to an <see cref="AudioClipFactory"/> rather than to the process: a provider
/// is declared when the application's services are declared, and the factory composed from them
/// consults the fixed list for its lifetime. Two factories in one process - and two tests in one
/// process - never see each other's providers.
/// </para>
/// <para>
/// <see cref="AudioFormatProvider"/> is the base this package's own providers derive from, because it
/// folds the two shapes of <see cref="CanDecode"/> into one member that cannot be got wrong. A
/// provider is free to implement this interface directly, and the factory takes the interface.
/// </para>
/// </remarks>
public interface IAudioFormatProvider
{
    /// <summary>
    /// A short name for the format, used in diagnostics and in the failure an open reports.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// How strongly this provider claims bytes that several providers recognise. Higher wins.
    /// </summary>
    /// <remarks>
    /// Higher wins. Two at the same priority are disambiguated by registration order, the later one
    /// winning, so an application can replace a provider by registering another at the same priority.
    /// The built-in WAV and raw PCM providers are both zero, and no other provider claims the bytes
    /// they do, so the tie never has to be broken by them.
    /// </remarks>
    int Priority { get; }

    /// <summary>
    /// Answers whether this provider recognises the start of a stream, or accepts what the caller
    /// declared.
    /// </summary>
    /// <param name="header">
    /// The first bytes of the stream, up to 512 of them, from the beginning. It is a prefix of the
    /// stream the provider is given back if it is asked to open, never more, and it is short enough
    /// that a look at a network stream costs one read. It may be shorter than 512 when the stream is:
    /// a provider must tolerate a short header, and a stream shorter than 512 bytes still opens if a
    /// provider claims what there is. A provider whose format needs a longer look recognises the
    /// container here and finishes deciding inside <see cref="OpenAsync"/>.
    /// </param>
    /// <param name="options">
    /// What the caller declared, or null when the format must come from the bytes. When this is not
    /// null it is a declaration rather than a hint: the caller has said what the bytes are, and a
    /// provider claims on that. A format that can only be declared - one with no header to recognise
    /// - answers from this argument and returns false for the header alone, because claiming every
    /// file nothing else recognised would decode an unregistered format as noise.
    /// </param>
    /// <returns>True when the bytes, or the declaration, are this format's.</returns>
    bool CanDecode(ReadOnlySpan<byte> header, IAudioFormatOptions? options);

    /// <summary>
    /// Opens a decoder over a stream this provider claimed, so the clip can be played without being
    /// held.
    /// </summary>
    /// <param name="stream">
    /// The stream, positioned at the beginning. It is <b>seekable exactly when the source was</b>: a
    /// source that could not seek is handed over as a forward-only stream that replays the bytes the
    /// claim read and then passes reads straight through, and it is never copied into a buffer first.
    /// This borrows it - the clip owns whatever the caller's ownership rule says - and it must not
    /// dispose it.
    /// </param>
    /// <param name="extensionHint">
    /// The file extension of the path the open came from, without the dot and in lower case, or null
    /// when there was no path. It is a hint and nothing else: a stream has no name, and nothing in the
    /// claim search looks at it. A provider that needs it has misunderstood this interface.
    /// </param>
    /// <param name="options">
    /// The same instance <see cref="CanDecode"/> accepted, or null for the defaults. A provider casts
    /// rather than re-tests the type, and a declared-only provider may rely on it being non-null. A
    /// provider that recognises a format and then receives options of another format must fail rather
    /// than ignore them, because an ignored setting is indistinguishable from a broken one.
    /// </param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte is read.</param>
    /// <returns>The decoder, which the clip disposes when the clip is disposed.</returns>
    /// <exception cref="ArgumentException"><paramref name="options"/> is not a type this provider understands.</exception>
    /// <exception cref="AudioFormatException">The bytes cannot be read as this format after all.</exception>
    ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken);
}
