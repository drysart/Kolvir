namespace Kolvir.Feature.Audio;

/// <summary>
/// The raw PCM decoder: samples with no container at all, loadable only because the caller said what
/// they are.
/// </summary>
/// <remarks>
/// <para>
/// <b>The format that proves the composition.</b> It answers false to the byte test by necessity - a
/// bare capture is numbers in a stream, and claiming every file nothing else recognised would decode
/// an unregistered format as noise - and true to a declaration, which is the only thing that can
/// select it. It is the case options exist for, and having it in the list beside WAV is what makes the
/// seam's shape testable with two members rather than one.
/// </para>
/// <para>
/// It is also the format a voice memo, a game's sound bank or a telephony capture arrives as: no
/// header, a rate and a channel count the file does not state, and sometimes a few bytes of the
/// recording application's own header in front of the samples.
/// </para>
/// </remarks>
public sealed class RawPcmFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddAudio()</c> registers.</summary>
    public static RawPcmFormatProvider Shared { get; } = new();

    private const string CodecName = "Raw PCM";

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>
    /// Always false, and that is the point: there is nothing in a raw capture that says what it is, so
    /// a caller who does not declare it must be told that nobody recognised the bytes rather than be
    /// handed noise.
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => false;

    /// <inheritdoc />
    protected override bool AcceptsOptions(IAudioFormatOptions options) => options is RawPcmOptions;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// The caller declared nothing, or declared a layout this format cannot be.
    /// </exception>
    /// <exception cref="InvalidDataException">The stream held no complete frame after the skipped bytes.</exception>
    /// <exception cref="AudioFormatException">The decoded audio exceeded <see cref="AudioClipFactory.DefaultBufferLimit"/>.</exception>
    public override AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options)
    {
        if (options is not RawPcmOptions pcm)
        {
            throw new ArgumentException(
                $"{Name} has no header to recognise it by: it loads only when the caller declares "
                + $"its layout with {nameof(RawPcmOptions)}.",
                nameof(options));
        }

        if (pcm.SampleRate < 1)
        {
            throw new ArgumentException(
                $"A sample rate of {pcm.SampleRate} Hz is not supported.",
                nameof(options));
        }

        if (pcm.Channels is < 1 or > 16)
        {
            throw new ArgumentException(
                $"A raw capture with {pcm.Channels} channel(s) is not supported.",
                nameof(options));
        }

        if (pcm.SkipBytes < 0)
        {
            throw new ArgumentException(
                "The number of bytes to skip before the samples cannot be negative.",
                nameof(options));
        }

        int bytesPerSample = PcmSamples.BytesPerSample(pcm.Encoding);
        int frameBytes = bytesPerSample * pcm.Channels;

        PcmDecoder.Skip(stream, pcm.SkipBytes, "The stream ends before the samples the options point at.");

        if (stream.CanSeek)
        {
            // A file answers its own length, so the buffer is allocated once and nothing is copied
            // twice. A live source cannot, and takes the path below.
            long available = stream.Length - stream.Position;
            int frames = (int)Math.Min(available / frameBytes, int.MaxValue);

            if (frames == 0)
            {
                throw new InvalidDataException("The stream has no audio frames.");
            }

            return PcmDecoder.FillNew(
                stream,
                pcm.Encoding,
                frameBytes,
                pcm.Channels,
                pcm.SampleRate,
                frames,
                CodecName,
                "The stream ended before its last frame.");
        }

        return PcmDecoder.Accumulate(stream, pcm.Encoding, frameBytes, pcm.Channels, pcm.SampleRate, CodecName);
    }
}
