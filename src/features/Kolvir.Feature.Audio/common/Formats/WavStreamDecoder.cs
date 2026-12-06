namespace Kolvir.Feature.Audio;

/// <summary>
/// A RIFF WAVE file decoded as it plays: the header is read and validated once, and the samples are
/// converted a block at a time as the feeder asks for them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The data chunk is the audio and the only thing read twice.</b> A <c>data</c> chunk carries its
/// own size, so the frame count - and therefore the duration - is known from the header, and a seek is
/// arithmetic: the frame asked for times the frame size, from the data chunk's first byte.
/// </para>
/// <para>
/// <b>A writer that did not know its length is the one case without one.</b> A <c>data</c> chunk of
/// -1 bytes is what a capture in progress declares; a stream that can seek can still be measured from
/// its length, and a live one reports no duration rather than guessing.
/// </para>
/// <para>
/// <b>It does not own the stream.</b> The clip decides when the stream closes, which is also the only
/// way a read parked on a live source is aborted.
/// </para>
/// </remarks>
internal sealed class WavStreamDecoder : IAudioStreamDecoder
{
    private const string CodecName = "WAV";

    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    /// <summary>A <c>fmt </c> chunk larger than this is a broken file rather than a format list.</summary>
    private const int MaxFormatChunk = 64 * 1024;

    /// <summary>A <c>LIST</c> chunk larger than this is not a set of INFO fields.</summary>
    private const int MaxInfoChunk = 1024 * 1024;

    /// <summary>The largest block of stored bytes converted at a time.</summary>
    private const int BlockFrames = 1024;

    // The twelve bytes of every KSDATAFORMAT_SUBTYPE_* GUID after its four-byte format tag portion:
    // the tag says PCM or float, and this says it is one of the media-foundation audio subtypes.
    private static readonly byte[] SubFormatTail =
        [0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    private readonly Stream _stream;
    private readonly RawPcmEncoding _encoding;
    private readonly int _frameBytes;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly long _dataStart;
    private readonly long? _dataBytes;
    private readonly byte[] _scratch;

    private long? _remainingBytes;
    private bool _disposed;

    private WavStreamDecoder(
        Stream stream,
        RawPcmEncoding encoding,
        int frameBytes,
        int channels,
        int sampleRate,
        long dataStart,
        long? dataBytes,
        AudioTags tags)
    {
        _stream = stream;
        _encoding = encoding;
        _frameBytes = frameBytes;
        _channels = channels;
        _sampleRate = sampleRate;
        _dataStart = dataStart;
        _dataBytes = dataBytes;
        _remainingBytes = dataBytes;
        _scratch = new byte[frameBytes * BlockFrames];
        Format = new AudioFormat(sampleRate, channels);
        Tags = tags;

        Duration = dataBytes is { } bytes && frameBytes > 0
            ? TimeSpan.FromSeconds((double)(bytes / frameBytes) / sampleRate)
            : null;
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public TimeSpan? Duration { get; }

    /// <inheritdoc />
    public AudioTags Tags { get; }

    /// <inheritdoc />
    public string Codec => CodecName;

    /// <inheritdoc />
    public bool CanSeek => _stream.CanSeek && _dataStart >= 0;

    /// <summary>Reads the header and returns a decoder positioned at the first sample.</summary>
    /// <param name="stream">The stream, positioned at the beginning, which this does not own.</param>
    /// <param name="cancellationToken">Cancels the read of the header.</param>
    /// <returns>The decoder.</returns>
    /// <exception cref="InvalidDataException">The stream is not a WAVE file, or a required chunk is missing.</exception>
    /// <exception cref="NotSupportedException">The file holds a format this decoder cannot read.</exception>
    public static async ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var riff = new byte[12];

        if (await PcmReader.ReadUpToAsync(stream, riff, cancellationToken).ConfigureAwait(false) < riff.Length
            || !Tag(riff, 0, "RIFF")
            || !Tag(riff, 8, "WAVE"))
        {
            throw new InvalidDataException("The stream is not a RIFF WAVE file.");
        }

        ushort format = 0;
        int channels = 0;
        int sampleRate = 0;
        int bitsPerSample = 0;
        bool haveFormat = false;
        var tags = AudioTags.Empty;

        while (true)
        {
            var head = new byte[8];
            int read = await PcmReader
                .ReadUpToAsync(stream, head, cancellationToken)
                .ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            if (read < head.Length)
            {
                throw new InvalidDataException("The stream ends in the middle of a chunk header.");
            }

            var chunkId = System.Text.Encoding.ASCII.GetString(head, 0, 4);
            int chunkSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));

            // A chunk cannot be longer than the file it is in, and -1 is the size a writer declares
            // when it does not know yet - which is how a capture in progress announces itself.
            if (chunkSize < -1)
            {
                throw new InvalidDataException($"The '{chunkId}' chunk runs past the end of the stream.");
            }

            switch (chunkId)
            {
                case "fmt ":
                    if (chunkSize < 0 || chunkSize > MaxFormatChunk)
                    {
                        throw new InvalidDataException(chunkSize < 0
                            ? "The 'fmt ' chunk runs past the end of the stream."
                            : "The format chunk is too large.");
                    }

                    var payload = new byte[chunkSize];

                    if (await PcmReader
                        .ReadUpToAsync(stream, payload, cancellationToken)
                        .ConfigureAwait(false) < payload.Length)
                    {
                        throw new InvalidDataException("The 'fmt ' chunk runs past the end of the stream.");
                    }

                    ReadFormat(payload, out format, out channels, out sampleRate, out bitsPerSample);
                    haveFormat = true;
                    await SkipPaddingAsync(stream, chunkSize, cancellationToken).ConfigureAwait(false);
                    break;

                case "data":
                    if (!haveFormat)
                    {
                        throw new InvalidDataException("The stream has audio data before its format.");
                    }

                    var encoding = Validate(format, bitsPerSample, out int bytesPerSample);
                    int frameBytes = bytesPerSample * channels;
                    long position = stream.CanSeek ? stream.Position : -1;
                    long? dataBytes = ResolveDataBytes(chunkSize, position, stream, frameBytes);

                    if (dataBytes == 0)
                    {
                        throw new InvalidDataException("The stream has no audio frames.");
                    }

                    return new WavStreamDecoder(
                        stream,
                        encoding,
                        frameBytes,
                        channels,
                        sampleRate,
                        position,
                        dataBytes,
                        tags);

                case "LIST":
                    // A LIST chunk is where a WAV carries its INFO fields - the name, the artist, the
                    // album - and it is the only place it does. One too large to be a set of names is
                    // stepped over rather than read.
                    if (chunkSize < 0 || chunkSize > MaxInfoChunk)
                    {
                        break;
                    }

                    if (chunkSize > 0)
                    {
                        tags = await ReadInfoAsync(stream, chunkSize, cancellationToken).ConfigureAwait(false);
                        await SkipPaddingAsync(stream, chunkSize, cancellationToken).ConfigureAwait(false);
                    }

                    break;

                default:
                    // 'fact', 'cue ' and everything else: a WAV file may carry them and this decoder
                    // has no use for any of them. An unknown-length one cannot be stepped over, so it
                    // ends the open rather than being guessed at.
                    if (chunkSize < 0)
                    {
                        throw new InvalidDataException($"The '{chunkId}' chunk runs past the end of the stream.");
                    }

                    await PcmReader
                        .SkipAsync(stream, chunkSize, $"The '{chunkId}' chunk runs past the end of the stream.", cancellationToken)
                        .ConfigureAwait(false);
                    await SkipPaddingAsync(stream, chunkSize, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }

        throw new InvalidDataException(haveFormat
            ? "The stream has no audio data."
            : "The stream has no format chunk.");
    }

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        if (_disposed || destination.IsEmpty)
        {
            return 0;
        }

        int maxFrames = destination.Length / _channels;

        if (maxFrames <= 0)
        {
            return 0;
        }

        int want = Math.Min(maxFrames * _frameBytes, _scratch.Length);

        if (_remainingBytes is { } remaining)
        {
            want = (int)Math.Min(want, remaining);

            // A partial frame at the end of the data chunk is not a sample.
            want -= want % _frameBytes;
        }

        if (want <= 0)
        {
            return 0;
        }

        int read = PcmReader.ReadUpTo(_stream, _scratch, want);

        if (read <= 0)
        {
            return 0;
        }

        int whole = read - (read % _frameBytes);
        int written = PcmReader.ToInterleaved(
            _scratch.AsSpan(0, whole),
            _frameBytes,
            _channels,
            _encoding,
            destination);

        if (_remainingBytes is { } left)
        {
            _remainingBytes = Math.Max(0, left - whole);
        }

        return written;
    }

    /// <inheritdoc />
    public void Seek(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!CanSeek)
        {
            throw new NotSupportedException("This stream cannot seek.");
        }

        long totalFrames = _dataBytes is { } bytes ? bytes / _frameBytes : 0;
        long frame = (long)Math.Round(Math.Max(0, position.TotalSeconds) * _sampleRate);
        frame = Math.Clamp(frame, 0, totalFrames);

        _stream.Position = _dataStart + (frame * _frameBytes);
        _remainingBytes = _dataBytes - (frame * _frameBytes);
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;

    /// <summary>
    /// The number of audio bytes the <c>data</c> chunk holds, or null when neither it nor the stream
    /// can say.
    /// </summary>
    private static long? ResolveDataBytes(int chunkSize, long position, Stream stream, int frameBytes)
    {
        if (chunkSize >= 0)
        {
            return chunkSize - (chunkSize % frameBytes);
        }

        // The writer declared -1: its length is not in the header. A file can still be measured by
        // where its audio starts and where it ends; a live stream cannot.
        if (stream.CanSeek && position >= 0)
        {
            long available = stream.Length - position;

            return Math.Max(0, available - (available % frameBytes));
        }

        return null;
    }

    /// <summary>
    /// Reads a <c>LIST</c> chunk's <c>INFO</c> fields, which is where a WAV states its tags.
    /// </summary>
    private static async ValueTask<AudioTags> ReadInfoAsync(
        Stream stream,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        var payload = new byte[chunkSize];

        int have = await PcmReader
            .ReadUpToAsync(stream, payload, cancellationToken)
            .ConfigureAwait(false);

        if (have < 4
            || payload[0] != (byte)'I'
            || payload[1] != (byte)'N'
            || payload[2] != (byte)'F'
            || payload[3] != (byte)'O')
        {
            return AudioTags.Empty;
        }

        string? title = null;
        string? artist = null;
        string? album = null;
        string? comment = null;
        string? composer = null;
        string? genre = null;
        int? year = null;
        int? track = null;

        int at = 4;

        while (at + 8 <= payload.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(payload, at, 4);
            int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(at + 4));

            if (size < 0 || at + 8 + size > payload.Length)
            {
                break;
            }

            string? value = Latin1Text(payload.AsSpan(at + 8, size));

            // The fields are the ones the plan names: INAM is the title, IART the artist, IPRD the
            // album, and the rest are the same five a player's window shows.
            switch (id)
            {
                case "INAM":
                    title ??= value;
                    break;
                case "IART":
                    artist ??= value;
                    break;
                case "IPRD":
                    album ??= value;
                    break;
                case "ICMT":
                    comment ??= value;
                    break;
                case "ICRD":
                    year ??= Year(value);
                    break;
                case "IGNR":
                    genre ??= value;
                    break;
                case "ITRK":
                    track ??= Number(value);
                    break;
                case "IMUS":
                    composer ??= value;
                    break;
            }

            // Sub-chunks are word aligned, so an odd one is followed by a pad byte.
            at += 8 + size + (size % 2);
        }

        if (title is null && artist is null && album is null && comment is null && composer is null
            && genre is null && year is null && track is null)
        {
            return AudioTags.Empty;
        }

        return new AudioTags
        {
            Title = title,
            Artist = artist,
            Album = album,
            Comment = comment,
            Composer = composer,
            Genre = genre,
            Year = year,
            TrackNumber = track,
        };
    }

    /// <summary>A NUL-terminated Latin-1 string, trimmed of the padding a writer may have left.</summary>
    private static string? Latin1Text(ReadOnlySpan<byte> data)
    {
        int end = data.IndexOf((byte)0);

        if (end >= 0)
        {
            data = data[..end];
        }

        var chars = new char[data.Length];

        for (int at = 0; at < data.Length; at++)
        {
            chars[at] = (char)data[at];
        }

        string text = new string(chars).Trim();

        return text.Length == 0 ? null : text;
    }

    /// <summary>The year a date field starts with, which <c>ICRD</c> usually is.</summary>
    private static int? Year(string? text) =>
        text is { Length: >= 4 } && int.TryParse(text[..4], out int year) ? year : null;

    /// <summary>The leading number of a "3/12"-shaped field.</summary>
    private static int? Number(string? text)
    {
        if (text is null)
        {
            return null;
        }

        int slash = text.IndexOf('/');
        string value = (slash < 0 ? text : text[..slash]).Trim();

        return int.TryParse(value, out int number) && number > 0 ? number : null;
    }

    /// <summary>
    /// Refuses the widths and formats this decoder cannot read, and says how each sample is stored.
    /// </summary>
    private static RawPcmEncoding Validate(ushort format, int bitsPerSample, out int bytesPerSample)
    {
        if (format == FormatPcm && bitsPerSample is not (8 or 16 or 24 or 32))
        {
            throw new NotSupportedException($"A {bitsPerSample}-bit PCM WAV file is not supported.");
        }

        if (format == FormatFloat && bitsPerSample != 32)
        {
            throw new NotSupportedException($"A {bitsPerSample}-bit floating point WAV file is not supported.");
        }

        if (format is not (FormatPcm or FormatFloat))
        {
            throw new NotSupportedException(
                $"WAV format {format} is compressed, and this version decodes uncompressed audio only.");
        }

        bytesPerSample = bitsPerSample / 8;

        return format == FormatFloat
            ? RawPcmEncoding.Float32
            : bitsPerSample switch
            {
                8 => RawPcmEncoding.Int8,
                16 => RawPcmEncoding.Int16,
                24 => RawPcmEncoding.Int24,
                _ => RawPcmEncoding.Int32,
            };
    }

    /// <summary>Reads a <c>fmt </c> chunk, including the extensible form that wraps the real tag.</summary>
    private static void ReadFormat(
        ReadOnlySpan<byte> payload,
        out ushort format,
        out int channels,
        out int sampleRate,
        out int bitsPerSample)
    {
        if (payload.Length < 16)
        {
            throw new InvalidDataException("The format chunk is too short.");
        }

        format = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload);
        channels = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]);
        sampleRate = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        bitsPerSample = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload[14..]);

        if (format == FormatExtensible)
        {
            // WAVE_FORMAT_EXTENSIBLE: the real format is the first two bytes of the sub-format GUID at
            // offset 24 - a four-byte format tag with two bytes of padding - and the twelve bytes after
            // that identify the audio API rather than the encoding.
            if (payload.Length < 40)
            {
                throw new InvalidDataException("The extensible format chunk is too short.");
            }

            for (int i = 0; i < SubFormatTail.Length; i++)
            {
                if (payload[28 + i] != SubFormatTail[i])
                {
                    throw new NotSupportedException("The extensible format uses an unknown sub-format.");
                }
            }

            format = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload[24..]);
        }

        if (channels < 1 || channels > 16)
        {
            throw new NotSupportedException($"A WAV file with {channels} channels is not supported.");
        }

        if (sampleRate is < 1000 or > 384000)
        {
            throw new NotSupportedException($"A sample rate of {sampleRate} Hz is not supported.");
        }
    }

    /// <summary>Steps over the padding byte an odd-sized chunk is followed by, if the stream has one.</summary>
    private static async ValueTask SkipPaddingAsync(
        Stream stream,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        if ((chunkSize & 1) == 0)
        {
            return;
        }

        var pad = new byte[1];

        await stream.ReadAsync(pad.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
    }

    private static bool Tag(ReadOnlySpan<byte> data, int offset, string tag) =>
        data.Slice(offset, 4).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(tag));
}
