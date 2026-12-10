namespace Kolvir.Feature.Audio;

/// <summary>
/// The context's output: everything that reaches a speaker passes through one of these.
/// </summary>
/// <remarks>
/// <para>
/// It is where the graph stops being planes and becomes a device block: it sums what arrives, mixes
/// it to the device's channel count, <b>clamps once</b>, and writes it interleaved. Clamping here
/// rather than in every node is what makes a gain of 2 followed by a gain of 0.5 unity instead of a
/// distortion.
/// </para>
/// <para>
/// It has no outputs and cannot be connected onward, which is why it is the only node whose channel
/// count belongs to the device rather than to the graph.
/// </para>
/// </remarks>
public sealed class AudioDestinationNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates the one destination a context has.</summary>
    /// <param name="context">The context it belongs to.</param>
    /// <param name="channels">How many channels the device block has.</param>
    internal AudioDestinationNode(AudioContext context, int channels)
    {
        MaxChannelCount = channels;
        _core = new AudioNodeCore(
            context,
            nameof(AudioDestinationNode),
            inputCount: 1,
            outputCount: 0,
            new DestinationProcessor(context),
            [],
            ChannelCountMode.Explicit,
            channels,
            native: new DestinationNodeSpec());
    }

    /// <summary>The widest the device takes, which is the most channels anything can arrive on.</summary>
    public int MaxChannelCount { get; }

    /// <inheritdoc/>
    public AudioContext Context => _core.Context;

    /// <inheritdoc/>
    public int NumberOfInputs => _core.InputCount;

    /// <inheritdoc/>
    public int NumberOfOutputs => _core.OutputCount;

    /// <inheritdoc/>
    public ChannelCountMode ChannelCountMode
    {
        get => _core.ChannelCountMode;
        set => _core.ChannelCountMode = value;
    }

    /// <inheritdoc/>
    public ChannelInterpretation ChannelInterpretation
    {
        get => _core.ChannelInterpretation;
        set => _core.ChannelInterpretation = value;
    }

    /// <inheritdoc/>
    public int ChannelCount
    {
        get => _core.ChannelCount;
        set => _core.ChannelCount = value;
    }

    /// <inheritdoc/>
    AudioNodeCore IAudioNodeInternal.Core => _core;

    /// <inheritdoc/>
    public IAudioNode Connect(IAudioNode destination, int output = 0, int input = 0)
    {
        NodeConnections.Connect(_core, destination, output, input);
        return destination;
    }

    /// <inheritdoc/>
    public void Disconnect() => _core.Disconnect(null);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination) => NodeConnections.Disconnect(_core, destination, -1, -1);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination, int output) =>
        NodeConnections.Disconnect(_core, destination, output, -1);

    /// <inheritdoc/>
    public void Disconnect(IAudioNode destination, int output, int input) =>
        NodeConnections.Disconnect(_core, destination, output, input);

    /// <inheritdoc/>
    public void Dispose() => _core.Dispose();

    /// <summary>
    /// Interleaves the summed input into the device block, clamping as it writes.
    /// </summary>
    private sealed class DestinationProcessor(AudioContext context) : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            var renderer = context.Renderer;
            int outputChannels = renderer.Channels;
            int inputChannels = quantum.GetInputChannelCount(0);
            int frames = quantum.Frames;
            float* block = renderer.BlockStart + (renderer.BlockOffsetFrames * outputChannels);

            for (int channel = 0; channel < outputChannels; channel++)
            {
                if (channel < inputChannels)
                {
                    var input = quantum.GetInput(0, channel);

                    for (int frame = 0; frame < frames; frame++)
                    {
                        block[(frame * outputChannels) + channel] = Math.Clamp(input[frame], -1f, 1f);
                    }
                }
                else
                {
                    for (int frame = 0; frame < frames; frame++)
                    {
                        block[(frame * outputChannels) + channel] = 0f;
                    }
                }
            }
        }
    }
}
