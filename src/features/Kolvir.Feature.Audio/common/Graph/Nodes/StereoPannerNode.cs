namespace Kolvir.Feature.Audio;

/// <summary>
/// Equal-power panning: one mono or stereo input in, stereo out, and a pan that can move while it
/// plays.
/// </summary>
/// <remarks>
/// <para>
/// The two laws are the specification's and they are not the same law, which is why the extremes are
/// worth stating: <b>a mono input</b> is split by <c>cos</c> and <c>sin</c> of a quarter turn, so hard
/// left is the whole signal in the left channel and hard right the whole signal in the right one;
/// <b>a stereo input</b> folds one channel into the other as it moves, so hard left is
/// <c>L + R</c> in the left channel and nothing in the right, and hard right is the mirror image.
/// Getting them the wrong way round is inaudible in the middle and wrong at every edge.
/// </para>
/// <para>
/// Equal power rather than equal amplitude: <c>cos² + sin² = 1</c> across the pair, so a sound panned
/// through the centre does not dip by three decibels on the way.
/// </para>
/// </remarks>
public sealed class StereoPannerNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a panner centred to start with.</summary>
    /// <param name="context">The context to render in.</param>
    public StereoPannerNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Pan = new AudioParam(context, 0f, -1f, 1f, AudioParamAutomationRate.ARate);

        _core = new AudioNodeCore(
            context,
            nameof(StereoPannerNode),
            inputCount: 1,
            outputCount: 1,
            new PannerProcessor(Pan),
            [Pan],
            ChannelCountMode.Max,
            channelCount: 2,
            fixedOutputChannels: [2],
            native: new SimpleNodeSpec { Kind = KolvirAudioAbi.NodePanner });
    }

    /// <summary>The position, a-rate, from -1 (hard left) through 0 (centre) to 1 (hard right).</summary>
    public AudioParam Pan { get; }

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

    /// <summary>The two laws, per frame, because the pan is an a-rate parameter.</summary>
    private sealed class PannerProcessor(AudioParam pan) : AudioProcessor
    {
        private const double QuarterTurn = Math.PI / 2;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int inputs = quantum.GetInputChannelCount(0);
            var left = quantum.GetOutput(0, 0);
            var right = quantum.GetOutput(0, 1);
            float* values = pan.IsConstant ? null : pan.Values;
            float constant = pan.ConstantValue;

            for (int frame = 0; frame < quantum.Frames; frame++)
            {
                double position = values is null ? constant : values[frame];

                if (inputs == 1)
                {
                    // A mono signal is split across the pair: equal power, so the centre is not a
                    // three-decibel dip.
                    double x = (position + 1) / 2;
                    float sample = quantum.GetInput(0, 0)[frame];

                    left[frame] = (float)(sample * Math.Cos(x * QuarterTurn));
                    right[frame] = (float)(sample * Math.Sin(x * QuarterTurn));
                    continue;
                }

                var inLeft = quantum.GetInput(0, 0);
                var inRight = quantum.GetInput(0, 1);

                if (position <= 0)
                {
                    // Two channels fold towards the left: at -1 the right is gone into the left.
                    double x = position + 1;
                    left[frame] = (float)(inLeft[frame] + (inRight[frame] * Math.Cos(x * QuarterTurn)));
                    right[frame] = (float)(inRight[frame] * Math.Sin(x * QuarterTurn));
                    continue;
                }

                left[frame] = (float)(inLeft[frame] * Math.Cos(position * QuarterTurn));
                right[frame] = (float)(inRight[frame] + (inLeft[frame] * Math.Sin(position * QuarterTurn)));
            }
        }
    }
}