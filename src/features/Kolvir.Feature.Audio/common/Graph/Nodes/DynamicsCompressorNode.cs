namespace Kolvir.Feature.Audio;

/// <summary>
/// A feed-forward compressor: a threshold, a knee, a ratio and two time constants, with the gain
/// reduction it is applying readable as <see cref="Reduction"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the one node whose sound is ours rather than the specification's.</b> The specification
/// fixes the parameters and what they mean but deliberately does not fix the algorithm, so a graph
/// with a compressor in it is the one graph whose samples are not portable - which is worth saying
/// here, where a caller looking at a reading will look.
/// </para>
/// <para>
/// What it does, in the specification's terms: a peak detector across the channels, a gain computer
/// with a soft knee, and attack and release applied to the gain reduction rather than to the level.
/// A parameter below the knee's lower edge is untouched; above its upper edge the signal is compressed
/// by <c>ratio</c>; inside the knee the two are blended by a quadratic, so a signal drifting over the
/// threshold does not switch between compressed and not.
/// </para>
/// <para>
/// The parameters are k-rate, so the time constants and the curve are recomputed once per quantum and
/// the per-frame work is a multiply and a comparison. <see cref="Reduction"/> is the reduction in
/// decibels, always zero or negative, as the specification defines it.
/// </para>
/// </remarks>
public sealed class DynamicsCompressorNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a compressor with the specification's defaults.</summary>
    /// <param name="context">The context to render in.</param>
    public DynamicsCompressorNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Threshold = new AudioParam(context, -24f, -100f, 0f, AudioParamAutomationRate.KRate);
        Knee = new AudioParam(context, 30f, 0f, 40f, AudioParamAutomationRate.KRate);
        Ratio = new AudioParam(context, 12f, 1f, 20f, AudioParamAutomationRate.KRate);
        Attack = new AudioParam(context, 0.003f, 0f, 1f, AudioParamAutomationRate.KRate);
        Release = new AudioParam(context, 0.25f, 0f, 1f, AudioParamAutomationRate.KRate);

        _core = new AudioNodeCore(
            context,
            nameof(DynamicsCompressorNode),
            inputCount: 1,
            outputCount: 1,
            [Threshold, Knee, Ratio, Attack, Release],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new SimpleNodeSpec { Kind = KolvirAudioAbi.NodeCompressor });
    }

    /// <summary>The level above which it compresses, in decibels.</summary>
    public AudioParam Threshold { get; }

    /// <summary>The width of the soft knee, in decibels: zero is a hard corner.</summary>
    public AudioParam Knee { get; }

    /// <summary>How much it compresses above the threshold, 12 to 1 by default.</summary>
    public AudioParam Ratio { get; }

    /// <summary>How fast it clamps down, in seconds.</summary>
    public AudioParam Attack { get; }

    /// <summary>How slowly it lets go, in seconds.</summary>
    public AudioParam Release { get; }

    /// <summary>The gain reduction being applied, in decibels - zero or negative, and updated per quantum.</summary>
    public float Reduction => Native is { } native ? native.Reduction(_core) : 0f;

    /// <summary>
    /// What the native graph offers this compressor's reading, or null for a node that has none.
    /// </summary>
    /// <remarks>
    /// The reduction is the one thing about a compressor an application shows rather than hears, so this
    /// is the way to the number the graph computed.
    /// </remarks>
    private INativeMeterSink? Native => _core.NativeIndex >= 0 ? _core.MeterSink : null;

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
}