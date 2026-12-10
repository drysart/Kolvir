namespace Kolvir.Feature.Audio;

/// <summary>
/// A tone: one of the four standard waveforms, or a <see cref="PeriodicWave"/> that an application
/// built from Fourier coefficients.
/// </summary>
/// <remarks>
/// <para>
/// The simplest source in the graph and the one that proves the graph works: no buffer, no decoding,
/// and a frequency that is an <see cref="AudioParam"/> - so a ramp on it is a glissando rather than a
/// series of steps.
/// </para>
/// <para>
/// <b>Band-limited by construction.</b> Each octave has its own table holding only the harmonics that
/// fit under the Nyquist frequency at the top of that octave, so a sawtooth at 220 Hz has no partials
/// that fold back down the spectrum. The alternative - a naive waveform - aliases audibly, and it is
/// the first thing anyone tries.
/// </para>
/// <para>
/// <b>The tables are shared.</b> A bank depends only on the rate and the waveform, so every square
/// oscillator on a context reads the same one; a <see cref="PeriodicWave"/> builds its own, because
/// its coefficients are its own.
/// </para>
/// <para>
/// It has no input and one mono output. <see cref="Start"/> may be called once and is scheduled like
/// any other source's: silence before <c>when</c>, sound after it, and
/// <see cref="Ended"/> after a <see cref="Stop"/>.
/// </para>
/// </remarks>
public sealed class OscillatorNode : IAudioNode, IAudioNodeInternal, IEndedNotifier
{
    private readonly AudioNodeCore _core;
    private readonly OscillatorProcessor _processor;

    /// <summary>Creates an oscillator, silent until it is started.</summary>
    /// <param name="context">The context to render in.</param>
    public OscillatorNode(AudioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfDisposed();

        Frequency = new AudioParam(
            context,
            440f,
            -context.SampleRate / 2f,
            context.SampleRate / 2f,
            AudioParamAutomationRate.ARate);

        Detune = new AudioParam(context, 0f, -153_600f, 153_600f, AudioParamAutomationRate.ARate);

        _processor = new OscillatorProcessor(this, context, Frequency, Detune)
        {
            Bank = WaveTableBank.ForBuiltIn(context.SampleRate, OscillatorType.Sine),
        };

        _core = new AudioNodeCore(
            context,
            nameof(OscillatorNode),
            inputCount: 0,
            outputCount: 1,
            _processor,
            [Frequency, Detune],
            ChannelCountMode.Max,
            channelCount: 1,
            native: new OscillatorNodeSpec((uint)Type) { Kind = KolvirAudioAbi.NodeOscillator });

        _core.EndedNotifier = this;
    }

    /// <summary>The frequency in Hz, a-rate, 440 by default.</summary>
    public AudioParam Frequency { get; }

    /// <summary>The detune in cents, a-rate: 1200 of them double the frequency.</summary>
    public AudioParam Detune { get; }

    /// <summary>
    /// The waveform, which starts as a sine and becomes <see cref="OscillatorType.Custom"/> when a
    /// <see cref="PeriodicWave"/> is given.
    /// </summary>
    /// <exception cref="InvalidOperationException">Set to <see cref="OscillatorType.Custom"/> before any wave was set.</exception>
    public OscillatorType Type
    {
        get => _type;
        set
        {
            if (value == OscillatorType.Custom && !_hasWave)
            {
                throw new InvalidOperationException(
                    "An oscillator has no custom waveform until SetPeriodicWave is given one. Setting the " +
                    "type to Custom would leave it with no shape to play.");
            }

            _type = value;

            if (value != OscillatorType.Custom)
            {
                _processor.Bank = WaveTableBank.ForBuiltIn(Context.SampleRate, value);
                Context.Renderer.SetOscillatorWaveform(_core, (uint)value);
            }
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

    /// <summary>Raised once the oscillator has stopped, after the quantum that reached the stop time.</summary>
    /// <remarks>
    /// Raised on the render thread, like every source's end: a handler that touches a control has to
    /// marshal with <c>Application.BeginInvoke</c>.
    /// </remarks>
    public event Action? Ended;

    /// <summary>Makes a wave the oscillator's waveform, which also sets <see cref="Type"/> to Custom.</summary>
    /// <param name="wave">The waveform to play.</param>
    public void SetPeriodicWave(PeriodicWave wave)
    {
        ArgumentNullException.ThrowIfNull(wave);

        _wave = wave;
        _hasWave = true;
        _type = OscillatorType.Custom;
        _processor.Bank = wave.Bank;
        Context.Renderer.SetPeriodicWave(_core, wave.Real, wave.Imag, wave.Normalized);
    }

    /// <summary>Starts the oscillator, now or at a time on the context's clock.</summary>
    /// <param name="when">When to start, in seconds, or 0 for now.</param>
    /// <remarks>Calling it twice is a no-op, because a source starts once and there is no second start.</remarks>
    public void Start(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

        _processor.Begin(at);
        _core.StartNatively(at);
    }

    /// <summary>Stops the oscillator, now or at a time on the context's clock.</summary>
    /// <param name="when">When to stop, in seconds, or 0 for now.</param>
    public void Stop(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

        _processor.Halt(at);
        _core.StopNatively(at);
    }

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

    private OscillatorType _type = OscillatorType.Sine;
    private PeriodicWave? _wave;
    private bool _hasWave;

    /// <summary>
    /// The phase and the table. Everything here runs on the render thread; the waveform arrives as a
    /// reference the UI thread swaps, which is atomic and needs no command.
    /// </summary>
    private sealed class OscillatorProcessor(
        OscillatorNode owner,
        AudioContext context,
        AudioParam frequency,
        AudioParam detune) : AudioProcessor
    {
        private readonly int _rate = context.SampleRate;
        private double _phase;
        private double _startTime = double.PositiveInfinity;
        private double _stopTime = double.PositiveInfinity;
        private bool _started;
        private bool _finished;

        private WaveTableBank _bank = WaveTableBank.ForBuiltIn(context.SampleRate, OscillatorType.Sine);

        /// <summary>The tables to read: one of the shared banks, or a periodic wave's own.</summary>
        public WaveTableBank Bank
        {
            get => _bank;
            set => Volatile.Write(ref _bank, value);
        }

        /// <summary>Schedules the start, which takes effect on the render thread at its own time.</summary>
        public void Begin(double when)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _startTime = when;
            _phase = 0;
        }

        /// <summary>Schedules the stop, which is what raises the end.</summary>
        public void Halt(double when) => _stopTime = Math.Min(_stopTime, when);

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int frames = quantum.Frames;

            if (_finished || !_started)
            {
                return;
            }

            var output = quantum.GetOutput(0, 0);
            double startTime = Volatile.Read(ref _startTime);
            double stopTime = Volatile.Read(ref _stopTime);
            double quantumStart = (double)context.Renderer.FramesRendered / _rate;
            double quantumEnd = quantumStart + ((double)frames / _rate);

            if (quantumEnd <= startTime)
            {
                return;
            }

            var bank = Volatile.Read(ref _bank);
            bool constantRate = frequency.IsConstant && detune.IsConstant;
            double fixedFrequency = ConstantFrequency(frequency, detune);

            for (int frame = 0; frame < frames; frame++)
            {
                double time = quantumStart + ((double)frame / _rate);

                if (time >= stopTime)
                {
                    _finished = true;
                    context.Renderer.MarkEnded(owner);
                    return;
                }

                if (time < startTime)
                {
                    continue;
                }

                double value = constantRate ? fixedFrequency : FrequencyAt(frequency, detune, frame);

                if (!(value > 0))
                {
                    // A negative or zero frequency has no table: it is silence, and the phase holds.
                    continue;
                }

                output[frame] = bank.Read(bank.BandFor(value), _phase);

                _phase += value / _rate;

                if (_phase >= 1)
                {
                    _phase -= Math.Floor(_phase);
                }
            }
        }

        /// <summary>The frequency in Hz for one frame: the parameter, bent by the detune in cents.</summary>
        private static unsafe double FrequencyAt(AudioParam frequency, AudioParam detune, int frame)
        {
            float value = frequency.IsConstant ? frequency.ConstantValue : frequency.Values[frame];
            float cents = detune.IsConstant ? detune.ConstantValue : detune.Values[frame];

            return cents == 0 ? value : value * Math.Pow(2, cents / 1200.0);
        }

        private static double ConstantFrequency(AudioParam frequency, AudioParam detune)
        {
            float value = frequency.ConstantValue;
            float cents = detune.ConstantValue;

            return cents == 0 ? value : value * Math.Pow(2, cents / 1200.0);
        }
    }
}