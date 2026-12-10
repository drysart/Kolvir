namespace Kolvir.Feature.Audio;

/// <summary>
/// An arbitrary feed-forward, feed-back filter with coefficients fixed at construction.
/// </summary>
/// <remarks>
/// <para>
/// What a biquad is a special case of, with up to twenty taps each way - a measurement-derived
/// response rather than a cookbook one. The difference equation is
/// <c>y[n] = sum(b[i] * x[n-i]) - sum(a[i] * y[n-i])</c>, with both coefficient sets divided by
/// <c>a[0]</c>.
/// </para>
/// <para>
/// <b>Stability is the caller's problem, and a browser will happily ring into a NaN.</b> This node
/// does not: a non-finite output silences it, resets its state and reports the fault once through
/// the renderer's diagnostic, because a NaN in a graph spreads to everything downstream and is
/// otherwise invisible until the graph stops making sound.
/// </para>
/// </remarks>
public sealed class IIRFilterNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a filter from its coefficients.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="feedforward">The numerator coefficients, from <c>b0</c>.</param>
    /// <param name="feedback">The denominator coefficients, from <c>a0</c>, which is never zero.</param>
    /// <exception cref="ArgumentException">Either list is empty, longer than twenty, or has no length in <c>a0</c>.</exception>
    public IIRFilterNode(
        AudioContext context,
        IReadOnlyList<double> feedforward,
        IReadOnlyList<double> feedback)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(feedforward);
        ArgumentNullException.ThrowIfNull(feedback);
        context.ThrowIfDisposed();

        if (feedforward.Count is < 1 or > 20 || feedback.Count is < 1 or > 20)
        {
            throw new ArgumentException(
                "An IIR filter has between one and twenty coefficients in each direction, and this one has " +
                $"{feedforward.Count} and {feedback.Count}.",
                nameof(feedforward));
        }

        if (feedback[0] == 0)
        {
            throw new ArgumentException(
                "The first feedback coefficient divides every other one, so it cannot be zero.",
                nameof(feedback));
        }

        var numerator = new double[feedforward.Count];
        var denominator = new double[feedback.Count];
        double a0 = feedback[0];

        for (int i = 0; i < numerator.Length; i++)
        {
            numerator[i] = feedforward[i] / a0;
        }

        for (int i = 0; i < denominator.Length; i++)
        {
            denominator[i] = feedback[i] / a0;
        }

        _core = new AudioNodeCore(
            context,
            nameof(IIRFilterNode),
            inputCount: 1,
            outputCount: 1,
            new IirProcessor(context, numerator, denominator),
            [],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new IirNodeSpec(numerator, denominator) { Kind = KolvirAudioAbi.NodeIir });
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

    /// <summary>The difference equation, one history per channel, and the guard against a runaway.</summary>
    private sealed class IirProcessor(
        AudioContext context,
        double[] numerator,
        double[] denominator) : AudioProcessor
    {
        private readonly int _samples = Math.Max(numerator.Length, denominator.Length);
        private readonly double[] _x = new double[AudioGraphConstants.MaxChannelsPerPort * 20];
        private readonly double[] _y = new double[AudioGraphConstants.MaxChannelsPerPort * 20];
        private int _reported;

        public override TimeSpan TailTime => TimeSpan.FromSeconds(0.05);

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = quantum.GetInputChannelCount(0);
            int span = _samples;

            for (int channel = 0; channel < channels; channel++)
            {
                var input = quantum.GetInput(0, channel);
                var output = quantum.GetOutput(0, channel);
                int history = channel * 20;

                for (int frame = 0; frame < input.Length; frame++)
                {
                    double y = 0;

                    for (int i = 0; i < numerator.Length; i++)
                    {
                        y += numerator[i] * (i == 0 ? input[frame] : _x[history + i - 1]);
                    }

                    for (int i = 1; i < denominator.Length; i++)
                    {
                        y -= denominator[i] * _y[history + i - 1];
                    }

                    if (!double.IsFinite(y))
                    {
                        // A runaway filter multiplies itself into a NaN and takes everything
                        // downstream with it, so the node stops being a filter and says so once.
                        for (int rest = frame; rest < output.Length; rest++)
                        {
                            output[rest] = 0;
                        }

                        Array.Clear(_x, 0, _x.Length);
                        Array.Clear(_y, 0, _y.Length);

                        if (Interlocked.Exchange(ref _reported, 1) == 0)
                        {
                            context.Renderer.ReportFault(
                                "An IIRFilterNode produced a non-finite sample and has been silenced. " +
                                "Its coefficients describe an unstable filter.");
                        }

                        return;
                    }

                    output[frame] = (float)y;
                    Push(_x, history, input[frame], span, 20);
                    Push(_y, history, y, span, 20);
                }
            }
        }


        /// <summary>Shifts a channel's history down by one and puts the newest sample at the front.</summary>
        private static void Push(double[] history, int offset, double value, int samples, int stride)
        {
            int last = Math.Min(samples, stride) - 1;

            for (int i = last; i > 0; i--)
            {
                history[offset + i] = history[offset + i - 1];
            }

            history[offset] = value;
        }
    }
}