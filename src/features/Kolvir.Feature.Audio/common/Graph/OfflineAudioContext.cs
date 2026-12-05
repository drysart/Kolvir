namespace Kolvir.Feature.Audio;

/// <summary>
/// A context that renders a fixed number of frames as fast as it can, into a buffer rather than a
/// device.
/// </summary>
/// <remarks>
/// <para>
/// The same nodes and the same renderer as a realtime context, so a graph sounds the same offline
/// as it does on a device, and a bug found in a test is the real bug. What is missing is the clock:
/// offline rendering produces exactly the frames it was asked for, because a render whose length
/// depended on when the tails decayed would make every rendering test pin an implementation detail.
/// </para>
/// <para>
/// The render returns a task rather than the buffer because an hour of audio takes minutes to
/// produce. A test that wants to step the graph a quantum at a time uses the synchronous loop
/// instead, which is the seam the whole deterministic test strategy rests on.
/// </para>
/// </remarks>
public sealed class OfflineAudioContext : AudioContext
{
    /// <summary>Creates a context that will render one fixed-length buffer.</summary>
    /// <param name="numberOfChannels">How many channels the result has.</param>
    /// <param name="length">How many frames the result has.</param>
    /// <param name="sampleRate">The rate to render at, in Hz.</param>
    public OfflineAudioContext(int numberOfChannels, int length, int sampleRate)
        : base(
            new AudioContextOptions { ChannelCount = numberOfChannels, SampleRate = sampleRate },
            context => new OfflineDriver(context, length))
    {
        Length = length;
    }

    /// <summary>How many frames the result has.</summary>
    public int Length { get; }

    /// <summary>
    /// Renders the whole buffer, on a pool thread, and completes with it.
    /// </summary>
    /// <returns>A task that completes with the rendered buffer.</returns>
    public Task<AudioBuffer> StartRenderingAsync() => Offline.StartRenderingAsync();

    private OfflineDriver Offline => (OfflineDriver)Driver;

    /// <summary>Renders the whole buffer on the calling thread, which is how a test steps it.</summary>
    /// <returns>The rendered buffer.</returns>
    internal AudioBuffer RenderToBuffer() => Offline.RenderToBuffer();
}
