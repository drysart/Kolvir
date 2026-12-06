using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Flac;

/// <summary>
/// The Free Lossless Audio Codec, as a provider in the audio feature's list: a FLAC is opened by the
/// same call that opens a WAV, and a caller can tell them apart only by <see cref="AudioClip.Codec"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It accepts no options</b>: FLAC states its own rate, channel count and sample width in its
/// stream information, so there is nothing for a caller to declare and declaring another format's
/// options never selects this provider. Its claim is the four-byte marker.
/// </para>
/// <para>
/// <b>It streams as well as loads.</b> The frames are independent, so <c>OpenAsync</c> plays a file of
/// any length without holding it, and its duration is the sample count the stream information
/// declares - the length is in the header, so no scan is ever needed.
/// </para>
/// <para>
/// <b>The dependency stays here.</b> PureFlac is managed, is a port of dr_flac, and is this
/// assembly's one package reference, so an application that plays only a WAV restores neither it nor
/// anything it brings.
/// </para>
/// </remarks>
public sealed class FlacAudioFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddFlacAudio()</c> registers.</summary>
    public static FlacAudioFormatProvider Shared { get; } = new();

    private const string CodecName = "FLAC";

    /// <summary>The four bytes that start every FLAC file.</summary>
    private static ReadOnlySpan<byte> Marker => "fLaC"u8;

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>
    /// The marker, and nothing else: a FLAC file begins with it by definition, and no frame sync is
    /// involved - which is why this claim can never take a file from a format that starts with one.
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => header.StartsWith(Marker);

    /// <inheritdoc />
    /// <remarks>Always false: a FLAC states its layout itself, so there is nothing to declare.</remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => false;


    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The claimed bytes are not a readable FLAC stream.</exception>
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
            return ValueTask.FromResult<IAudioStreamDecoder>(new FlacStreamingDecoder(stream));
        }
        catch (Exception ex) when (ex is not AudioFormatException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new AudioFormatException(CodecName, ex);
        }
    }
}
