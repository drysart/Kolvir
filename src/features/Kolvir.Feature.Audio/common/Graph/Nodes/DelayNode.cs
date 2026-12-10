namespace Kolvir.Feature.Audio;

/// <summary>
/// A delay line with a maximum length fixed at construction and a delay time that can move while it
/// runs.
/// </summary>
/// <remarks>
/// <para>
/// The one node that makes a cycle legal: a graph may loop back on itself only through a delay,
/// because a delay is what supplies the latency that makes the loop computable. In a cycle the delay
/// reads what it wrote last quantum - 128 frames, 2.9 ms at 44.1 kHz - whatever
/// <see cref="DelayTime"/> says, because the render order is a topological sort that treats the
/// node's feedback edge as backward.
/// </para>
/// <para>
/// Outside a cycle it is sample accurate, including a fractional or automated delay time: the read
/// position interpolates between the two samples either side of it, so a ramp on
/// <see cref="DelayTime"/> bends the pitch of what is in the line rather than stepping it.
/// </para>
/// <para>
/// <b>The line is one allocation, at construction.</b> <see cref="MaxDelayTime"/> cannot grow because
/// growing it would mean allocating on the render thread, which is the one thing a node may not do.
/// </para>
/// </remarks>
public sealed class DelayNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;

    /// <summary>Creates a delay line of up to <paramref name="maxDelayTime"/> seconds.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="maxDelayTime">The longest delay it can produce, in seconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">The maximum is not a positive, finite time.</exception>
    public DelayNode(AudioContext context, double maxDelayTime = 1)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        if (!(maxDelayTime > 0) || double.IsInfinity(maxDelayTime) || maxDelayTime > 300)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDelayTime),
                maxDelayTime,
                "A delay line is between 0 and 300 seconds long, because its buffer cannot be grown later.");
        }

        MaxDelayTime = maxDelayTime;
        DelayTime = new AudioParam(context, 0f, 0f, (float)maxDelayTime, AudioParamAutomationRate.ARate);

        _core = new AudioNodeCore(
            context,
            nameof(DelayNode),
            inputCount: 1,
            outputCount: 1,
            new DelayProcessor(context, DelayTime, maxDelayTime),
            [DelayTime],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new SimpleNodeSpec(MaxDelay: (float)maxDelayTime) { Kind = KolvirAudioAbi.NodeDelay });
    }

    /// <summary>The longest delay this line can produce, in seconds.</summary>
    public double MaxDelayTime { get; }

    /// <summary>The delay in seconds, a-rate, clamped to <see cref="MaxDelayTime"/>.</summary>
    public AudioParam DelayTime { get; }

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
    /// The line itself: one ring per port, written once and read at a fractional position behind the
    /// write head.
    /// </summary>
    private sealed class DelayProcessor(AudioContext context, AudioParam delayTime, double maxDelayTime) : AudioProcessor, ICycleBreaker
    {
        private const int Frames = AudioGraphConstants.FramesPerQuantum;

        private readonly int _rate = context.SampleRate;
        private readonly int _capacity = (int)Math.Ceiling(maxDelayTime * context.SampleRate) + Frames + 2;
        private unsafe float* _ring = NativeAudioMemory.AllocateZeroed<float>(
            AudioGraphConstants.MaxChannelsPerPort * ((int)Math.Ceiling(maxDelayTime * context.SampleRate) + Frames + 2));
        private int _write;

        public override TimeSpan TailTime => TimeSpan.FromSeconds(maxDelayTime);

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = quantum.GetInputChannelCount(0);
            float* values = delayTime.Values;
            int maxFrames = _capacity - Frames - 2;

            for (int channel = 0; channel < channels; channel++)
            {
                var input = quantum.GetInput(0, channel);
                var output = quantum.GetOutput(0, channel);
                float* ring = _ring + (channel * _capacity);
                int write = _write;

                for (int frame = 0; frame < input.Length; frame++)
                {
                    float delayFrames = delayTime.IsConstant
                        ? delayTime.ConstantValue * _rate
                        : values[frame] * _rate;

                    if (delayFrames < 0)
                    {
                        delayFrames = 0;
                    }
                    else if (delayFrames > maxFrames)
                    {
                        delayFrames = maxFrames;
                    }

                    ring[write] = input[frame];

                    double read = write - delayFrames;

                    while (read < 0)
                    {
                        read += _capacity;
                    }

                    int index = (int)read;
                    double fraction = read - index;
                    int first = index % _capacity;
                    int second = first + 1 == _capacity ? 0 : first + 1;

                    output[frame] = (float)(ring[first] + ((ring[second] - ring[first]) * fraction));

                    write = write + 1 == _capacity ? 0 : write + 1;
                }
            }

            _write = (_write + Frames) % _capacity;
        }

        public override unsafe void Dispose()
        {
            NativeAudioMemory.Free(ref _ring);
            base.Dispose();
        }
    }
}