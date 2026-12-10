namespace Kolvir.Feature.Audio;

/// <summary>
/// Multiplies what arrives by a value that can change over time: the volume stage of every graph,
/// and the fade a pause uses.
/// </summary>
/// <remarks>
/// A gain never clamps and never sums: a fan-in sum above 1.0 is legal and has to stay legal, or a
/// graph that attenuates after summing would distort instead. <see cref="Gain"/> is a-rate, so a
/// ramp scheduled on it is a ramp in the audio rather than a step at a quantum boundary.
/// </remarks>
public sealed class GainNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a gain node that starts at unity.</summary>
    /// <param name="context">The context to render in.</param>
    public GainNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Gain = new AudioParam(context, 1f, float.MinValue, float.MaxValue, AudioParamAutomationRate.ARate);
        _core = new AudioNodeCore(
            context,
            nameof(GainNode),
            inputCount: 1,
            outputCount: 1,
            new GainProcessor(Gain),
            [Gain],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new SimpleNodeSpec { Kind = KolvirAudioAbi.NodeGain });
    }

    /// <summary>The multiplier, a-rate, in the range of a float.</summary>
    public AudioParam Gain { get; }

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

    /// <summary>Scales the quantum by the gain, which is one multiply until the gain is automated.</summary>
    private sealed class GainProcessor(AudioParam gain) : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = quantum.GetInputChannelCount(0);

            if (gain.IsConstant)
            {
                float constant = gain.ConstantValue;

                for (int channel = 0; channel < channels; channel++)
                {
                    var input = quantum.GetInput(0, channel);
                    var output = quantum.GetOutput(0, channel);

                    for (int frame = 0; frame < input.Length; frame++)
                    {
                        output[frame] = input[frame] * constant;
                    }
                }

                return;
            }

            float* values = gain.Values;

            for (int channel = 0; channel < channels; channel++)
            {
                var input = quantum.GetInput(0, channel);
                var output = quantum.GetOutput(0, channel);

                for (int frame = 0; frame < input.Length; frame++)
                {
                    output[frame] = input[frame] * values[frame];
                }
            }
        }
    }
}
