using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Flac;

/// <summary>
/// A FLAC file decoded as it plays: the same frames a whole load decodes, read one block at a time
/// from a stream the clip keeps open.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its duration is the stream information's sample count</b>, which every FLAC declares in its
/// header - so a streamed FLAC has an exact length without any of the work streaming exists to avoid.
/// </para>
/// <para>
/// <b>It seeks by rebuilding the decoder, because PureFlac cannot be repositioned.</b> The decoder takes
/// a stream, reads the marker and the metadata, and then only moves forwards: there is no <c>Seek</c>,
/// no <c>Reset</c>, and <c>SamplesDecoded</c> is read-only. What it does allow is being
/// <em>constructed</em> somewhere else in the file, given a stream that begins with the <c>fLaC</c>
/// marker and <c>STREAMINFO</c> - so a seek is a fresh decoder over
/// <see cref="FlacSeekIndex.Prefix"/> followed by the bytes from a frame boundary, and the boundary
/// comes from the file's <c>SEEKTABLE</c> or from walking frame headers. It works because a FLAC frame
/// carries its own sample number and is independently decodable.
/// </para>
/// <para>
/// <b>It can seek exactly when its stream can.</b> <see cref="CanSeek"/> is a fact about the source, as
/// it is for the MPEG decoder: a forward-only stream has nothing to reposition, and <see cref="Seek"/>
/// throws rather than lying.
/// </para>
/// <para>
/// <b>One thread touches this.</b> The feeder calls <see cref="Read"/> and <see cref="Seek"/>; the
/// render thread never does. It does not own the stream: the clip does, and closing that stream is how
/// a read parked on a stalled transfer is aborted.
/// </para>
/// <para>
/// <b>A rebuild holds a prefix and a position, never the tail.</b> That is the rule for everything on
/// the streamed path. The tail of a track is read from the stream as the decoder asks for it, because
/// copying it would make a seek back to the start of a large file cost the whole file - on every
/// scrubber tick - which is the cost streaming exists to avoid.
/// </para>
/// </remarks>
internal sealed class FlacStreamingDecoder : IAudioStreamDecoder
{
    private readonly Stream _stream;
    private readonly FlacSeekIndex? _index;
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly int _sampleRate;
    private readonly long _declared;
    private readonly TimeSpan? _duration;
    private readonly byte[] _bytes;

    private PureFlac.FlacStreamDecoder _decoder;
    private PrefixStream? _prefixed;
    private bool _disposed;

    /// <summary>Opens a decoder over a stream this provider claimed.</summary>
    /// <param name="stream">The stream, which this does not own.</param>
    public FlacStreamingDecoder(Stream stream)
    {
        _stream = stream;

        // The index is read first, because reading it rewinds the stream and the decoder is about to
        // read those same bytes for itself.
        _index = FlacSeekIndex.Read(stream);

        _decoder = new PureFlac.FlacStreamDecoder(stream, leaveOpen: true);

        _channels = _decoder.Channels;
        _bytesPerSample = _decoder.BytesPerSample;
        _sampleRate = _decoder.SampleRate;
        _declared = _decoder.StreamInfo.TotalSamples;

        if (_channels < 1 || _sampleRate < 1000)
        {
            _decoder.Dispose();

            throw new AudioFormatException("FLAC");
        }

        _duration = _declared > 0
            ? TimeSpan.FromSeconds((double)_declared / _sampleRate)
            : null;

        Format = new AudioFormat(_sampleRate, _channels);

        // 1024 frames of scratch, reused: the decoder is asked for as much as a block holds and the
        // node's ring decides where it goes.
        _bytes = new byte[1024 * _channels * _bytesPerSample];
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public TimeSpan? Duration => _duration;

    /// <summary>
    /// Empty: FLAC carries Vorbis comments, and this package reads the stream information rather than
    /// the comments. That is the honest answer rather than a field saying "unknown", and the tag work
    /// a later version adds belongs in the same place the MP3 provider keeps its own.
    /// </summary>
    public AudioTags Tags => AudioTags.Empty;

    /// <inheritdoc />
    public string Codec => "FLAC";

    /// <inheritdoc />
    public bool CanSeek => _stream.CanSeek;

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        if (_disposed || destination.Length == 0)
        {
            return 0;
        }

        int wanted = Math.Min(destination.Length, _bytes.Length / _bytesPerSample) * _bytesPerSample;
        int read = _decoder.Read(_bytes.AsSpan(0, wanted));

        if (read <= 0)
        {
            return 0;
        }

        int count = Math.Min(read / _bytesPerSample, destination.Length);
        var bytes = _bytes.AsSpan(0, read);

        for (int at = 0; at < count; at++)
        {
            var value = bytes.Slice(at * _bytesPerSample, _bytesPerSample);

            destination[at] = _bytesPerSample switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(value) / 32768f,
                3 => ((value[0] << 8) | (value[1] << 16) | (value[2] << 24)) / 2147483648f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(value) / 2147483648f,
            };
        }

        return count;
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The source cannot seek.</exception>
    /// <remarks>
    /// The frame containing the requested sample is found first - from the file's seek table or by
    /// walking frame headers - and the decoder is rebuilt there. The samples between that frame's start
    /// and the requested one are decoded and dropped, so the next <see cref="Read"/> returns the sample
    /// that was asked for, exactly, as every other decoder in this feature does.
    /// </remarks>
    public void Seek(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!CanSeek)
        {
            throw new NotSupportedException("This stream cannot seek, so a FLAC decoder over it cannot.");
        }

        long target = position <= TimeSpan.Zero
            ? 0
            : (long)Math.Round(position.TotalSeconds * _sampleRate);

        if (_declared > 0 && target >= _declared)
        {
            target = _declared - 1;
        }

        if (_index is null || !_index.TryLocate(_stream, target, out long offset, out long start) || start > target)
        {
            // No boundary at or before the target: the only place left is the beginning, which is
            // correct and slow. The index promises a boundary at or before the target, and this is
            // where that promise is kept rather than assumed - a boundary past the target would make
            // the skip below negative, and a negative skip is not a small error, it is the wrong place.
            offset = 0;
            start = 0;
        }

        Rebuild(offset, start);

        // That boundary is at or before the target, so this decodes forwards by less than one frame
        // rather than passing over the file.
        Skip(target - start);
    }

    /// <summary>Replaces the decoder with one that begins at <paramref name="offset"/> in the file.</summary>
    /// <param name="offset">Where in the file the new decoder starts.</param>
    /// <param name="startSample">The sample that offset begins at, which the new STREAMINFO must declare.</param>
    private void Rebuild(long offset, long startSample)
    {
        _decoder.Dispose();
        DisposePrefixed();

        // A located boundary is meant to be a frame start, and a decoder built anywhere else throws
        // rather than misplacing the seek - so the marker is checked here. A boundary that does not
        // hold up costs a slow, correct start from the beginning instead of a failed seek.
        if (offset <= 0 || _index is null || !StartsFrame(offset))
        {
            _stream.Position = 0;
            _decoder = new PureFlac.FlacStreamDecoder(_stream, leaveOpen: true);

            return;
        }

        var prefix = _index.Prefix.ToArray();

        if (_declared > 0)
        {
            // The stream information has to describe the stream it is attached to. It says the file's
            // total sample count, and a decoder built over the tail alone would go looking for frames
            // that are not there and refuse the file - so the count becomes what is left of the file
            // from this frame. Rewritten in a copy, because the index is used again by the next seek.
            const int packedOffset = 18;              // fLaC, the block header, and STREAMINFO's first ten bytes
            const ulong SampleCountMask = 0xF_FFFF_FFFF;

            ulong packed = BinaryPrimitives.ReadUInt64BigEndian(prefix.AsSpan(packedOffset));
            ulong remaining = (ulong)Math.Max(0, _declared - startSample) & SampleCountMask;

            BinaryPrimitives.WriteUInt64BigEndian(
                prefix.AsSpan(packedOffset),
                (packed & ~SampleCountMask) | remaining);
        }

        // Wrapped, not copied: the tail of a track is read from the stream as the decoder asks for it,
        // so a seek costs the frame it lands on rather than the file it leaves behind. Copying here
        // would make a seek back to the start of a 50 MB file cost 50 MB, which is the whole reason a
        // streamed decoder exists.
        _stream.Position = offset;
        _prefixed = new PrefixStream(prefix, _stream);
        _decoder = new PureFlac.FlacStreamDecoder(_prefixed, leaveOpen: true);
    }

    /// <summary>Releases the wrapper from the previous rebuild, which never owns the stream.</summary>
    private void DisposePrefixed()
    {
        _prefixed?.Dispose();
        _prefixed = null;
    }

    /// <summary>Whether a frame begins at <paramref name="offset"/>, by its 14-bit sync code.</summary>
    /// <param name="offset">The byte offset to look at.</param>
    private bool StartsFrame(long offset)
    {
        Span<byte> sync = stackalloc byte[2];

        if (offset + sync.Length > _stream.Length)
        {
            return false;
        }

        _stream.Position = offset;

        return _stream.ReadAtLeast(sync, sync.Length, throwOnEndOfStream: false) == sync.Length
            && sync[0] == 0xFF
            && (sync[1] & 0xFE) == 0xF8;
    }

    /// <summary>Decodes and drops frames, which is what reaches the exact sample asked for.</summary>
    /// <param name="frames">How many frames to drop, which is what the boundary was short by.</param>
    private void Skip(long frames)
    {
        // A negative skip would be a boundary past the target, which <see cref="Seek"/> refuses to
        // reach. Silently doing nothing would leave the decoder ahead of where it was asked to be.
        ArgumentOutOfRangeException.ThrowIfNegative(frames);

        var block = new float[4096 * _channels];
        long remaining = frames * _channels;

        while (remaining > 0)
        {
            int wanted = (int)Math.Min(remaining, block.Length);
            int read = Read(block.AsSpan(0, wanted));

            if (read <= 0)
            {
                return;
            }

            remaining -= read;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _decoder.Dispose();
        DisposePrefixed();
    }
}
