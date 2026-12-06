namespace Kolvir.Feature.Audio;

/// <summary>
/// The bounded ring a streamed clip's feeder fills and the render thread drains: interleaved float
/// frames, in managed memory, with one producer and one consumer.
/// </summary>
/// <remarks>
/// <para>
/// <b>It never blocks and never allocates once it exists.</b> The producer offers frames and is told
/// how many it could place; the consumer asks how many are there and reads them. When there are too
/// few the node plays what it has, zeroes the rest and counts the shortfall as an underrun - a
/// partial quantum is 0.9 ms at 44.1 kHz and inaudible, where a dropped quantum is a click.
/// </para>
/// <para>
/// <b>Frames are numbered absolutely.</b> A frame's number is how many frames have ever been written
/// before it, so a reader can ask for a frame by number, a seek can renumber the ring with
/// <see cref="Clear"/>, and nothing has to be recomputed at a wrap. The index inside the storage is
/// the number masked to the capacity, which is rounded up to a power of two.
/// </para>
/// <para>
/// <b>The ordering is acquire/release on two counts.</b> The producer writes the samples and then
/// publishes the write count; the consumer reads the count and then the samples. One count moves in
/// each direction, so there is nothing to lock and no counter that two threads both write.
/// </para>
/// </remarks>
internal sealed class AudioStreamRing
{
    private readonly float[] _data;
    private readonly int _channels;
    private readonly int _capacity;
    private readonly int _mask;

    private long _read;
    private long _write;

    /// <summary>Creates a ring for <paramref name="channels"/> channels of <paramref name="capacityFrames"/> frames.</summary>
    /// <param name="channels">How many channels each frame has.</param>
    /// <param name="capacityFrames">How many frames the ring holds; rounded up to a power of two.</param>
    public AudioStreamRing(int channels, int capacityFrames)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityFrames, 1);

        int capacity = 1;

        while (capacity < capacityFrames)
        {
            capacity <<= 1;
        }

        _channels = channels;
        _capacity = capacity;
        _mask = capacity - 1;
        _data = new float[capacity * channels];
    }

    /// <summary>How many channels each frame has.</summary>
    public int Channels => _channels;

    /// <summary>How many frames the ring holds before it is full.</summary>
    public int CapacityFrames => _capacity;

    /// <summary>How many frames have ever been written, which is the number the next one will have.</summary>
    public long WrittenFrames => Volatile.Read(ref _write);

    /// <summary>
    /// How many frames have been consumed, which is the number of the oldest frame still readable.
    /// </summary>
    public long ReadFrames => Volatile.Read(ref _read);

    /// <summary>How many frames are waiting to be read.</summary>
    public long AvailableFrames
    {
        get
        {
            long write = Volatile.Read(ref _write);
            long read = Volatile.Read(ref _read);

            return write - read;
        }
    }

    /// <summary>How many frames would fit before the ring is full.</summary>
    public long FreeFrames => _capacity - AvailableFrames;

    /// <summary>Appends interleaved frames, as many as fit.</summary>
    /// <param name="interleaved">Whole frames, interleaved by channel.</param>
    /// <returns>
    /// How many frames were written, which is fewer than offered only when the ring filled up.
    /// </returns>
    public int Write(ReadOnlySpan<float> interleaved)
    {
        int offered = interleaved.Length / _channels;

        if (offered <= 0)
        {
            return 0;
        }

        long write = Volatile.Read(ref _write);
        long read = Volatile.Read(ref _read);
        int free = (int)Math.Min(offered, _capacity - (write - read));

        if (free <= 0)
        {
            return 0;
        }

        for (int frame = 0; frame < free; frame++)
        {
            int at = (int)((write + frame) & _mask) * _channels;
            interleaved.Slice(frame * _channels, _channels).CopyTo(_data.AsSpan(at, _channels));
        }

        // Publish the data before the count that makes it reachable.
        Volatile.Write(ref _write, write + free);

        return free;
    }

    /// <summary>One sample of one frame, by absolute frame number.</summary>
    /// <param name="frame">The frame's number, which the caller has checked is readable.</param>
    /// <param name="channel">The channel, from 0.</param>
    public float Sample(long frame, int channel) =>
        _data[((int)(frame & _mask) * _channels) + channel];

    /// <summary>Releases every frame numbered below <paramref name="frame"/>.</summary>
    /// <param name="frame">The number of the oldest frame the reader still needs.</param>
    public void AdvanceTo(long frame)
    {
        long read = Volatile.Read(ref _read);
        long write = Volatile.Read(ref _write);
        long target = Math.Min(frame, write);

        if (target > read)
        {
            Volatile.Write(ref _read, target);
        }
    }

    /// <summary>Empties the ring and renumbers it, which is what a seek does.</summary>
    /// <param name="frame">The number of the next frame that will be written.</param>
    public void Clear(long frame)
    {
        Volatile.Write(ref _read, frame);
        Volatile.Write(ref _write, frame);
    }
}
