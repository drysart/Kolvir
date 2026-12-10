namespace Kolvir.Feature.Audio;

/// <summary>
/// Merges N mono inputs into one N-channel output, in port order.
/// </summary>
/// <remarks>
/// <para>
/// The other half of the routing pair: one input per channel, and an input nobody connected is
/// silence rather than being skipped, so the output is always as wide as the node's input count. That
/// is what makes a merger predictable as a graph node: its width does not depend on what is wired.
/// </para>
/// <para>
/// Like the splitter it ignores <see cref="IAudioNode.ChannelCountMode"/> and
/// <see cref="IAudioNode.ChannelCount"/>, for the same reason.
/// </para>
/// </remarks>
public sealed class ChannelMergerNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a merger with one input per channel.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="numberOfInputs">How many channels to merge, 1 to 16.</param>
    public ChannelMergerNode(AudioContext context, int numberOfInputs = 6)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfLessThan(numberOfInputs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(numberOfInputs, AudioGraphConstants.MaxChannelsPerPort);

        var ones = new int[numberOfInputs];

        for (int i = 0; i < ones.Length; i++)
        {
            ones[i] = 1;
        }

        _core = new AudioNodeCore(
            context,
            nameof(ChannelMergerNode),
            inputCount: numberOfInputs,
            outputCount: 1,
            new MergerProcessor(),
            [],
            ChannelCountMode.Explicit,
            channelCount: 1,
            fixedInputChannels: ones,
            fixedOutputChannels: [numberOfInputs],
            native: new SimpleNodeSpec(numberOfInputs) { Kind = KolvirAudioAbi.NodeMerger });
    }

    /// <inheritdoc/>
    public AudioContext Context => _core.Context;

    /// <inheritdoc/>
    public int NumberOfInputs => _core.InputCount;

    /// <inheritdoc/>
    public int NumberOfOutputs => _core.OutputCount;

    /// <inheritdoc/>
    /// <remarks>Ignored: a merger's width is its input count.</remarks>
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
    /// <remarks>Ignored: a merger's width is its input count.</remarks>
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

    /// <summary>Copies input port N to output channel N.</summary>
    private sealed class MergerProcessor : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = quantum.GetOutputChannelCount(0);

            for (int port = 0; port < quantum.InputCount && port < channels; port++)
            {
                quantum.GetInput(port, 0).CopyTo(quantum.GetOutput(0, port));
            }
        }
    }
}