namespace Kolvir.Feature.Audio;

/// <summary>
/// The RIFF WAVE decoder, as a provider in the list rather than a special case in front of it: the
/// uncompressed format this package ships, written in managed code so a beep costs nothing native.
/// </summary>
/// <remarks>
/// <para>
/// <b>WAV is not a fallback.</b> It is registered by the same <c>AddAudio()</c> that registers
/// everything else and goes through the identical claim-and-create path, so a caller cannot tell a
/// WAV from a format that arrives later as a package except by
/// <see cref="AudioClipData.Codec"/>. There is no second entry point and no branch in front of the
/// list: a factory built without this provider reads no WAV, which is the honest reading of "the list
/// is what this factory knows".
/// </para>
/// <para>
/// <b>Everything it accepts becomes planar float in [-1, 1].</b> 8-, 16-, 24- and 32-bit integers are
/// scaled on the way in and 32-bit floats pass through unclamped, which is the format the graph
/// renders and the sinks hand to a device. A file it cannot read throws rather than loading as
/// silence, which is the difference between a mistake an application can see and one it cannot.
/// </para>
/// <para>
/// <b>It is a sequential reader.</b> RIFF chunks are forward-only and the stream it is handed may not
/// seek, so it reads the stream once, from the beginning, and never looks back. A <c>data</c> chunk
/// whose size is unknown - the length a writer declares when it is still writing, which is what a live
/// capture is - is read to the end of the stream, and the decoded audio is bounded by
/// <see cref="AudioClipFactory.DefaultBufferLimit"/> on the way.
/// </para>
/// </remarks>
public sealed class WavAudioFormatProvider : AudioFormatProvider
{
    /// <summary>The provider an application registers, and the one <c>AddAudio()</c> registers.</summary>
    public static WavAudioFormatProvider Shared { get; } = new();

    private const string CodecName = "WAV";

    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    /// <summary>A <c>fmt </c> chunk larger than this is a broken file rather than a format list.</summary>
    private const int MaxFormatChunk = 64 * 1024;

    // The twelve bytes of every KSDATAFORMAT_SUBTYPE_* GUID after its four-byte format tag portion:
    // the tag says PCM or float, and this says it is one of the media-foundation audio subtypes.
    private static readonly byte[] SubFormatTail =
        [0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>
    /// Twelve bytes: <c>RIFF</c>, four bytes of length this provider does not need, then <c>WAVE</c>.
    /// A shorter stream cannot be a WAV, so a short header answers false rather than throwing.
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 12 && Tag(header, 0, "RIFF") && Tag(header, 8, "WAVE");

    /// <inheritdoc />
    /// <remarks>
    /// A caller can declare WAV, which is what a file with a damaged or unusual RIFF header needs; the
    /// declaration is then the whole test, and <see cref="Create"/> is what finds out whether the bytes
    /// agree.
    /// </remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => options is WavOptions;

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The stream is not a WAVE file, or a required chunk is missing.</exception>
    /// <exception cref="NotSupportedException">The file holds a format this provider cannot decode.</exception>
    /// <exception cref="AudioFormatException">The decoded audio exceeded <see cref="AudioClipFactory.DefaultBufferLimit"/>.</exception>
    public override AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options)
    {
        // Options of exactly the load's own type are the load's knobs and have already let the byte
        // test decide; anything else that is not this provider's is another format's declaration,
        // which must fail rather than be ignored.
        if (options is not null && options is not WavOptions && options.GetType() != typeof(AudioLoadOptions))
        {
            throw new ArgumentException(
                $"{Name} cannot apply {options.GetType().Name}: those options declare a different format.",
                nameof(options));
        }

        var riff = new byte[12];

        if (PcmDecoder.ReadUpTo(stream, riff, riff.Length) < riff.Length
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

        while (true)
        {
            var head = new byte[8];
            int read = PcmDecoder.ReadUpTo(stream, head, head.Length);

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

                    if (PcmDecoder.ReadUpTo(stream, payload, payload.Length) < payload.Length)
                    {
                        throw new InvalidDataException("The 'fmt ' chunk runs past the end of the stream.");
                    }

                    ReadFormat(payload, out format, out channels, out sampleRate, out bitsPerSample);
                    haveFormat = true;
                    SkipPadding(stream, chunkSize);
                    break;

                case "data":
                    if (!haveFormat)
                    {
                        throw new InvalidDataException("The stream has audio data before its format.");
                    }

                    return Build(stream, format, channels, sampleRate, bitsPerSample, chunkSize);

                default:
                    // 'LIST', 'fact', 'cue ' and everything else: a WAV file may carry them and this
                    // provider has no use for any of them. An unknown-length one cannot be stepped
                    // over, so it ends the load rather than being guessed at.
                    if (chunkSize < 0)
                    {
                        throw new InvalidDataException($"The '{chunkId}' chunk runs past the end of the stream.");
                    }

                    PcmDecoder.Skip(
                        stream,
                        chunkSize,
                        $"The '{chunkId}' chunk runs past the end of the stream.");
                    SkipPadding(stream, chunkSize);
                    break;
            }
        }

        throw new InvalidDataException(haveFormat
            ? "The stream has no audio data."
            : "The stream has no format chunk.");
    }

    /// <summary>Reads the samples of a <c>data</c> chunk, whose size may or may not be known.</summary>
    private static AudioClipData Build(
        Stream stream,
        ushort format,
        int channels,
        int sampleRate,
        int bitsPerSample,
        int dataBytes)
    {
        var encoding = Validate(format, bitsPerSample, out int bytesPerSample);
        int frameBytes = bytesPerSample * channels;

        if (dataBytes >= 0)
        {
            int frames = dataBytes / frameBytes;

            if (frames == 0)
            {
                throw new InvalidDataException("The stream has no audio frames.");
            }

            return PcmDecoder.FillNew(
                stream,
                encoding,
                frameBytes,
                channels,
                sampleRate,
                frames,
                CodecName,
                "The 'data' chunk runs past the end of the stream.");
        }

        // The writer did not know how long the audio would be, so neither does this: the frames are
        // accumulated and copied once into the buffer that is finally allocated.
        return PcmDecoder.Accumulate(stream, encoding, frameBytes, channels, sampleRate, CodecName);
    }

    /// <summary>
    /// Refuses the widths and formats this provider cannot decode, and says how each sample is stored.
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
    private static void SkipPadding(Stream stream, int chunkSize)
    {
        if ((chunkSize & 1) == 0)
        {
            return;
        }

        _ = stream.ReadByte();
    }

    private static bool Tag(ReadOnlySpan<byte> data, int offset, string tag) =>
        data.Slice(offset, 4).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(tag));
}
