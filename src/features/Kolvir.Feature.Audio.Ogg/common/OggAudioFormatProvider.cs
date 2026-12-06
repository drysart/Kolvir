namespace Kolvir.Feature.Audio.Ogg;

/// <summary>
/// Ogg Vorbis, as a provider in the audio feature's list: an Ogg file is opened by the same call that
/// opens a WAV, and a caller can tell them apart only by <see cref="AudioClip.Codec"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It accepts no options</b>: a Vorbis stream states its own rate and channel count in its
/// identification header, so there is nothing for a caller to declare, and declaring another format's
/// options never selects this provider.
/// </para>
/// <para>
/// <b>Its claim is the container, not the codec.</b> <c>OggS</c> starts every Ogg stream, and an Ogg
/// file may hold Opus, FLAC-in-Ogg or anything else an application cared to mux. This provider claims
/// the container and then lets the decoder say what is inside: a non-Vorbis Ogg fails as an
/// <see cref="AudioFormatException"/> naming this provider, which is the truthful outcome - the bytes
/// were recognised as Ogg and rejected as Vorbis, rather than being reported as belonging to nobody.
/// The alternative, sniffing the identification header inside the first page, would need the page
/// lacing to be parsed before the claim, and the seam's claim window is a 512-byte prefix that a
/// page header alone can fill.
/// </para>
/// <para>
/// <b>It streams, and it seeks.</b> Vorbis is built for it: every page carries its own granule
/// position, so the decoder can jump to a time without a pass over what came before. A streamed Ogg
/// therefore reports <see cref="AudioClip.CanSeek"/> true whenever the source can seek, which is the
/// opposite of the FLAC package and is a fact about the formats rather than about the seam.
/// </para>
/// </remarks>
public sealed class OggAudioFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddOggAudio()</c> registers.</summary>
    public static OggAudioFormatProvider Shared { get; } = new();

    private const string CodecName = "Ogg Vorbis";

    /// <summary>The four bytes that start every Ogg page.</summary>
    private static ReadOnlySpan<byte> Marker => "OggS"u8;

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>The capture pattern, which is the container's and not a codec's.</remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => header.StartsWith(Marker);

    /// <inheritdoc />
    /// <remarks>Always false: a Vorbis stream states its layout itself, so there is nothing to declare.</remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => false;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The claimed bytes are not a readable Vorbis stream.</exception>
    public override ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (options is not null && options.GetType() != typeof(AudioLoadOptions))
        {
            throw new ArgumentException(
                $"{Name} has no options of its own, so {options.GetType().Name} cannot be applied.",
                nameof(options));
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return ValueTask.FromResult<IAudioStreamDecoder>(new OggStreamingDecoder(stream));
        }
        catch (Exception ex) when (ex is not AudioFormatException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new AudioFormatException(CodecName, ex);
        }
    }
}
