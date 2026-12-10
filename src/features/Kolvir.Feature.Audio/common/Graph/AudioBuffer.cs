namespace Kolvir.Feature.Audio;

/// <summary>
/// A block of PCM audio: non-interleaved float planes, one plane per channel.
/// </summary>
/// <remarks>
/// <para>
/// The graph's unit of audio, and the thing an offline render produces. Planes rather than an
/// interleaved block because that is what every node wants - per-channel filter state, per-channel
/// mixing - and because the interleave happens exactly once, in the destination, on the way to a
/// device.
/// </para>
/// <para>
/// <b>The samples are in native memory.</b> <see cref="GetChannelData"/> returns a span over that
/// memory rather than over an array, so the block a node reads cannot be paused by a garbage
/// collection the application caused, and so a buffer that a native render core might own later is
/// already in the shape one would want.
/// </para>
/// <para>
/// A buffer is shared rather than copied, which is why it is disposable: an application that
/// disposes one while a node is still reading it is making the same mistake as disposing an image
/// under a control that is drawing it.
/// </para>
/// </remarks>
public sealed class AudioBuffer : IDisposable
{
    private unsafe float* _planes;
    private readonly int _numberOfChannels;
    private readonly int _length;
    private readonly int _sampleRate;

    /// <summary>
    /// Allocates a silent buffer.
    /// </summary>
    /// <param name="numberOfChannels">How many channels, at least one.</param>
    /// <param name="length">How many frames, at least one.</param>
    /// <param name="sampleRate">The rate the samples are at, in Hz.</param>
    /// <remarks>
    /// <para>
    /// Public because a decoder in another assembly has to allocate the one buffer type the graph
    /// reads: an audio format is a package of its own, and the alternative was a factory method that
    /// would exist only for packages to call. A context still hands its own buffers out through
    /// <see cref="AudioContext.CreateBuffer"/>, which is the shape the specification uses.
    /// </para>
    /// <para>
    /// Nothing about the safety story changes: the memory is native memory, allocated
    /// once, and it is still the caller's job not to free a buffer a node is reading.
    /// </para>
    /// </remarks>
    public unsafe AudioBuffer(int numberOfChannels, int length, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(numberOfChannels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);

        _numberOfChannels = numberOfChannels;
        _length = length;
        _sampleRate = sampleRate;
        _planes = NativeAudioMemory.AllocateZeroed<float>(checked(numberOfChannels * length));
    }

    /// <summary>How many channels the buffer has.</summary>
    public int NumberOfChannels => _numberOfChannels;

    /// <summary>How many frames each channel holds, which is one sample per channel.</summary>
    public int Length => _length;

    /// <summary>The rate the samples are at, in Hz.</summary>
    public int SampleRate => _sampleRate;

    /// <summary>How long the buffer lasts when played at its own rate.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds((double)_length / _sampleRate);

    /// <summary>
    /// One channel's samples, writable, in native memory.
    /// </summary>
    /// <param name="channel">The channel, from 0.</param>
    /// <remarks>
    /// The span stays valid until the buffer is disposed. Writing to it is how a buffer is filled;
    /// a node reading it during a render must not be doing so while the application writes, which
    /// is the same rule as any other shared audio buffer.
    /// </remarks>
    public unsafe Span<float> GetChannelData(int channel)
    {
        ObjectDisposedException.ThrowIf(_planes is null, this);

        if ((uint)channel >= (uint)_numberOfChannels)
        {
            throw new ArgumentOutOfRangeException(
                nameof(channel),
                channel,
                $"The buffer has {_numberOfChannels} channel(s).");
        }

        return new Span<float>(_planes + ((long)channel * _length), _length);
    }

    /// <summary>The first sample of one channel, which is what a reader needs.</summary>
    /// <param name="channel">The channel, from 0.</param>
    internal unsafe float* GetChannelPointer(int channel) =>
        _planes + ((long)channel * _length);

    /// <summary>The first sample of the first channel, which is where the planes begin.</summary>
    /// <remarks>
    /// Planar and contiguous: one channel's frames follow the previous channel's, so this one address is
    /// the whole buffer to anything that wants to copy it - a native graph building a source from it, for
    /// one. It is unmanaged memory the buffer owns, so the address does not move.
    /// </remarks>
    internal unsafe IntPtr Planes => (IntPtr)_planes;

    /// <summary>Releases the buffer's memory.</summary>
    public void Dispose()
    {
        unsafe
        {
            NativeAudioMemory.Free(ref _planes);
        }
    }
}
