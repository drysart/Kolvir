namespace Kolvir.Feature.Audio;

/// <summary>
/// The offline driver: the same renderer, no sink, no thread, and a fixed number of frames to
/// produce.
/// </summary>
/// <remarks>
/// <para>
/// A rendering loop over the same <see cref="GraphRenderer"/> a device uses, which is what makes a
/// bug found offline the real bug. There is nothing to pace: offline rendering is meant to be
/// faster than realtime, and a file is as long as it was asked to be rather than as long as its
/// tail keeps sounding.
/// </para>
/// <para>
/// The public surface is a task because an hour of audio takes minutes; the synchronous loop stays
/// available internally, because that is what a test steps to keep its own determinism.
/// </para>
/// </remarks>
internal sealed class OfflineDriver : IAudioDriver
{
    private readonly AudioContext _context;
    private readonly int _lengthFrames;
    private AudioBuffer? _result;
    private bool _rendering;

    /// <summary>Builds a driver for one offline context.</summary>
    /// <param name="context">The context whose renderer it drives.</param>
    /// <param name="lengthFrames">How many frames the render produces.</param>
    public OfflineDriver(AudioContext context, int lengthFrames)
    {
        _context = context;
        _lengthFrames = lengthFrames;
    }

    /// <inheritdoc/>
    public string Path => "offline";

    /// <inheritdoc/>
    public TimeSpan BaseLatency => TimeSpan.Zero;

    /// <inheritdoc/>
    public AudioLatency OutputLatency => new(TimeSpan.Zero, isEstimate: true);

    /// <inheritdoc/>
    public Task ResumeAsync(AudioContext context)
    {
        context.TransitionTo(AudioContextState.Running);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task SuspendAsync(AudioContext context)
    {
        context.TransitionTo(AudioContextState.Suspended);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task CloseAsync(AudioContext context) => Task.CompletedTask;

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    /// <summary>Renders the whole buffer, on a pool thread.</summary>
    public Task<AudioBuffer> StartRenderingAsync()
    {
        lock (this)
        {
            if (_rendering)
            {
                throw new InvalidOperationException("An offline context renders once; this one has already started.");
            }

            _rendering = true;
        }

        return Task.Run(RenderToBuffer);
    }

    /// <summary>
    /// Renders the whole buffer on the calling thread, which is how a test steps it.
    /// </summary>
    public AudioBuffer RenderToBuffer()
    {
        var buffer = new AudioBuffer(_context.ChannelCount, _lengthFrames, _context.SampleRate);
        int channels = _context.ChannelCount;
        int quanta = (_lengthFrames + AudioGraphConstants.FramesPerQuantum - 1) / AudioGraphConstants.FramesPerQuantum;

        for (int quantum = 0; quantum < quanta; quantum++)
        {
            int offsetFrames = quantum % AudioGraphConstants.QuantaPerBlock;

            _context.Renderer.RenderQuantum();
            CopyQuantum(buffer, channels, quantum, offsetFrames);
        }

        _result = buffer;
        return buffer;
    }

    private unsafe void CopyQuantum(AudioBuffer buffer, int channels, int quantum, int offsetFrames)
    {
        float* block = _context.Renderer.BlockStart;
        int first = quantum * AudioGraphConstants.FramesPerQuantum;
        int frames = Math.Min(AudioGraphConstants.FramesPerQuantum, _lengthFrames - first);

        for (int channel = 0; channel < channels; channel++)
        {
            float* destination = buffer.GetChannelPointer(channel);

            for (int frame = 0; frame < frames; frame++)
            {
                // The block holds two quanta, so the second quantum's frames start one quantum in
                // rather than at frame one. Reading it as `frame 1` silently shifts half the output.
                int source = ((offsetFrames * AudioGraphConstants.FramesPerQuantum) + frame) * channels + channel;
                destination[first + frame] = block[source];
            }
        }
    }
}
