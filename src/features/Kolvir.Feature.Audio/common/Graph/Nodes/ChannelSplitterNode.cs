namespace Kolvir.Feature.Audio;

/// <summary>
/// Splits an N-channel input into N mono outputs, one per channel.
/// </summary>
/// <remarks>
/// <para>
/// The routing node: a stereo file whose left and right want different filters is a splitter, two
/// filters and a merger. Its input is as wide as its output count and each output is mono, which the
/// specification fixes by name - so <see cref="IAudioNode.ChannelCountMode"/> and
/// <see cref="IAudioNode.ChannelCount"/> are ignored here rather than honoured, because honouring
/// them would make the output count depend on what arrived and the whole node would be ambiguous.
/// </para>
/// <para>
/// A splitter after a mono node has one live output and the rest silent, which is the specification's
/// behaviour and worth knowing before the silence is debugged by ear.
/// </para>
/// </remarks>
public sealed class ChannelSplitterNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a splitter with one output per channel.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="numberOfOutputs">How many channels to split into, 1 to 16.</param>
    public ChannelSplitterNode(AudioContext context, int numberOfOutputs = 6)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(numberOfOutputs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(numberOfOutputs, AudioGraphConstants.MaxChannelsPerPort);

        var ones = new int[numberOfOutputs];

        for (int i = 0; i < ones.Length; i++)
        {
            ones[i] = 1;
        }

        _core = new AudioNodeCore(
            context,
            nameof(ChannelSplitterNode),
            inputCount: 1,
            outputCount: numberOfOutputs,
            new SplitterProcessor(),
            [],
            ChannelCountMode.Explicit,
            channelCount: numberOfOutputs,
            fixedInputChannels: [numberOfOutputs],
            fixedOutputChannels: ones,
            native: new SimpleNodeSpec(numberOfOutputs) { Kind = KolvirAudioAbi.NodeSplitter });
    }

    /// <inheritdoc/>
    public AudioContext Context => _core.Context;

    /// <inheritdoc/>
    public int NumberOfInputs => _core.InputCount;

    /// <inheritdoc/>
    public int NumberOfOutputs => _core.OutputCount;

    /// <inheritdoc/>
    /// <remarks>Ignored: a splitter's width is its output count.</remarks>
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
    /// <remarks>Ignored: a splitter's width is its output count.</remarks>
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

    /// <summary>Copies one channel of the input to each output, and nothing else.</summary>
    private sealed class SplitterProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int inputs = quantum.GetInputChannelCount(0);

            for (int port = 0; port < quantum.OutputCount; port++)
            {
                var output = quantum.GetOutput(port, 0);

                if (port < inputs)
                {
                    quantum.GetInput(0, port).CopyTo(output);
                }
            }
        }
    }
}