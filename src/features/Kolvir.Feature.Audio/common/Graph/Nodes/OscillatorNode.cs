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

        _core = new AudioNodeCore(
            context,
            nameof(OscillatorNode),
            inputCount: 0,
            outputCount: 1,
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

        _hasWave = true;
        _type = OscillatorType.Custom;
        Context.Renderer.SetPeriodicWave(_core, wave.Real, wave.Imag, wave.Normalized);
    }

    /// <summary>Starts the oscillator, now or at a time on the context's clock.</summary>
    /// <param name="when">When to start, in seconds, or 0 for now.</param>
    /// <remarks>Calling it twice is a no-op, because a source starts once and there is no second start.</remarks>
    public void Start(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

        _core.StartNatively(at);
    }

    /// <summary>Stops the oscillator, now or at a time on the context's clock.</summary>
    /// <param name="when">When to stop, in seconds, or 0 for now.</param>
    public void Stop(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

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
    private bool _hasWave;
}