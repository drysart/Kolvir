using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Flac;

/// <summary>
/// Where the frames of a FLAC file are, so a seek can jump instead of decoding from the beginning.
/// </summary>
/// <remarks>
/// <para>
/// <b>PureFlac cannot seek, and cannot be reset.</b> Its decoder is constructed over a stream, reads
/// the <c>fLaC</c> marker and the metadata blocks, and then only ever moves forwards: there is no
/// <c>Seek</c>, no <c>Reset</c>, and <c>SamplesDecoded</c> is read-only. What it does permit is being
/// <em>constructed</em> somewhere else in the file, given a stream that begins with the marker and
/// <c>STREAMINFO</c> followed by the bytes from a frame boundary - measured, not assumed: a decoder
/// built that way from frame four of a nine-frame file returns frame four's samples exactly. So this
/// class answers the only question a seek has left, which is where that boundary is.
/// </para>
/// <para>
/// <b>A seek table first, because that is what it is for.</b> A <c>SEEKTABLE</c> block is a list of
/// sample numbers and the byte offsets their frames start at - this question answered in advance by
/// whoever wrote the file - so when there is one it costs no probes at all.
/// </para>
/// <para>
/// <b>Otherwise the file is bisected, and a probe is validated rather than assumed.</b> Every FLAC frame
/// begins with a sync code and carries its own frame or sample number behind a CRC-8 over the header, so
/// a byte offset can be turned into an exact <c>(offset, sample)</c> pair: scan forward for a sync,
/// parse the header, require the checksum to match, and then require the <em>next</em> frame to parse
/// and to begin exactly where this one's block size says it should. A false sync passes that once in a
/// few tens of thousands of probes instead of once in 256, which is what makes the resulting pairs
/// trustworthy - and being monotone in the byte offset, they support bisection.
/// </para>
/// <para>
/// <b>Three things make it fast.</b> FLAC is close to constant-bitrate, so the target's proportion of
/// the sample count is tried at the same proportion of the audio's bytes before any bisecting, which
/// lands within a frame or two for most files. Every probe's exact pair is cached, so the second seek
/// near the first - which is what dragging a scrubber is - converges in one or two probes. And a
/// bisection is only entered when the estimate was wrong.
/// </para>
/// <para>
/// <b>Nothing here is guessed.</b> A header that fails its checksum is not a frame, a probe that finds
/// no header is not a position, and a file whose metadata cannot be read has no index rather than a
/// wrong one - in which case the caller rebuilds at the beginning and decodes forwards, which is slow
/// and correct.
/// </para>
/// </remarks>
internal sealed class FlacSeekIndex
{
    /// <summary>The metadata block type of a seek table.</summary>
    private const int SeekTableType = 3;

    /// <summary>The metadata block type of the stream information every file starts with.</summary>
    private const int StreamInfoType = 0;

    /// <summary>A seek point's sample number is all ones when the entry is a placeholder.</summary>
    private const long Placeholder = -1;

    /// <summary>How far to look for the next frame header before deciding there is not one.</summary>
    private const int BackWindow = 16 * 1024;
    private const int WindowSize = 128 * 1024;

    /// <summary>How many probes one search may spend before giving up and returning its lower bound.</summary>
    private const int ProbeBudget = 32;

    /// <summary>The probes that have been validated so far, ascending by byte offset.</summary>
    private readonly List<(long Offset, long Sample)> _cache = [];
    private byte[]? _window;
    private long _windowStart;
    private int _windowCount;

    private FlacSeekIndex(
        byte[] prefix,
        long audioStart,
        List<(long Sample, long Offset)> points,
        long totalSamples,
        int minBlockSize)
    {
        Prefix = prefix;
        AudioStart = audioStart;
        Points = points;
        TotalSamples = totalSamples;
        MinBlockSize = minBlockSize;
    }

    /// <summary>
    /// The <c>fLaC</c> marker and a single <c>STREAMINFO</c> block, which is the whole of what a decoder
    /// needs before the first frame and small enough to keep.
    /// </summary>
    public byte[] Prefix { get; }

    /// <summary>Where the first frame starts, past every metadata block.</summary>
    /// <remarks>
    /// Not a fixed offset: <c>VORBIS_COMMENT</c>, <c>PICTURE</c> and <c>PADDING</c> blocks sit in front of
    /// the audio, and a picture can be megabytes.
    /// </remarks>
    public long AudioStart { get; }

    /// <summary>The seek table's points, ascending by sample, or empty when the file has none.</summary>
    public IReadOnlyList<(long Sample, long Offset)> Points { get; }

    /// <summary>The sample count the file declares, which is the sample axis of the search.</summary>
    public long TotalSamples { get; }

    /// <summary>The smallest block the file declares, which is how far a bisection has to narrow.</summary>
    public int MinBlockSize { get; }

    /// <summary>How many probes the last <see cref="TryLocate"/> spent, which is zero for a seek table.</summary>
    public int Probes { get; private set; }

    /// <summary>Reads the metadata from the start of <paramref name="stream"/> and reports what it says.</summary>
    /// <param name="stream">The stream, positioned at the start.</param>
    /// <returns>The index, or null when the stream does not begin like a FLAC file.</returns>
    /// <remarks>
    /// The stream is left where it was found, because the caller is about to hand it to a decoder that
    /// reads from the beginning. A file with something in front of its <c>fLaC</c> marker - a
    /// non-standard ID3v2 tag, say - gets no index rather than a misread one, and seeks from the start.
    /// </remarks>
    public static FlacSeekIndex? Read(Stream stream)
    {
        if (!stream.CanSeek)
        {
            return null;
        }

        Span<byte> marker = stackalloc byte[4];
        Span<byte> header = stackalloc byte[4];
        var prefix = new List<byte>(42);
        var points = new List<(long Sample, long Offset)>();
        long position = stream.Position;
        long audioStart;
        long totalSamples = 0;
        int minBlockSize = 0;

        try
        {
            stream.Position = 0;

            if (stream.ReadAtLeast(marker, marker.Length, throwOnEndOfStream: false) < marker.Length
                || marker[0] != (byte)'f'
                || marker[1] != (byte)'L'
                || marker[2] != (byte)'a'
                || marker[3] != (byte)'C')
            {
                return null;
            }

            prefix.AddRange(marker.ToArray());

            bool first = true;
            bool last = false;

            while (!last)
            {
                if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
                {
                    return null;
                }

                last = (header[0] & 0x80) != 0;
                int type = header[0] & 0x7F;
                int length = (header[1] << 16) | (header[2] << 8) | header[3];

                if (first && type != StreamInfoType)
                {
                    // Every FLAC begins with STREAMINFO, and a decoder cannot be constructed without it.
                    return null;
                }

                first = false;

                var data = new byte[length];

                if (length > 0 && stream.ReadAtLeast(data, length, throwOnEndOfStream: false) < length)
                {
                    return null;
                }

                if (type == StreamInfoType)
                {
                    // Re-emitted as the only metadata block, so the synthesized stream is a valid FLAC
                    // whatever the original held: a picture block is megabytes the decoder does not
                    // need to be handed again.
                    prefix.Add(0x80);
                    prefix.Add(0);
                    prefix.Add(0);
                    prefix.Add((byte)length);
                    prefix.AddRange(data);

                    if (data.Length >= 18)
                    {
                        minBlockSize = BinaryPrimitives.ReadUInt16BigEndian(data);

                        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(10));
                        totalSamples = (long)(packed & 0xF_FFFF_FFFF);
                    }
                }

                if (type == SeekTableType)
                {
                    ReadSeekPoints(data, points);
                }
            }

            audioStart = stream.Position;
        }
        finally
        {
            stream.Position = position;
        }

        // Seek table offsets are relative to the first frame, which is only known once the metadata is
        // behind us.
        for (int index = 0; index < points.Count; index++)
        {
            points[index] = (points[index].Sample, audioStart + points[index].Offset);
        }

        return new FlacSeekIndex([.. prefix], audioStart, points, totalSamples, minBlockSize);
    }

    /// <summary>
    /// Finds the frame at or before <paramref name="targetSample"/>: from the seek table when there is
    /// one, and otherwise by estimate and bisection over validated frame headers.
    /// </summary>
    /// <param name="stream">The stream to probe, which is seeked while searching.</param>
    /// <param name="targetSample">The sample the caller wants to start at.</param>
    /// <param name="offset">The byte offset of a frame at or before the target.</param>
    /// <param name="startSample">The sample that frame begins at.</param>
    /// <returns>True when a frame was found; false when the caller should start from the beginning.</returns>
    public bool TryLocate(Stream stream, long targetSample, out long offset, out long startSample)
    {
        offset = AudioStart;
        startSample = 0;
        Probes = 0;

        if (Points.Count > 0)
        {
            bool found = false;

            foreach (var (sample, pointOffset) in Points)
            {
                if (sample > targetSample)
                {
                    break;
                }

                offset = pointOffset;
                startSample = sample;
                found = true;
            }

            // A target before the first point is still served: the first frame is at or before it.
            return found || AudioStart >= 0;
        }

        return TrySearch(stream, targetSample, ref offset, ref startSample);
    }

    /// <summary>Reads the 18-byte entries of a seek table, dropping the placeholders.</summary>
    private static void ReadSeekPoints(ReadOnlySpan<byte> data, List<(long Sample, long Offset)> points)
    {
        for (int at = 0; at + 18 <= data.Length; at += 18)
        {
            long sample = (long)BinaryPrimitives.ReadUInt64BigEndian(data[at..]);
            long point = (long)BinaryPrimitives.ReadUInt64BigEndian(data[(at + 8)..]);

            if (sample == Placeholder || point < 0)
            {
                continue;
            }

            points.Add((sample, point));
        }

        points.Sort((left, right) => left.Sample.CompareTo(right.Sample));
    }

    /// <summary>
    /// Finds the target's frame by estimating from the file's proportions and bisecting from there.
    /// </summary>
    /// <remarks>
    /// The bracket is byte offsets whose samples are known to straddle the target, and every iteration
    /// probes its middle. The invariant that makes this sound is that a validated header's sample
    /// number rises with its offset, which is what a FLAC stream is: frames laid out in sample order.
    /// </remarks>
    private bool TrySearch(Stream stream, long targetSample, ref long offset, ref long startSample)
    {
        long length;

        try
        {
            length = stream.Length;
        }
        catch (NotSupportedException)
        {
            return false;
        }

        long end = length - 4;

        if (end <= AudioStart || TotalSamples <= 0)
        {
            return false;
        }

        // A cached pair from an earlier seek is the best starting point there is, and it is what makes
        // dragging a scrubber cheap: the next drag starts within a frame or two of where it wants to be.
        long low = AudioStart;
        long lowSample = 0;
        long high = end;
        long highSample = TotalSamples;

        foreach (var (cachedOffset, cachedSample) in _cache)
        {
            if (cachedSample <= targetSample && cachedSample >= lowSample)
            {
                low = cachedOffset;
                lowSample = cachedSample;
            }
            else if (cachedSample > targetSample && cachedSample < highSample)
            {
                high = cachedOffset;
                highSample = cachedSample;
            }
        }

        // FLAC is close to constant-bitrate, so the target's share of the samples is, to within a frame
        // or two, its share of the bytes. This is a hint used only to place the first probe.
        long estimate = AudioStart + (long)((double)(end - AudioStart) * targetSample / TotalSamples);
        long middle = Math.Clamp(estimate, low, high);

        for (int probe = 0; probe < ProbeBudget; probe++)
        {
            if (!TryProbe(stream, middle, out long frameOffset, out long frameSample, out long nextSample))
            {
                // No frame holds up anywhere near the probe, which is a stream this index cannot read
                // rather than a position it can narrow to. The last frame it found is still a correct
                // place to start, so the caller decodes forwards from it - slowly, and rightly.
                break;
            }

            if (frameSample > targetSample)
            {
                if (frameOffset <= low)
                {
                    break;
                }

                high = frameOffset;
                highSample = frameSample;
            }
            else if (nextSample > targetSample)
            {
                // The target is in this very frame, so the search is over.
                offset = frameOffset;
                startSample = frameSample;

                Remember(frameOffset, frameSample);

                return true;
            }
            else
            {
                // A validated frame, which is why the lower bound is the frame's own offset and not one
                // byte past it: the answer is a boundary the decoder can be rebuilt on.
                low = frameOffset;
                lowSample = frameSample;

                Remember(frameOffset, frameSample);
            }

            if (high <= low + 1)
            {
                break;
            }

            // Between two known frames the byte that holds a sample is a proportion, so the estimate
            // lands on the frame it wants rather than halfway between the bounds - and with a cached
            // pair on each side that is one probe on a file whose frames are all the same length.
            long predicted = highSample > lowSample
                ? low + (long)((double)(high - low) * (targetSample - lowSample) / (highSample - lowSample))
                : middle;

            long next = Math.Clamp(predicted, low + 1, high - 1);

            if (next == middle)
            {
                next = (low + high) / 2;
            }

            if (next <= low || next >= high || next == middle)
            {
                break;
            }

            middle = next;
        }

        // Out of budget: the lower bound is a real frame at or before the target, so it is a correct -
        // if pessimistic - place to start, and the caller decodes forwards from it.
        offset = low;
        startSample = lowSample;

        return startSample <= targetSample;
    }

    /// <summary>
    /// Reads the frame that contains <paramref name="offset"/>, confirming it with the frame after it.
    /// </summary>
    /// <param name="stream">The stream to probe, which this repositions.</param>
    /// <param name="offset">A byte position in the file, which need not be a frame boundary.</param>
    /// <param name="frameOffset">The byte offset the validated frame starts at.</param>
    /// <param name="sample">The sample that frame begins at.</param>
    /// <param name="nextSample">The sample the following frame begins at.</param>
    /// <returns>True when a frame was validated; false when none was.</returns>
    /// <remarks>
    /// <para>
    /// <b>A probe is a position, not a boundary.</b> An estimate lands wherever it lands, so the window
    /// read here starts a little before the position as well as running after it, and the frame that
    /// counts is the nearest validated header at or before it. Without that, a probe inside a frame
    /// could only answer "nothing here", and the search would have to walk past the frame it wanted.
    /// </para>
    /// <para>
    /// <b>Two headers, not one.</b> A sync code survives 511 of every 512 probe positions by accident,
    /// so the CRC-8 is checked first, which leaves about one in 256 - and then the next frame must parse
    /// as well and must begin exactly where this frame's block size puts it. The last frame of a file
    /// has nothing after it and is accepted only when its block size ends the sample count the stream
    /// information declares, which is what a coincidence in the samples does not manage.
    /// </para>
    /// </remarks>
    private bool TryProbe(Stream stream, long offset, out long frameOffset, out long sample, out long nextSample)
    {
        frameOffset = 0;
        sample = 0;
        nextSample = 0;
        Probes++;

        long windowStart = Math.Max(AudioStart, offset - BackWindow);

        // A probe near the last one is answered from the window already in hand: a search probes where
        // it just probed, and re-reading a window per probe would make a scrubber tick cost a window
        // per probe rather than a window per seek.
        if (_window is null || offset < _windowStart || offset - _windowStart >= _windowCount - 5)
        {
            if (!LoadWindow(stream, windowStart, windowStart + WindowSize))
            {
                return false;
            }
        }

        int read = _windowCount;
        int relative = (int)Math.Min(Math.Max(0, offset - _windowStart), read - 5);

        return Validate(_window!, read, _windowStart, relative, true, out frameOffset, out sample, out nextSample)
            || Validate(_window!, read, _windowStart, relative + 1, false, out frameOffset, out sample, out nextSample);
    }

    /// <summary>
    /// Makes sure the bytes between two positions are in the probe window, reading only if they are not.
    /// </summary>
    /// <param name="stream">The stream to read from, which is seeked onto the window.</param>
    /// <param name="start">The first byte the search needs.</param>
    /// <param name="end">One past the last byte it may need.</param>
    /// <returns>True when the window holds any bytes.</returns>
    /// <remarks>
    /// The window is kept between probes because a search probes near where it just probed: without
    /// this, a seek would read a fresh window per probe and the cost of a scrubber tick would be
    /// proportional to the size of the window rather than to the frames the decoder reads. It holds a
    /// window, never the tail - the buffer is one allocation for the life of the index and it is the
    /// same size whatever the file.
    /// </remarks>
    private bool LoadWindow(Stream stream, long start, long end)
    {
        if (_window is not null && _windowStart <= start && _windowStart + _windowCount >= end)
        {
            return true;
        }

        long length = Math.Min(end - start, stream.Length - start);

        _window ??= new byte[WindowSize];
        _windowStart = start;
        _windowCount = 0;

        if (length <= 0)
        {
            return false;
        }

        stream.Position = start;
        _windowCount = stream.ReadAtLeast(_window, (int)Math.Min(length, WindowSize), throwOnEndOfStream: false);

        return _windowCount > 0;
    }

    /// <summary>Confirms the nearest frame header in a direction, returning it only if it holds up.</summary>
    /// <param name="buffer">The window of bytes around the probe.</param>
    /// <param name="read">How much of it was filled.</param>
    /// <param name="windowStart">Where in the file the window begins.</param>
    /// <param name="start">The index in the window to begin at.</param>
    /// <param name="backwards">Whether to walk towards the start of the file.</param>
    /// <param name="frameOffset">The byte offset of the frame that validated.</param>
    /// <param name="sample">The sample it begins at.</param>
    /// <param name="nextSample">The sample after it.</param>
    /// <returns>True when a frame at the position held up.</returns>
    private bool Validate(
        byte[] buffer,
        int read,
        long windowStart,
        int start,
        bool backwards,
        out long frameOffset,
        out long sample,
        out long nextSample)
    {
        frameOffset = 0;
        sample = 0;
        nextSample = 0;

        var data = buffer.AsSpan(0, read);
        int step = backwards ? -1 : 1;

        for (int at = backwards ? Math.Min(start, read - 5) : Math.Max(0, start); at >= 0 && at + 5 <= read; at += step)
        {
            if (!TryParseHeader(data, at, out long frameSample, out int blockSize))
            {
                continue;
            }

            if (TryFindHeader(data, at + 5, out _, out long following))
            {
                if (following != frameSample + blockSize)
                {
                    continue;
                }

                frameOffset = windowStart + at;
                sample = frameSample;
                nextSample = following;

                return true;
            }

            if (TotalSamples > 0 && frameSample + blockSize == TotalSamples)
            {
                frameOffset = windowStart + at;
                sample = frameSample;
                nextSample = frameSample + blockSize;

                return true;
            }
        }

        return false;
    }

    /// <summary>Finds the next validated header in a buffer, from <paramref name="start"/>.</summary>
    private static bool TryFindHeader(ReadOnlySpan<byte> data, int start, out long offset, out long sample)
    {
        sample = 0;

        for (int at = Math.Max(0, start); at + 5 <= data.Length; at++)
        {
            if (TryParseHeader(data, at, out sample, out _))
            {
                offset = at;

                return true;
            }
        }

        offset = 0;

        return false;
    }

    /// <summary>Records a validated pair, keeping the cache small and sorted by offset.</summary>
    private void Remember(long offset, long sample)
    {
        foreach (var (cachedOffset, _) in _cache)
        {
            if (cachedOffset == offset)
            {
                return;
            }
        }

        _cache.Add((offset, sample));
        _cache.Sort((left, right) => left.Offset.CompareTo(right.Offset));

        if (_cache.Count > 8)
        {
            _cache.RemoveAt(_cache.Count / 2);
        }
    }

    /// <summary>
    /// Reads the frame header at <paramref name="index"/>, confirming it with its CRC-8.
    /// </summary>
    /// <param name="data">The bytes to read from.</param>
    /// <param name="index">Where to try.</param>
    /// <param name="sample">The sample the frame begins at.</param>
    /// <param name="blockSize">How many samples the frame holds.</param>
    /// <returns>True when the bytes there are a frame header.</returns>
    private static bool TryParseHeader(ReadOnlySpan<byte> data, int index, out long sample, out int blockSize)
    {
        sample = 0;
        blockSize = 0;

        if (index + 5 > data.Length
            || data[index] != 0xFF
            || (data[index + 1] & 0xFE) != 0xF8)
        {
            return false;
        }

        bool variable = (data[index + 1] & 0x01) != 0;
        int sizeBits = (data[index + 2] >> 4) & 0x0F;
        int rateBits = (data[index + 2] >> 1) & 0x0F;
        int channelBits = (data[index + 3] >> 4) & 0x0F;
        int depthBits = (data[index + 3] >> 1) & 0x07;

        if (sizeBits == 0 || rateBits == 0x0F || channelBits > 0b1010 || depthBits == 0b011
            || (data[index + 3] & 0x01) != 0)
        {
            return false;
        }

        int at = index + 4;
        int coded = data[at];

        if (coded == 0)
        {
            return false;
        }

        int length = coded switch
        {
            < 0x80 => 1,
            >= 0xC0 and < 0xE0 => 2,
            >= 0xE0 and < 0xF0 => 3,
            >= 0xF0 and < 0xF8 => 4,
            >= 0xF8 and < 0xFC => 5,
            >= 0xFC and < 0xFE => 6,
            _ => -1,
        };

        if (length < 0 || at + length > data.Length)
        {
            return false;
        }

        long number = length switch
        {
            1 => coded & 0x7F,
            2 => coded & 0x1F,
            3 => coded & 0x0F,
            4 => coded & 0x07,
            5 => coded & 0x03,
            _ => coded & 0x01,
        };

        at++;

        for (int extra = 1; extra < length; extra++)
        {
            if (at >= data.Length || (data[at] & 0xC0) != 0x80)
            {
                return false;
            }

            number = (number << 6) | (long)(data[at] & 0x3F);
            at++;
        }

        if (sizeBits == 6)
        {
            if (at + 1 > data.Length)
            {
                return false;
            }

            blockSize = data[at] + 1;
            at++;
        }
        else if (sizeBits == 7)
        {
            if (at + 2 > data.Length)
            {
                return false;
            }

            blockSize = ((data[at] << 8) | data[at + 1]) + 1;
            at += 2;
        }
        else
        {
            blockSize = sizeBits switch
            {
                1 => 192,
                <= 5 => 576 << (sizeBits - 2),
                _ => 256 << (sizeBits - 8),
            };
        }

        // The sample rate's escape forms sit after the block size's.
        if (rateBits == 0x0C)
        {
            at++;
        }
        else if (rateBits is 0x0D or 0x0E)
        {
            at += 2;
        }

        // The header ends with its CRC-8, over every byte from the sync to here.
        if (at >= data.Length || Crc8(data.Slice(index, at - index)) != data[at])
        {
            return false;
        }

        // A fixed-blocksize stream numbers its frames, a variable-blocksize one numbers its samples -
        // which is the distinction the blocking-strategy bit exists for.
        sample = variable ? number : number * blockSize;

        return true;
    }

    /// <summary>The CRC-8 a frame header carries, polynomial 0x07.</summary>
    private static byte Crc8(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;

        foreach (byte value in bytes)
        {
            crc ^= value;

            for (int bit = 0; bit < 8; bit++)
            {
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
            }
        }

        return crc;
    }
}
