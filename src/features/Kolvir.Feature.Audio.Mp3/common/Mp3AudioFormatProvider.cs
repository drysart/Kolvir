using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// The MPEG audio decoder, as a provider in the audio feature's list: an MP3 is loaded by the same
/// call that loads a WAV, and a caller can tell them apart only by <see cref="AudioClip.Codec"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It accepts no options</b>, and <see cref="AudioFormatProvider.AcceptsOptions"/> says so
/// permanently: MPEG audio announces itself, so there is nothing for a caller to declare, and
/// declaring another format's options therefore never selects this provider. Its claim is the byte
/// test alone.
/// </para>
/// <para>
/// <b>It is a sequential reader, like every provider.</b> NLayer reads frames forwards; a stream that
/// cannot seek is handed over as a prefix stream and decoded in one pass, which is the only thing a
/// live source allows.
/// </para>
/// <para>
/// <b>The dependency stays here.</b> NLayer is MIT and fully managed, and it is this assembly's one
/// package reference rather than the audio feature's, so an application that plays a WAV restores
/// neither it nor anything it brings.
/// </para>
/// <para>
/// <b>It can stream as well as load.</b> MPEG frames are independent enough to decode forwards, so this
/// provider implements <see cref="IAudioStreamProvider"/> and <c>OpenAsync</c> plays a file of any
/// length without holding it. Its streamed duration is the frame count the file declares, or null -
/// never a scan, because a scan is the whole file decoded, which is the work streaming exists to
/// avoid.
/// </para>
/// </remarks>
public sealed class Mp3AudioFormatProvider : AudioFormatProvider, IAudioStreamProvider
{
    /// <summary>The provider an application registers, and the one <c>AddMp3Audio()</c> registers.</summary>
    public static Mp3AudioFormatProvider Shared { get; } = new();

    private const string CodecName = "MP3";

    /// <summary>How many interleaved floats are decoded at a time.</summary>
    private const int BlockSamples = 4096;

    /// <summary>
    /// How many bytes an open reads before it hands the stream to the decoder: enough for an
    /// <c>ID3v2</c> tag of a few kilobytes and the first frame behind it, which is where the length is.
    /// </summary>
    /// <remarks>
    /// A tag larger than this costs the streamed duration and nothing else - the audio still plays,
    /// because the decoder reads the tag itself when it gets there.
    /// </remarks>
    private const int PeekLength = 4096;

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Two shapes are this format's. An <c>ID3</c> tag with a version byte of 2, 3 or 4 is an MPEG
    /// file whose audio may begin far past the 512 bytes this is given - a large ID3v2 tag is tens of
    /// kilobytes - so the tag itself is the claim and <see cref="Create"/> is what finds the frames.
    /// </para>
    /// <para>
    /// A bare frame sync needs more than its eleven set bits: a legal version, layer, bitrate and
    /// sample rate are what tell an MPEG frame apart from the many byte sequences that start with two
    /// high bytes, and claiming those would take a format away from whoever really owns it.
    /// </para>
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 4 && header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
        {
            return header[3] is >= 2 and <= 4;
        }

        if (header.Length < 4 || header[0] != 0xFF || (header[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        int version = (header[1] >> 3) & 0x03;
        int layer = (header[1] >> 1) & 0x03;
        int bitrate = (header[2] >> 4) & 0x0F;
        int sampleRate = (header[2] >> 2) & 0x03;

        // 01 in the version field is reserved, 00 in the layer field is reserved, 0000 and 1111 are not
        // bitrates, and 11 is not a sample rate.
        return version != 1 && layer != 0 && bitrate is not (0 or 15) && sampleRate != 3;
    }

    /// <inheritdoc />
    /// <remarks>Always false: MPEG audio is recognised from its bytes, so there is nothing to declare.</remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => false;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="InvalidDataException">The stream holds no decodable frame.</exception>
    /// <exception cref="AudioFormatException">The decoded audio exceeded <see cref="AudioClipFactory.DefaultBufferLimit"/>.</exception>
    public override AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options)
    {
        // The declaration test never selects this provider, so options arriving here can only be the
        // load's own knobs. Anything else is a mistake worth naming rather than ignoring.
        if (options is not null && options.GetType() != typeof(AudioLoadOptions))
        {
            throw new ArgumentException(
                $"{Name} has no options of its own, so {options.GetType().Name} cannot be applied.",
                nameof(options));
        }

        bool scanForDuration = options is not AudioLoadOptions load || load.ScanForDuration;

        var (source, tags) = ReadTags(stream);

        // The file does not own the stream, which is the contract the load makes: NLayer's stream
        // constructor leaves it open, and Dispose only closes a file it opened itself.
        using var file = new NLayer.MpegFile(source);

        int channels = file.Channels;
        int sampleRate = file.SampleRate;

        if (channels < 1 || sampleRate < 1000)
        {
            throw new NotSupportedException($"An MPEG file at {sampleRate} Hz with {channels} channel(s) is not supported.");
        }

        // Asking for the length is what makes NLayer walk the frames when there is no Xing header, and
        // that walk - `ReadToEnd` - contains a half-second wait in a branch guarded by "the stream
        // cannot seek". It is unreachable here because NLayer only scans a seekable stream, and this
        // provider must keep it that way: a non-seekable stream takes the accumulate path below and
        // never asks. `ScanForDuration` off skips the walk as well, which is the one cost the option
        // exists to avoid.
        long length = scanForDuration ? file.Length : -1;

        if (length >= 0)
        {
            long frames = length / ((long)channels * sizeof(float));

            if (frames == 0)
            {
                throw new InvalidDataException("The stream has no audio frames.");
            }

            if (frames * channels * sizeof(float) > AudioClipFactory.DefaultBufferLimit)
            {
                throw AudioFormatException.TooLargeToBuffer(AudioClipFactory.DefaultBufferLimit);
            }

            return Fill(file, (int)frames, channels, sampleRate, tags);
        }

        return Accumulate(file, channels, sampleRate, tags);
    }

    /// <summary>
    /// Reads the tags in front of the audio, and hands back a stream a decoder can read from the top.
    /// </summary>
    /// <param name="stream">The stream as the factory handed it over, positioned at the beginning.</param>
    /// <returns>
    /// A stream that still yields every byte - the tag included, because NLayer expects to see it - and
    /// the fields the tag carried.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A tag has to be read before the decoder starts, because the decoder is given the stream from the
    /// beginning and would otherwise consume the tag as audio. The bytes that were looked at are
    /// therefore replayed in front of the rest, which costs one copy of the tag and nothing else.
    /// </para>
    /// <para>
    /// <b>A stream that can seek is not wrapped.</b> Rewinding it past the tag keeps NLayer's own
    /// ability to walk the file for a length, and taking that away would silently cost every CBR file
    /// its exact duration. A stream that cannot seek is replayed, and never scanned - which is the
    /// difference the two paths are for.
    /// </para>
    /// </remarks>
    private static (Stream Source, AudioTags Tags) ReadTags(Stream stream)
    {
        var head = new byte[10];
        int have = ReadUpTo(stream, head);

        if (have < 10 || !Id3Tags.IsId3v2Header(head))
        {
            // No v2 tag: the 128 bytes at the end are the other place a file states its fields, and a
            // file that cannot say where its end is has to go without.
            var fallback = Id3v1Tags(stream);

            if (stream.CanSeek)
            {
                stream.Position = 0;

                return (stream, fallback);
            }

            return (new PrefixedStream(head.AsMemory(0, have), stream), fallback);
        }

        int length = Id3Tags.DeclaredLength(head);

        if (length < 0 || length > Id3Tags.MaxTagBytes)
        {
            // An absurd length is a broken header rather than a tag worth reading, and guessing at it
            // would mean reading the audio into memory to look for its end.
            if (stream.CanSeek)
            {
                stream.Position = 0;

                return (stream, AudioTags.Empty);
            }

            return (new PrefixedStream(head.AsMemory(0, have), stream), AudioTags.Empty);
        }

        var tag = new byte[length];

        head.CopyTo(tag, 0);

        // A file that ends inside its own tag is a file a player can still show what it has of.
        int read = have + ReadUpTo(stream, tag.AsSpan(have));
        var tags = Id3Tags.Read(tag.AsSpan(0, read));

        if (stream.CanSeek)
        {
            stream.Position = 0;

            return (stream, tags);
        }

        return (new PrefixedStream(tag.AsMemory(0, read), stream), tags);
    }

    /// <summary>The fields an <c>ID3v1</c> tag carries, when the file can say where its end is.</summary>
    private static AudioTags Id3v1Tags(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return AudioTags.Empty;
        }

        long position = stream.Position;

        try
        {
            if (stream.Length < Id3Tags.Id3v1Length)
            {
                return AudioTags.Empty;
            }

            var tail = new byte[Id3Tags.Id3v1Length];

            stream.Position = stream.Length - Id3Tags.Id3v1Length;

            int read = ReadUpTo(stream, tail);

            return read == Id3Tags.Id3v1Length ? Id3Tags.ReadV1(tail) : AudioTags.Empty;
        }
        finally
        {
            stream.Position = position;
        }
    }

    /// <summary>Reads until the buffer is full or the stream ends, and says how much arrived.</summary>
    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int read = 0;

        while (read < buffer.Length)
        {
            int count = stream.Read(buffer[read..]);

            if (count <= 0)
            {
                break;
            }

            read += count;
        }

        return read;
    }

    /// <summary>Decodes exactly the frames the header declared, and refuses a stream that stops short.</summary>
    private static AudioClipData Fill(NLayer.MpegFile file, int frames, int channels, int sampleRate, AudioTags tags)
    {
        var buffer = new AudioBuffer(channels, frames, sampleRate);
        var scratch = new float[Math.Min(frames, BlockSamples) * channels];
        int done = 0;

        while (done < frames)
        {
            int want = Math.Min((frames - done) * channels, scratch.Length);
            int read = file.ReadSamples(scratch, 0, want);

            if (read <= 0)
            {
                break;
            }

            int decoded = read / channels;

            for (int channel = 0; channel < channels; channel++)
            {
                var plane = buffer.GetChannelData(channel);

                for (int frame = 0; frame < decoded; frame++)
                {
                    plane[done + frame] = scratch[(frame * channels) + channel];
                }
            }

            done += decoded;
        }

        if (done < frames)
        {
            buffer.Dispose();
            throw new InvalidDataException("The stream ended before the frames its header declares.");
        }

        return new AudioClipData(buffer, tags, CodecName);
    }

    /// <summary>
    /// Opens a decoder over a stream this provider claimed, with the length read from the first frame
    /// rather than from a scan.
    /// </summary>
    /// <param name="stream">The stream, positioned at the beginning, which this does not own.</param>
    /// <param name="extensionHint">A file extension, which decides nothing.</param>
    /// <param name="options">The load's knobs, which an open ignores except for the declaration test.</param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte.</param>
    /// <returns>The decoder, which the clip disposes.</returns>
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The claimed bytes hold no MPEG frame.</exception>
    /// <remarks>
    /// The peek is what makes the duration possible without the scan: an MPEG file states its frame
    /// count in a tag inside its first frame, so reading a few kilobytes is enough to answer, and the
    /// bytes read are replayed in front of the decoder so nothing is lost. A file with no such tag is
    /// measured from its length when it can prove its frames are all one size, and otherwise reports no
    /// duration - the audio plays either way.
    /// </remarks>
    public async ValueTask<IAudioStreamDecoder> OpenAsync(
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

        var peek = new byte[PeekLength];
        int read = 0;

        while (read < peek.Length)
        {
            int count = await stream
                .ReadAsync(peek.AsMemory(read, peek.Length - read), cancellationToken)
                .ConfigureAwait(false);

            if (count == 0)
            {
                break;
            }

            read += count;
        }

        var peeked = peek.AsSpan(0, read);
        var tags = Id3Tags.Read(peeked);
        int offset = Mp3FrameHeader.FindFirstFrame(peeked, out var frame);

        if (offset < 0)
        {
            throw new AudioFormatException(Name);
        }

        Mp3FrameHeader.VbrTag? tag = null;

        if (Mp3FrameHeader.TryReadVbrTag(peeked, offset, frame, out var declared))
        {
            tag = declared;
        }

        // A stream that can seek is handed over as it is, rewound past the peek: wrapping it would
        // take the seek away from the decoder, and seeking a file is exactly what a player asks for.
        Stream source;

        if (stream.CanSeek)
        {
            stream.Position = 0;
            source = stream;
        }
        else
        {
            source = new PrefixedStream(peek.AsMemory(0, read), stream);
        }

        return new Mp3StreamDecoder(source, stream, frame, tag, tags, offset);
    }

    /// <summary>
    /// Decodes to the end of the stream, bounded by the same limit the factory refuses above.
    /// </summary>
    /// <remarks>
    /// This is the path a non-seekable stream and a scan-free load take: the frame count is not known
    /// until the last frame has arrived, so the samples are accumulated and copied once into the
    /// buffer that is finally allocated.
    /// </remarks>
    private static AudioClipData Accumulate(NLayer.MpegFile file, int channels, int sampleRate, AudioTags tags)
    {
        long limit = AudioClipFactory.DefaultBufferLimit;

        var planes = new List<float>[channels];

        for (int channel = 0; channel < channels; channel++)
        {
            planes[channel] = [];
        }

        var scratch = new float[BlockSamples * channels];
        long frames = 0;

        while (true)
        {
            int read = file.ReadSamples(scratch, 0, scratch.Length);

            if (read <= 0)
            {
                break;
            }

            int decoded = read / channels;

            for (int channel = 0; channel < channels; channel++)
            {
                for (int frame = 0; frame < decoded; frame++)
                {
                    planes[channel].Add(scratch[(frame * channels) + channel]);
                }
            }

            frames += decoded;

            if (frames * channels * sizeof(float) > limit)
            {
                throw AudioFormatException.TooLargeToBuffer(limit);
            }
        }

        if (frames == 0)
        {
            throw new InvalidDataException("The stream has no audio frames.");
        }

        var buffer = new AudioBuffer(channels, (int)frames, sampleRate);

        for (int channel = 0; channel < channels; channel++)
        {
            CollectionsMarshal.AsSpan(planes[channel]).CopyTo(buffer.GetChannelData(channel));
        }

        return new AudioClipData(buffer, tags, CodecName);
    }
}
