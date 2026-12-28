namespace Kolvir.Feature.Audio;

/// <summary>
/// Plays an <see cref="Audio.AudioBuffer"/>: once, or round and round a region of it, at a rate that
/// can change while it plays.
/// </summary>
/// <remarks>
/// <para>
/// The source node is why scheduling exists in the graph at all. <see cref="Start"/> and
/// <see cref="Stop"/> take a time in context seconds, so a sound can be lined up to begin exactly
/// where another ended rather than as soon as the call happens to be made - and it is what lets a
/// paused voice resume from an offset, which is the spec's own answer for "continue from here".
/// </para>
/// <para>
/// <b>The rate is applied by this node, not by the buffer or the device.</b> A buffer at 48 kHz
/// played on a 44.1 kHz context is resampled here, which is what the specification says and what
/// lets one clip play on two devices with different contexts without a second copy. Reads are
/// linearly interpolated, so a fractional or ramped rate is smooth rather than stepped.
/// </para>
/// <para>
/// <see cref="Ended"/> is raised from the render thread when the buffer runs out or the requested
/// duration expires - never when the application stops it. A handler must not block or touch a
/// control; the feature's own voice marshals it to the UI thread, and an application using the graph
/// directly is expected to do the same.
/// </para>
/// </remarks>
public sealed class AudioBufferSourceNode : IAudioNode, IAudioNodeInternal, IEndedNotifier
{
    private readonly AudioNodeCore _core;
    private bool _loop;
    private double _loopStart;
    private double _loopEnd;

    /// <summary>Creates a source that is silent until it is started.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="buffer">The samples to play, which the caller keeps alive.</param>
    public AudioBufferSourceNode(AudioContext context, AudioBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(buffer);
        context.ThrowIfDisposed();

        Buffer = buffer;
        PlaybackRate = new AudioParam(context, 1f, float.MinValue, float.MaxValue, AudioParamAutomationRate.KRate);
        Detune = new AudioParam(context, 0f, float.MinValue, float.MaxValue, AudioParamAutomationRate.KRate);
        _core = new AudioNodeCore(
            context,
            nameof(AudioBufferSourceNode),
            inputCount: 0,
            outputCount: 1,
            [PlaybackRate, Detune],
            ChannelCountMode.Max,
            channelCount: Math.Max(1, buffer.NumberOfChannels),
            native: new BufferNodeSpec(
                Math.Max(1, buffer.NumberOfChannels),
                buffer.Length,
                buffer.SampleRate,
                buffer.Planes)
            {
                Kind = KolvirAudioAbi.NodeBufferSource,
            });

        _core.EndedNotifier = this;
    }

    /// <summary>The buffer being played.</summary>
    public AudioBuffer Buffer { get; }

    /// <summary>Whether playback repeats for ever, or until the source is stopped.</summary>
    public bool Loop
    {
        get => _loop;
        set
        {
            _loop = value;
            Context.Renderer.SetLoop(_core, value);
        }
    }

    /// <summary>Where the loop begins, in seconds into the buffer. Zero means the beginning.</summary>
    public double LoopStart
    {
        get => _loopStart;
        set
        {
            _loopStart = value;
            Context.Renderer.SetLoopPoints(_core, _loopStart, _loopEnd);
        }
    }

    /// <summary>
    /// Where the loop ends, in seconds into the buffer. Zero means the end of the buffer.
    /// </summary>
    public double LoopEnd
    {
        get => _loopEnd;
        set
        {
            _loopEnd = value;
            Context.Renderer.SetLoopPoints(_core, _loopStart, _loopEnd);
        }
    }

    /// <summary>The rate multiplier, one for the buffer's own rate. k-rate.</summary>
    public AudioParam PlaybackRate { get; }

    /// <summary>The same rate in cents, so a pitch change can be scheduled in musical units. k-rate.</summary>
    public AudioParam Detune { get; }

    /// <summary>
    /// Raised on the render thread when the buffer runs out or the requested duration expires.
    /// </summary>
    /// <remarks>
    /// Not raised for a source the application stopped: a stop is something the application already
    /// knows about, and a chained sound must not be triggered by its own teardown.
    /// </remarks>
    public event Action? Ended;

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

    /// <summary>Starts playback, once, at a time and from an offset.</summary>
    /// <param name="when">When to begin, in context seconds; zero means as soon as possible.</param>
    /// <param name="offset">How far into the buffer to begin, in seconds.</param>
    /// <param name="duration">
    /// How long to play for, in seconds, or zero for the whole buffer. A duration shorter than the
    /// rest of the buffer ends the sound where it says rather than where the buffer does.
    /// </param>
    /// <remarks>
    /// A second call does nothing: a source plays once, and playing it again is a new source at the
    /// remembered offset, which is exactly how a paused voice resumes.
    /// </remarks>
    public void Start(double when = 0, double offset = 0, double duration = 0)
    {
        Context.ThrowIfDisposed();

        double at = when <= 0 ? Context.CurrentTime : when;

        _core.StartNatively(at, offset, duration);
    }

    /// <summary>Stops playback at a time, without raising <see cref="Ended"/>.</summary>
    /// <param name="when">When to stop, in context seconds; zero means as soon as possible.</param>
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
}
