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
public sealed class ConstantSourceNode : IAudioNode, IAudioNodeInternal, IEndedNotifier
{
    private readonly AudioNodeCore _core;
    private readonly ConstantProcessor _processor;

    /// <summary>Creates a source that starts at 1.</summary>
    /// <param name="context">The context to render in.</param>
    public ConstantSourceNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Offset = new AudioParam(context, 1f, float.MinValue, float.MaxValue, AudioParamAutomationRate.ARate);
        Offset = new AudioParam(context, 1f, float.MinValue, float.MaxValue, AudioParamAutomationRate.ARate);
        _processor = new ConstantProcessor(this, context, Offset);

        _core = new AudioNodeCore(
            context,
            nameof(ConstantSourceNode),
            inputCount: 0,
            outputCount: 1,
            _processor,
            [Offset],
            ChannelCountMode.Max,
            channelCount: 1,
            native: new SimpleNodeSpec { Kind = KolvirAudioAbi.NodeConstant });

        _core.EndedNotifier = this;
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

    /// <summary>Raised once the source has stopped, after the quantum that reached the stop time.</summary>
    /// <remarks>
    /// Raised on the render thread, like every source's end: a handler that touches a control has
    /// to marshal with <c>Application.BeginInvoke</c>.
    /// </remarks>
    public event Action? Ended;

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

    /// <inheritdoc/>
    void IEndedNotifier.RaiseEnded() => Ended?.Invoke();

    /// <summary>Starts the source, now or at a time on the context's clock.</summary>
    /// <param name="when">When to start, in seconds, or 0 for now.</param>
    /// <remarks>
    /// Before the start time the node emits silence rather than its offset, which is what makes it a
    /// source rather than a constant and what the specification's <c>start()</c> does. Calling it
    /// twice is a no-op, because a source starts once.
    /// </remarks>
    public void Start(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

        _processor.Begin(at);
        _core.StartNatively(at);
    }

    /// <summary>Stops the source, now or at a time on the context's clock.</summary>
    /// <param name="when">When to stop, in seconds, or 0 for now.</param>
    public void Stop(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

        _processor.Halt(at);
        _core.StopNatively(at);
    }
    /// <summary>Writes the offset into a mono output, between the start and the stop.</summary>
    private sealed class ConstantProcessor(
        ConstantSourceNode owner,
        AudioContext context,
        AudioParam offset) : AudioProcessor
    {
        private readonly int _rate = context.SampleRate;
        private double _startTime = double.PositiveInfinity;
        private double _stopTime = double.PositiveInfinity;
        private bool _started;
        private bool _finished;

        public void Begin(double when)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _startTime = when;
        }

        public void Halt(double when) => _stopTime = Math.Min(_stopTime, when);

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            var output = quantum.GetOutput(0, 0);

            if (_finished || !_started)
            {
                return;
            }

            double quantumStart = (double)context.Renderer.FramesRendered / _rate;
            double startTime = Volatile.Read(ref _startTime);
            double stopTime = Volatile.Read(ref _stopTime);

            if (quantumStart + ((double)quantum.Frames / _rate) <= startTime)
            {
                return;
            }

            int first = 0;

            if (quantumStart < startTime)
            {
                first = Math.Clamp((int)Math.Ceiling((startTime - quantumStart) * _rate), 0, output.Length);
            }

            float* values = offset.IsConstant ? null : offset.Values;
            float constant = offset.ConstantValue;

            for (int frame = first; frame < output.Length; frame++)
            {
                if (quantumStart + ((double)frame / _rate) >= stopTime)
                {
                    // A stop is an end: the node says so once, after the walk, on the render thread.
                    _finished = true;
                    context.Renderer.MarkEnded(owner);
                    return;
                }

                output[frame] = values is null ? constant : values[frame];
            }
        }
    }
}