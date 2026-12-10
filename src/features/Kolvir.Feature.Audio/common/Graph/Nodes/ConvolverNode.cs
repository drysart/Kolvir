namespace Kolvir.Feature.Audio;

/// <summary>
/// Convolution with an impulse response: what a reverb is when the room is a recording.
/// </summary>
/// <remarks>
/// <para>
/// <b>Uniform partitioned convolution, partitioned at the render quantum.</b> The response is cut into
/// 128-frame pieces and each is transformed once, when the buffer is given; every quantum the incoming
/// block is transformed once and multiplied into the store, and one inverse transform produces the
/// output. Partitioning at exactly the quantum is what makes the added latency zero: the output for
/// block <c>n</c> uses the transform of block <c>n</c> immediately.
/// </para>
/// <para>
/// The cost is proportional to the response's length: five seconds at 44.1 kHz is 1,724 partitions and
/// roughly 3.5 MB per channel, which is why <see cref="Buffer"/> refuses anything longer than ten
/// seconds. The specification sets no limit; accepting an hour-long file and failing on allocation
/// would be worse than saying no.
/// </para>
/// <para>
/// One or two channels, because that is what the specification allows a convolver. A mono response
/// convolves each input channel; a stereo response convolves the left input with the left response and
/// the right with the right, which is the usual two-convolution case rather than the specification's
/// four-way "true stereo" matrixing.
/// </para>
/// </remarks>
public sealed class ConvolverNode : IAudioNode, IAudioNodeInternal
{
    /// <summary>The longest impulse response a convolver will take, in seconds.</summary>
    public const double MaxImpulseSeconds = 10;

    private readonly AudioNodeCore _core;
    private readonly ConvolverProcessor _processor;

    /// <summary>Creates a convolver that passes its input through until a response is given.</summary>
    /// <param name="context">The context to render in.</param>
    public ConvolverNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        _processor = new ConvolverProcessor();

        _core = new AudioNodeCore(
            context,
            nameof(ConvolverNode),
            inputCount: 1,
            outputCount: 1,
            _processor,
            [],
            ChannelCountMode.Max,
            channelCount: 2,
            // A convolver is built without a response, because the node is: `Buffer` is set afterwards,
            // and a response travels in a box rather than through a constructor.
            native: new ConvolverNodeSpec(0, 0, 0, IntPtr.Zero, Normalize)
            {
                Kind = KolvirAudioAbi.NodeConvolver,
            });
    }

    /// <summary>The impulse response, or null to pass the input through.</summary>
    /// <exception cref="ArgumentException">The buffer has no frames, or is longer than ten seconds.</exception>
    public AudioBuffer? Buffer
    {
        get => _processor.Impulse;
        set
        {
            if (value is { } buffer)
            {
                if (buffer.Length == 0)
                {
                    throw new ArgumentException("An impulse response with no frames is not a response.", nameof(value));
                }

                if (buffer.Duration > TimeSpan.FromSeconds(MaxImpulseSeconds))
                {
                    throw new ArgumentException(
                        $"An impulse response of {buffer.Duration.TotalSeconds:0.#} s is longer than the " +
                        $"{MaxImpulseSeconds} s this convolver accepts: its partitions are megabytes, and the " +
                        "specification's unlimited length is a way to run out of memory.",
                        nameof(value));
                }
            }

            _processor.SetImpulse(value, Normalize);

            if (value is { } response)
            {
                Context.Renderer.SetImpulse(
                    _core,
                    response.NumberOfChannels,
                    response.Length,
                    response.SampleRate,
                    response.Planes,
                    Normalize);
            }
            else
            {
                Context.Renderer.ClearImpulse(_core);
            }
        }
    }

    /// <summary>
    /// Whether the response is scaled to unit energy as it is given, which is the default.
    /// </summary>
    /// <remarks>
    /// The specification normalises by an empirical calibration constant. This scales the response so
    /// its energy is one, which is the same intention - a response is a shape, not a level - with a
    /// rule a caller can predict from the file they chose.
    /// </remarks>
    public bool Normalize { get; set; } = true;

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
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 2, nameof(value));
            _core.ChannelCount = value;
        }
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
    /// The partitioned store: one input spectrum history per channel, the response's spectra, and the
    /// two working buffers the transform reads and writes.
    /// </summary>
    private sealed class ConvolverProcessor : AudioProcessor
    {
        private const int Block = AudioGraphConstants.FramesPerQuantum;
        private const int Size = Block * 2;
        private const int MaxChannels = 2;

        private readonly object _gate = new();
        private readonly Fft _transform = new(Size);
        private readonly float[] _frameReal = new float[Size];
        private readonly float[] _frameImaginary = new float[Size];
        private readonly float[] _sumReal = new float[Size];
        private readonly float[] _sumImaginary = new float[Size];
        private float[][] _tail = [];

        private float[][] _responseReal = [];
        private float[][] _responseImaginary = [];
        private int _partitions;
        private int _frames;

        /// <summary>The response in force, for the property that gave it.</summary>
        public AudioBuffer? Impulse { get; private set; }

        public override TimeSpan TailTime => TimeSpan.FromSeconds(MaxImpulseSeconds);

        /// <summary>Transforms a response into partitions, outside the render region.</summary>
        /// <param name="buffer">The response, or null.</param>
        /// <param name="normalize">Whether to scale it to unit energy.</param>
        public void SetImpulse(AudioBuffer? buffer, bool normalize)
        {
            lock (_gate)
            {
                Impulse = buffer;

                if (buffer is null)
                {
                    _responseReal = [];
                    _responseImaginary = [];
                    _tail = [];
                    _partitions = 0;
                    _frames = 0;
                    return;
                }

                int frames = buffer.Length;
                int channels = Math.Min(buffer.NumberOfChannels, MaxChannels);
                int partitions = (frames + Block - 1) / Block;

                _responseReal = new float[channels][];
                _responseImaginary = new float[channels][];

                var real = new float[Size];
                var imaginary = new float[Size];

                for (int channel = 0; channel < channels; channel++)
                {
                    var plane = buffer.GetChannelData(channel);
                    double energy = 0;

                    for (int i = 0; i < frames; i++)
                    {
                        energy += plane[i] * (double)plane[i];
                    }

                    double gain = normalize && energy > 0 ? 1 / Math.Sqrt(energy) : 1;

                    _responseReal[channel] = new float[partitions * Size];
                    _responseImaginary[channel] = new float[partitions * Size];

                    for (int partition = 0; partition < partitions; partition++)
                    {
                        Array.Clear(real);
                        Array.Clear(imaginary);

                        int offset = partition * Block;

                        for (int i = 0; i < Block && offset + i < frames; i++)
                        {
                            real[i] = (float)(plane[offset + i] * gain);
                        }

                        _transform.Forward(real, imaginary);

                        int start = partition * Size;
                        Array.Copy(real, 0, _responseReal[channel], start, Size);
                        Array.Copy(imaginary, 0, _responseImaginary[channel], start, Size);
                    }
                }

                // One tail line per channel: the whole response plus a block of room, because a
                // partition's contribution starts one partition-length further along.
                _tail = new float[MaxChannels][];

                for (int channel = 0; channel < MaxChannels; channel++)
                {
                    _tail[channel] = new float[(partitions * Block) + Block];
                }

                _partitions = partitions;
                _frames = frames;
            }
        }

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int channels = Math.Min(quantum.GetInputChannelCount(0), MaxChannels);
            int partitions = _partitions;

            for (int channel = 0; channel < channels; channel++)
            {
                var input = quantum.GetInput(0, channel);
                var output = quantum.GetOutput(0, channel);

                if (partitions == 0)
                {
                    input.CopyTo(output);
                    continue;
                }

                // One forward transform of this block, then one inverse per partition. Partition p
                // multiplies the same block and lands p partition-lengths later in the tail line,
                // which is what makes the alignment exact: a partition's result starts at p * 128,
                // not at the block boundary the transform was framed on.
                Array.Clear(_frameReal);
                Array.Clear(_frameImaginary);
                input.CopyTo(_frameReal);

                _transform.Forward(_frameReal, _frameImaginary);

                var responseReal = _responseReal[Math.Min(channel, _responseReal.Length - 1)];
                var responseImaginary = _responseImaginary[Math.Min(channel, _responseImaginary.Length - 1)];
                float[] tail = _tail[channel];

                for (int partition = 0; partition < partitions; partition++)
                {
                    Array.Clear(_sumReal);
                    Array.Clear(_sumImaginary);
                    int responseStart = partition * Size;

                    for (int i = 0; i < Size; i++)
                    {
                        float xr = _frameReal[i];
                        float xi = _frameImaginary[i];
                        float hr = responseReal[responseStart + i];
                        float hi = responseImaginary[responseStart + i];

                        _sumReal[i] = (xr * hr) - (xi * hi);
                        _sumImaginary[i] = (xr * hi) + (xi * hr);
                    }

                    _transform.Inverse(_sumReal, _sumImaginary);

                    int offset = partition * Block;

                    for (int frame = 0; frame < Block; frame++)
                    {
                        tail[offset + frame] += _sumReal[frame];
                        tail[offset + Block + frame] += _sumReal[Block + frame];
                    }
                }

                for (int frame = 0; frame < Block; frame++)
                {
                    output[frame] = tail[frame];
                }

                // The line moves on by one block: what was two blocks away is one block nearer.
                Array.Copy(tail, Block, tail, 0, tail.Length - Block);
                Array.Clear(tail, tail.Length - Block, Block);
            }
        }
    }
}