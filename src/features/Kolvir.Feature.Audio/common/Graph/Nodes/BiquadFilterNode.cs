namespace Kolvir.Feature.Audio;

/// <summary>
/// A two-pole, two-zero filter with the eight responses the specification defines.
/// </summary>
/// <remarks>
/// <para>
/// The coefficients are the Audio EQ Cookbook's, which is what the specification points at, and the
/// two places they are usually got wrong are worth stating: <b><c>Q</c> is in decibels for the
/// low-pass and high-pass and linear for the rest</b>, and a peaking filter normalises by
/// <c>alpha/A</c> rather than by <c>alpha</c>.
/// </para>
/// <para>
/// <b>The coefficients are computed once per quantum, from the values at the quantum's start.</b>
/// Per-sample recomputation would be 128 pairs of transcendentals per node per quantum for a
/// difference nobody can hear, and no shipping implementation does it. It is a documented departure
/// from the letter of the specification - <c>Frequency</c>, <c>Detune</c>, <c>Q</c> and <c>Gain</c>
/// are a-rate parameters there - and it is the one place this node is not the specification's.
/// </para>
/// <para>
/// The state is per channel, because a stereo filter is two filters sharing one set of coefficients.
/// </para>
/// </remarks>
public sealed class BiquadFilterNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;
    private readonly BiquadProcessor _processor;

    /// <summary>Creates a low-pass filter at 350 Hz.</summary>
    /// <param name="context">The context to render in.</param>
    public BiquadFilterNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Frequency = new AudioParam(
            context,
            350f,
            0f,
            context.SampleRate / 2f,
            AudioParamAutomationRate.ARate);

        Detune = new AudioParam(context, 0f, -153_600f, 153_600f, AudioParamAutomationRate.ARate);
        Q = new AudioParam(context, 1f, -770f, 770f, AudioParamAutomationRate.ARate);
        Gain = new AudioParam(context, 0f, -40f, 40f, AudioParamAutomationRate.ARate);

        _processor = new BiquadProcessor(context.SampleRate, Frequency, Detune, Q, Gain);

        _core = new AudioNodeCore(
            context,
            nameof(BiquadFilterNode),
            inputCount: 1,
            outputCount: 1,
            _processor,
            [Frequency, Detune, Q, Gain],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new SimpleNodeSpec { Kind = KolvirAudioAbi.NodeBiquad });
    }

    /// <summary>The cutoff or centre frequency in Hz, a-rate.</summary>
    public AudioParam Frequency { get; }

    /// <summary>The detune in cents, a-rate: 1200 of them double the cutoff.</summary>
    public AudioParam Detune { get; }

    /// <summary>The resonance: decibels for the low-pass and high-pass, linear for the rest.</summary>
    public AudioParam Q { get; }

    /// <summary>The shelf or peak boost in decibels.</summary>
    public AudioParam Gain { get; }

    /// <summary>The response, which starts as a low-pass.</summary>
    public BiquadFilterType Type
    {
        get => _processor.Type;
        set
        {
            _processor.Type = value;
            Context.Renderer.SetFilterType(_core, (uint)value);
        }
    }

    /// <summary>The filter's response to one frequency, as a magnitude and a phase in radians.</summary>
    /// <param name="frequency">The frequency to measure, in Hz.</param>
    /// <param name="magnitude">The gain at that frequency.</param>
    /// <param name="phase">The phase shift at that frequency, in radians.</param>
    /// <remarks>
    /// Computed on the caller's thread from the coefficients in force now, which is what the
    /// specification's <c>getFrequencyResponse</c> is for - a filter designer's read-out rather than
    /// something the audio path needs.
    /// </remarks>
    public void GetFrequencyResponse(
        ReadOnlySpan<float> frequency,
        Span<float> magnitude,
        Span<float> phase)
    {
        if (magnitude.Length < frequency.Length || phase.Length < frequency.Length)
        {
            throw new ArgumentException(
                "The response arrays are as long as the frequencies asked about, and these are shorter.",
                nameof(magnitude));
        }

        var (b0, b1, b2, a1, a2) = _processor.CurrentCoefficients();

        for (int i = 0; i < frequency.Length; i++)
        {
            double w = 2 * Math.PI * frequency[i] / _core.Context.SampleRate;
            double cos1 = Math.Cos(w);
            double cos2 = Math.Cos(2 * w);
            double sin1 = Math.Sin(w);
            double sin2 = Math.Sin(2 * w);

            double numeratorReal = b0 + (b1 * cos1) + (b2 * cos2);
            double numeratorImaginary = -((b1 * sin1) + (b2 * sin2));
            double denominatorReal = 1 + (a1 * cos1) + (a2 * cos2);
            double denominatorImaginary = -((a1 * sin1) + (a2 * sin2));

            double denominator = (denominatorReal * denominatorReal) + (denominatorImaginary * denominatorImaginary);
            double real = ((numeratorReal * denominatorReal) + (numeratorImaginary * denominatorImaginary)) /
                (denominator == 0 ? 1e-30 : denominator);
            double imaginary = ((numeratorImaginary * denominatorReal) - (numeratorReal * denominatorImaginary)) /
                (denominator == 0 ? 1e-30 : denominator);

            magnitude[i] = (float)Math.Sqrt((real * real) + (imaginary * imaginary));
            phase[i] = (float)Math.Atan2(imaginary, real);
        }
    }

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

    /// <summary>The difference equation, with the coefficients recomputed once per quantum.</summary>
    private sealed class BiquadProcessor(
        int sampleRate,
        AudioParam frequency,
        AudioParam detune,
        AudioParam q,
        AudioParam gain) : AudioProcessor
    {
        private readonly int _rate = sampleRate;
        private readonly double[] _x1 = new double[AudioGraphConstants.MaxChannelsPerPort];
        private readonly double[] _x2 = new double[AudioGraphConstants.MaxChannelsPerPort];
        private readonly double[] _y1 = new double[AudioGraphConstants.MaxChannelsPerPort];
        private readonly double[] _y2 = new double[AudioGraphConstants.MaxChannelsPerPort];
        private double _b0 = 1;
        private double _b1;
        private double _b2;
        private double _a1;
        private double _a2;

        public BiquadFilterType Type { get; set; } = BiquadFilterType.Lowpass;

        public override TimeSpan TailTime => TimeSpan.FromSeconds(0.05);

        /// <summary>The coefficients in force, for a filter designer's read-out.</summary>
        /// <remarks>
        /// A read-out happens on the caller's thread, which may be before the first quantum - so the
        /// parameters are read through <see cref="AudioParam.Value"/> rather than from the per-frame
        /// values, which only exist inside a render.
        /// </remarks>
        public (double B0, double B1, double B2, double A1, double A2) CurrentCoefficients()
        {
            Update(rendering: false);

            return (_b0, _b1, _b2, _a1, _a2);
        }

        public override unsafe void Process(in AudioQuantum quantum)
        {
            Update();

            int channels = quantum.GetInputChannelCount(0);

            for (int channel = 0; channel < channels; channel++)
            {
                var input = quantum.GetInput(0, channel);
                var output = quantum.GetOutput(0, channel);
                double x1 = _x1[channel];
                double x2 = _x2[channel];
                double y1 = _y1[channel];
                double y2 = _y2[channel];

                for (int frame = 0; frame < input.Length; frame++)
                {
                    double x = input[frame];
                    double y = (_b0 * x) + (_b1 * x1) + (_b2 * x2) - (_a1 * y1) - (_a2 * y2);

                    output[frame] = (float)y;

                    x2 = x1;
                    x1 = x;
                    y2 = y1;
                    y1 = y;
                }

                _x1[channel] = x1;
                _x2[channel] = x2;
                _y1[channel] = y1;
                _y2[channel] = y2;
            }
        }

        /// <summary>Recomputes the coefficients from the parameters' values at the quantum's start.</summary>
        private void Update(bool rendering = true)
        {
            double f0 = First(frequency, rendering) * Math.Pow(2, First(detune, rendering) / 1200.0);
            double nyquist = _rate / 2.0;

            f0 = Math.Clamp(f0, 0, nyquist);

            double w0 = 2 * Math.PI * f0 / _rate;
            double cosw = Math.Cos(w0);
            double sinw = Math.Sin(w0);
            double alpha;
            double a;
            double b0;
            double b1;
            double b2;
            double a0;

            switch (Type)
            {
                case BiquadFilterType.Lowpass:
                    alpha = sinw / (2 * Math.Pow(10, First(q, rendering) / 20));
                    b0 = (1 - cosw) / 2;
                    b1 = 1 - cosw;
                    b2 = (1 - cosw) / 2;
                    a0 = 1 + alpha;
                    _a1 = -2 * cosw / a0;
                    _a2 = (1 - alpha) / a0;
                    break;

                case BiquadFilterType.Highpass:
                    alpha = sinw / (2 * Math.Pow(10, First(q, rendering) / 20));
                    b0 = (1 + cosw) / 2;
                    b1 = -(1 + cosw);
                    b2 = (1 + cosw) / 2;
                    a0 = 1 + alpha;
                    _a1 = -2 * cosw / a0;
                    _a2 = (1 - alpha) / a0;
                    break;

                case BiquadFilterType.Bandpass:
                    alpha = sinw / (2 * Math.Max(First(q, rendering), 1e-6));
                    b0 = alpha;
                    b1 = 0;
                    b2 = -alpha;
                    a0 = 1 + alpha;
                    _a1 = -2 * cosw / a0;
                    _a2 = (1 - alpha) / a0;
                    break;

                case BiquadFilterType.Notch:
                    alpha = sinw / (2 * Math.Max(First(q, rendering), 1e-6));
                    b0 = 1;
                    b1 = -2 * cosw;
                    b2 = 1;
                    a0 = 1 + alpha;
                    _a1 = -2 * cosw / a0;
                    _a2 = (1 - alpha) / a0;
                    break;

                case BiquadFilterType.Allpass:
                    alpha = sinw / (2 * Math.Max(First(q, rendering), 1e-6));
                    b0 = 1 - alpha;
                    b1 = -2 * cosw;
                    b2 = 1 + alpha;
                    a0 = 1 + alpha;
                    _a1 = -2 * cosw / a0;
                    _a2 = (1 - alpha) / a0;
                    break;

                case BiquadFilterType.Peaking:
                    a = Math.Pow(10, First(gain, rendering) / 40);
                    alpha = sinw / (2 * Math.Max(First(q, rendering), 1e-6));
                    b0 = 1 + (alpha * a);
                    b1 = -2 * cosw;
                    b2 = 1 - (alpha * a);
                    a0 = 1 + (alpha / a);
                    _a1 = -2 * cosw / a0;
                    _a2 = (1 - (alpha / a)) / a0;
                    break;

                case BiquadFilterType.Lowshelf:
                    a = Math.Pow(10, First(gain, rendering) / 40);
                    alpha = sinw / 2 * Math.Sqrt(2);
                    b0 = a * ((a + 1) - ((a - 1) * cosw) + (2 * Math.Sqrt(a) * alpha));
                    b1 = 2 * a * ((a - 1) - ((a + 1) * cosw));
                    b2 = a * ((a + 1) - ((a - 1) * cosw) - (2 * Math.Sqrt(a) * alpha));
                    a0 = (a + 1) + ((a - 1) * cosw) + (2 * Math.Sqrt(a) * alpha);
                    _a1 = -2 * ((a - 1) + ((a + 1) * cosw)) / a0;
                    _a2 = ((a + 1) + ((a - 1) * cosw) - (2 * Math.Sqrt(a) * alpha)) / a0;
                    break;

                default:
                    a = Math.Pow(10, First(gain, rendering) / 40);
                    alpha = sinw / 2 * Math.Sqrt(2);
                    b0 = a * ((a + 1) + ((a - 1) * cosw) + (2 * Math.Sqrt(a) * alpha));
                    b1 = -2 * a * ((a - 1) + ((a + 1) * cosw));
                    b2 = a * ((a + 1) + ((a - 1) * cosw) - (2 * Math.Sqrt(a) * alpha));
                    a0 = (a + 1) - ((a - 1) * cosw) + (2 * Math.Sqrt(a) * alpha);
                    _a1 = 2 * ((a - 1) - ((a + 1) * cosw)) / a0;
                    _a2 = ((a + 1) - ((a - 1) * cosw) - (2 * Math.Sqrt(a) * alpha)) / a0;
                    break;
            }

            _b0 = b0 / a0;
            _b1 = b1 / a0;
            _b2 = b2 / a0;
        }

        /// <summary>
        /// One parameter's value: the per-frame one inside a render, and the timeline's value at the
        /// current time outside one.
        /// </summary>
        private static unsafe double First(AudioParam parameter, bool rendering) =>
            rendering
                ? (parameter.IsConstant ? parameter.ConstantValue : parameter.Values[0])
                : parameter.Value;
    }
}