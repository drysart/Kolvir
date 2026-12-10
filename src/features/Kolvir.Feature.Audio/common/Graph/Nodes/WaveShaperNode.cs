namespace Kolvir.Feature.Audio;

/// <summary>
/// A distortion: every sample is passed through a transfer curve, linearly interpolated.
/// </summary>
/// <remarks>
/// <para>
/// The curve runs from an input of -1 at its first entry to +1 at its last, so a curve of two entries
/// is a hard clip at those values and a long one is a measured valve characteristic. An input outside
/// [-1, 1] a value uses the nearest end rather than wrapping, which is what the specification says and
/// what makes a curve predictable.
/// </para>
/// <para>
/// <b>Oversampling is not supported.</b> The specification defines <c>2x</c> and <c>4x</c> as "resample
/// up, shape, resample down" and prescribes no filter for either conversion, so every implementation
/// differs; <see cref="Oversample"/> throws rather than shipping a sound that is nobody else's.
/// Shaping at the context's own rate is what a curve was written for.
/// </para>
/// </remarks>
public sealed class WaveShaperNode : IAudioNode, IAudioNodeInternal
{
    private readonly AudioNodeCore _core;
    private float[]? _curve;
    private WaveShaperOversampling _oversampling;

    /// <summary>Creates a shaper that passes its input through unchanged until a curve is given.</summary>
    /// <param name="context">The context to render in.</param>
    public WaveShaperNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        _core = new AudioNodeCore(
            context,
            nameof(WaveShaperNode),
            inputCount: 1,
            outputCount: 1,
            new ShaperProcessor(this),
            [],
            ChannelCountMode.Max,
            channelCount: 2,
            native: new SimpleNodeSpec { Kind = KolvirAudioAbi.NodeWaveShaper });
    }

    /// <summary>The transfer curve, whose first entry is the value for -1 and last for +1.</summary>
    /// <remarks>
    /// The setter copies, so the shaper's curve cannot change under the render thread while it is
    /// reading it; the getter returns the copy in force.
    /// </remarks>
    public float[]? Curve
    {
        get => _curve;
        set
        {
            if (value is { Length: < 2 })
            {
                throw new ArgumentException(
                    "A curve needs at least two entries, because it maps an input of -1 to its first and " +
                    "of +1 to its last.",
                    nameof(value));
            }

            _curve = value?.ToArray();

            if (_curve is { } curve)
            {
                Context.Renderer.SetCurve(_core, curve);
            }
        }
    }

    /// <summary>How many times the input is oversampled, which is only ever <see cref="WaveShaperOversampling.None"/>.</summary>
    /// <exception cref="NotSupportedException">Set to <see cref="WaveShaperOversampling.X2"/> or <see cref="WaveShaperOversampling.X4"/>.</exception>
    public WaveShaperOversampling Oversample
    {
        get => _oversampling;
        set
        {
            if (value != WaveShaperOversampling.None)
            {
                throw new NotSupportedException(
                    "Oversampling a wave shaper means resampling up, shaping and resampling down, and the " +
                    "specification prescribes no filter for either conversion - every browser's 2x and 4x " +
                    "therefore differ. Shaping at the context's rate is what a curve is written for.");
            }

            _oversampling = value;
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

    /// <summary>Reads the curve once per quantum, then interpolates it per sample.</summary>
    private sealed class ShaperProcessor(WaveShaperNode owner) : AudioProcessor
    {
        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = quantum.GetInputChannelCount(0);
            var curve = owner.Curve;

            for (int channel = 0; channel < channels; channel++)
            {
                var input = quantum.GetInput(0, channel);
                var output = quantum.GetOutput(0, channel);

                if (curve is null)
                {
                    input.CopyTo(output);
                    continue;
                }

                int last = curve.Length - 1;

                for (int frame = 0; frame < input.Length; frame++)
                {
                    double position = (Math.Clamp(input[frame], -1f, 1f) + 1) * 0.5 * last;
                    int index = (int)position;

                    if (index >= last)
                    {
                        output[frame] = curve[last];
                        continue;
                    }

                    double fraction = position - index;
                    float first = curve[index];

                    output[frame] = (float)(first + ((curve[index + 1] - first) * fraction));
                }
            }
        }
    }
}