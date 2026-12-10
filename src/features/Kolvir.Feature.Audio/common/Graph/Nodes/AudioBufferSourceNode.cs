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
    private readonly BufferSourceProcessor _processor;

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
        _processor = new BufferSourceProcessor(this, context, buffer);
        _core = new AudioNodeCore(
            context,
            nameof(AudioBufferSourceNode),
            inputCount: 0,
            outputCount: 1,
            _processor,
            [PlaybackRate, Detune],
            ChannelCountMode.Max,
            channelCount: Math.Max(1, buffer.NumberOfChannels),
            // The buffer decides the width: a stereo clip is a stereo output port. Without this the
            // port is mono (a source node has no input to take a width from), the processor writes
            // only the left plane, and the destination spreads that plane across both speakers - so
            // every stereo file plays mono.
            fixedOutputChannels: [Math.Max(1, buffer.NumberOfChannels)],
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
        get => _processor.Loop;
        set
        {
            _processor.Loop = value;
            Context.Renderer.SetLoop(_core, value);
        }
    }

    /// <summary>Where the loop begins, in seconds into the buffer. Zero means the beginning.</summary>
    public double LoopStart
    {
        get => _processor.LoopStart;
        set
        {
            _processor.LoopStart = value;
            Context.Renderer.SetLoopPoints(_core, _processor.LoopStart, _processor.LoopEnd);
        }
    }

    /// <summary>
    /// Where the loop ends, in seconds into the buffer. Zero means the end of the buffer.
    /// </summary>
    public double LoopEnd
    {
        get => _processor.LoopEnd;
        set
        {
            _processor.LoopEnd = value;
            Context.Renderer.SetLoopPoints(_core, _processor.LoopStart, _processor.LoopEnd);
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

        _processor.Begin(at, offset, duration);
        _core.StartNatively(at, offset, duration);
    }

    /// <summary>Stops playback at a time, without raising <see cref="Ended"/>.</summary>
    /// <param name="when">When to stop, in context seconds; zero means as soon as possible.</param>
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

    /// <summary>
    /// The reading and looping, which is the part a buffer source actually is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The read position is advanced one output frame at a time rather than recomputed from the
    /// elapsed time, so a ramped rate integrates exactly and a long play does not drift. It is in
    /// buffer frames, so a rate multiplier of 1 reads one buffer frame per output frame whatever the
    /// two sample rates are.
    /// </para>
    /// <para>
    /// Everything here is written by the UI thread and read by the render thread. The times are
    /// signal fields rather than interactions, because a start or a stop is one number and a graph
    /// that queued them would put a sound a quantum late for no gain - the value is read once per
    /// quantum, and a change mid-quantum applies at the next one.
    /// </para>
    /// </remarks>
    private sealed class BufferSourceProcessor(
        AudioBufferSourceNode owner,
        AudioContext context,
        AudioBuffer buffer) : AudioProcessor
    {
        private readonly int _bufferFrames = buffer.Length;
        private readonly int _bufferChannels = buffer.NumberOfChannels;
        private readonly int _bufferRate = buffer.SampleRate;
        private readonly int _contextRate = context.SampleRate;

        private double _startTime = double.PositiveInfinity;
        private double _offset;
        private double _duration;
        private double _stopTime = double.PositiveInfinity;
        private double _position;
        private bool _started;
        private bool _finished;

        public bool Loop { get; set; }

        public double LoopStart { get; set; }

        public double LoopEnd { get; set; }

        /// <summary>Schedules the start, which takes effect on the render thread at its own time.</summary>
        public void Begin(double when, double offset, double duration)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _startTime = when;
            _offset = Math.Clamp(offset, 0, Math.Max(0, (double)_bufferFrames / _bufferRate));
            _duration = Math.Max(0, duration);
            _position = _offset * _bufferRate;
        }

        /// <summary>Schedules the stop, which is not an end and raises nothing.</summary>
        public void Halt(double when) => _stopTime = when;

        public override TimeSpan TailTime => TimeSpan.Zero;

        public override unsafe void Process(in AudioQuantum quantum)
        {
            int frames = quantum.Frames;
            int channels = quantum.GetOutputChannelCount(0);

            if (_finished || !_started)
            {
                return;
            }

            double startTime = Volatile.Read(ref _startTime);
            double stopTime = Volatile.Read(ref _stopTime);
            double duration = Volatile.Read(ref _duration);
            double quantumStart = (double)context.Renderer.FramesRendered / _contextRate;
            double quantumEnd = quantumStart + ((double)frames / _contextRate);

            if (quantumEnd <= startTime)
            {
                return;
            }

            // One rate and one detune for the whole quantum, which is what k-rate means.
            double rate = Math.Max(0, owner.PlaybackRate.ConstantValue) *
                Math.Pow(2, owner.Detune.ConstantValue / 1200.0) *
                ((double)_bufferRate / _contextRate);

            int first = 0;
            if (quantumStart < startTime)
            {
                first = (int)Math.Ceiling((startTime - quantumStart) * _contextRate);
                first = Math.Clamp(first, 0, frames);
            }

            bool endedNaturally = false;
            bool stopped = false;

            for (int frame = first; frame < frames; frame++)
            {
                double time = quantumStart + ((double)frame / _contextRate);

                if (time >= stopTime)
                {
                    stopped = true;
                    break;
                }

                if (duration > 0 && time - startTime >= duration)
                {
                    endedNaturally = true;
                    break;
                }

                double position = _position;

                if (Loop)
                {
                    position = Wrap(position);
                }
                else if (position >= _bufferFrames)
                {
                    endedNaturally = true;
                    break;
                }

                for (int channel = 0; channel < channels; channel++)
                {
                    int sourceChannel = Math.Min(channel, _bufferChannels - 1);
                    quantum.GetOutput(0, channel)[frame] = Read(sourceChannel, position);
                }

                _position += rate;
            }

            if (endedNaturally || stopped)
            {
                _finished = true;

                if (endedNaturally)
                {
                    // Raised after the walk rather than here: a handler is application code, and the
                    // render region is the one place it must not run.
                    context.Renderer.MarkEnded(owner);
                }
            }
        }

        /// <summary>Wraps a read position into the loop region.</summary>
        private double Wrap(double position)
        {
            double end = LoopEnd > 0 ? Math.Min(LoopEnd, (double)_bufferFrames / _bufferRate) * _bufferRate : _bufferFrames;
            double start = LoopStart > 0 ? Math.Min(LoopStart * _bufferRate, end) : 0;

            if (end <= start)
            {
                return start;
            }

            if (position < start)
            {
                return start;
            }

            double span = end - start;

            if (position < end)
            {
                return position;
            }

            return start + ((position - start) % span);
        }

        /// <summary>Reads one sample at a fractional position, interpolating between its neighbours.</summary>
        private unsafe float Read(int channel, double position)
        {
            int index = (int)position;
            double fraction = position - index;
            int next = index + 1 < _bufferFrames ? index + 1 : index;
            float* plane = buffer.GetChannelPointer(channel);
            float first = plane[index];
            float second = plane[next];

            return (float)(first + ((second - first) * fraction));
        }
    }

    /// <inheritdoc/>
    void IEndedNotifier.RaiseEnded() => Ended?.Invoke();
}
