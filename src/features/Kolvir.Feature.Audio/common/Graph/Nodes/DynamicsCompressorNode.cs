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
    private readonly CompressorProcessor _processor;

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

        _processor = new CompressorProcessor(context.SampleRate, Threshold, Knee, Ratio, Attack, Release);

        _core = new AudioNodeCore(
            context,
            nameof(DynamicsCompressorNode),
            inputCount: 1,
            outputCount: 1,
            _processor,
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
    public float Reduction => Native is { } native ? native.Reduction(_core) : _processor.Reduction;

    /// <summary>
    /// What a native graph offers this compressor's reading, or null when the managed walk renders it.
    /// </summary>
    /// <remarks>
    /// The reduction is the one thing about a compressor an application shows rather than hears, so a
    /// native graph that compressed the signal and left the managed processor's number alone would draw a
    /// meter that never moved while the compression worked perfectly.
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

    /// <summary>The detector, the knee and the two time constants.</summary>
    private sealed class CompressorProcessor(
        int sampleRate,
        AudioParam threshold,
        AudioParam knee,
        AudioParam ratio,
        AudioParam attack,
        AudioParam release) : AudioProcessor
    {
        private double _gain = 1;
        private float _reduction;

        /// <summary>The gain reduction in decibels, which is what a meter shows.</summary>
        public float Reduction => Volatile.Read(ref _reduction);

        public override TimeSpan TailTime => TimeSpan.FromSeconds(0.01);

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = quantum.GetInputChannelCount(0);

            double limit = threshold.IsConstant ? threshold.ConstantValue : threshold.Values[0];
            double kneeWidth = knee.IsConstant ? knee.ConstantValue : knee.Values[0];
            double slope = 1 - (1 / Math.Max(1, ratio.IsConstant ? ratio.ConstantValue : ratio.Values[0]));
            double attackSeconds = attack.IsConstant ? attack.ConstantValue : attack.Values[0];
            double releaseSeconds = release.IsConstant ? release.ConstantValue : release.Values[0];

            double attackCoefficient = Coefficient(attackSeconds);
            double releaseCoefficient = Coefficient(releaseSeconds);
            double halfKnee = kneeWidth / 2;

            for (int frame = 0; frame < quantum.Frames; frame++)
            {
                double peak = 0;

                for (int channel = 0; channel < channels; channel++)
                {
                    double magnitude = Math.Abs(quantum.GetInput(0, channel)[frame]);

                    if (magnitude > peak)
                    {
                        peak = magnitude;
                    }
                }

                double level = peak > 0 ? 20 * Math.Log10(peak) : -1000;
                double over = level - limit;
                double target;

                if (over <= -halfKnee || kneeWidth <= 0 && over <= 0)
                {
                    target = 0;
                }
                else if (kneeWidth > 0 && over < halfKnee)
                {
                    // The soft knee: the reduction is blended from nothing at the bottom of the knee to
                    // full compression at the top, quadratically, so the curve has no corner in it.
                    double inset = over + halfKnee;

                    target = -slope * inset * inset / (2 * kneeWidth);
                }
                else
                {
                    target = -slope * over;
                }

                // Attack applies while the gain is falling and release while it is rising, which is
                // what the two time constants mean: the gain, not the level, is smoothed.
                double coefficient = target < _gain ? attackCoefficient : releaseCoefficient;
                _gain += (target - _gain) * coefficient;

                double gain = Math.Pow(10, _gain / 20);

                for (int channel = 0; channel < channels; channel++)
                {
                    quantum.GetOutput(0, channel)[frame] = (float)(quantum.GetInput(0, channel)[frame] * gain);
                }
            }

            Volatile.Write(ref _reduction, (float)Math.Min(0, _gain));
        }

        /// <summary>One time constant as a per-frame one-pole coefficient, and never a jump.</summary>
        private double Coefficient(double seconds)
        {
            if (!(seconds > 0))
            {
                return 1;
            }

            return 1 - Math.Exp(-1 / (seconds * sampleRate));
        }
    }
}