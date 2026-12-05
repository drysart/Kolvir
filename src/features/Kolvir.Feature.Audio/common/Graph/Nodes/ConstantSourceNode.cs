namespace Kolvir.Feature.Audio;

/// <summary>
/// Emits a constant value, which can change over time: the simplest source in the graph, and the one
/// that makes a graph measurable.
/// </summary>
/// <remarks>
/// It has no inputs and one mono output, and <see cref="Offset"/> is a-rate. Its value is that it
/// can drive a parameter or a chain through any node with a signal that is exactly known, which is
/// what a golden-PCM test needs before there is anything else to test.
/// </remarks>
public sealed class ConstantSourceNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a source that starts at 1.</summary>
    /// <param name="context">The context to render in.</param>
    public ConstantSourceNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Offset = new AudioParam(context, 1f, float.MinValue, float.MaxValue, AudioParamAutomationRate.ARate);
        _core = new AudioNodeCore(
            context,
            nameof(ConstantSourceNode),
            inputCount: 0,
            outputCount: 1,
            new ConstantProcessor(Offset),
            [Offset],
            ChannelCountMode.Max,
            channelCount: 1);
    }

    /// <summary>The value emitted, a-rate.</summary>
    public AudioParam Offset { get; }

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

    /// <summary>Writes the offset into a mono output.</summary>
    private sealed class ConstantProcessor(AudioParam offset) : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            var output = quantum.GetOutput(0, 0);

            if (offset.IsConstant)
            {
                output.Fill(offset.ConstantValue);
                return;
            }

            float* values = offset.Values;

            for (int frame = 0; frame < output.Length; frame++)
            {
                output[frame] = values[frame];
            }
        }
    }
}
