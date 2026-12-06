namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// The MPEG audio decoder, as a provider in the audio feature's list: an MP3 is opened by the same
/// call that opens a WAV, and a caller can tell them apart only by <see cref="AudioClip.Codec"/>.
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
/// <b>It streams.</b> MPEG frames are independent enough to decode forwards, so <c>OpenAsync</c> plays
/// a file of any length without holding it. Its duration is the frame count the file declares, or
/// null - never a scan, because a scan is the whole file decoded, which is the work streaming exists
/// to avoid.
/// </para>
/// </remarks>
public sealed class Mp3AudioFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddMp3Audio()</c> registers.</summary>
    public static Mp3AudioFormatProvider Shared { get; } = new();

    private const string CodecName = "MP3";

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
    /// kilobytes - so the tag itself is the claim and <see cref="OpenAsync"/> is what finds the frames.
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

            return (new PrefixStream(head.AsMemory(0, have), stream), fallback);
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

            return (new PrefixStream(head.AsMemory(0, have), stream), AudioTags.Empty);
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

        return (new PrefixStream(tag.AsMemory(0, read), stream), tags);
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
    public override async ValueTask<IAudioStreamDecoder> OpenAsync(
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
        int offset = Mp3FrameHeader.FindFirstFrame(peeked, out var frame);

        // An ID3v2 tag is often larger than the first window, and the frames behind it are what the
        // decoder needs to answer. Reading the tag and a window past it costs the tag's size once,
        // which is the same cost the tag itself would pay when the decoder reaches it.
        if (offset < 0 && Id3Tags.IsId3v2Header(peeked))
        {
            int tagLength = Id3Tags.DeclaredLength(peeked);

            if (tagLength > 0 && tagLength <= Id3Tags.MaxTagBytes)
            {
                var extended = new byte[Math.Min(tagLength + PeekLength, Id3Tags.MaxTagBytes + PeekLength)];

                peek.AsSpan(0, read).CopyTo(extended);

                int have = read;

                while (have < extended.Length)
                {
                    int count = await stream
                        .ReadAsync(extended.AsMemory(have, extended.Length - have), cancellationToken)
                        .ConfigureAwait(false);

                    if (count == 0)
                    {
                        break;
                    }

                    have += count;
                }

                peek = extended;
                read = have;
                peeked = peek.AsSpan(0, read);
                offset = Mp3FrameHeader.FindFirstFrame(peeked, out frame);
            }
        }

        var tags = Id3Tags.Read(peeked);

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
            source = new PrefixStream(peek.AsMemory(0, read), stream);
        }

        return new Mp3StreamDecoder(source, stream, frame, tag, tags, offset);
    }
}
