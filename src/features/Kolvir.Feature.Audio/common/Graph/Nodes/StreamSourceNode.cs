namespace Kolvir.Feature.Audio;

/// <summary>
/// Plays an <see cref="IAudioStreamDecoder"/>: a sound that is decoded as it is heard rather than
/// held in memory.
/// </summary>
/// <remarks>
/// <para>
/// <b>The other source node, and the reason the facade has two.</b> A decoded clip is a buffer and a
/// read position; a stream is a decoder on one thread writing into a bounded ring that this node
/// drains on the render thread. Everything above the source is identical - the same gain, the same
/// destination, the same <see cref="Voice"/> - so an application that streams a track writes the code
/// it writes for a click.
/// </para>
/// <para>
/// <b>The render thread never decodes, waits or allocates.</b> A feeder thread fills the ring; when
/// there are fewer than a quantum's worth of frames this node plays what there is, leaves the rest of
/// the quantum silent and counts the shortfall. That is an underrun rather than a stall: a 40-frame
/// gap at 44.1 kHz is 0.9 ms, while a render thread that waited for a decode would be a dropout in
/// everything else on the device too.
/// </para>
/// <para>
/// <b>The rate is applied here, exactly as <see cref="AudioBufferSourceNode"/> applies it.</b> A
/// 48 kHz stream in a 44.1 kHz context has to sound like a 48 kHz buffer in one, so the same linear
/// interpolation over the same fractional position is used: the two nodes differ in where their
/// samples come from, not in what they do with them.
/// </para>
/// <para>
/// <b>It borrows the decoder; the clip owns it.</b> Disposing this node stops the feeder but does not
/// touch the decoder, and disposing the clip is what releases the stream the decoder reads - which is
/// also the only way a read parked on a stalled network stream is aborted, because .NET cannot
/// interrupt a synchronous read.
/// </para>
/// <para>
/// <b>A seek is a command, not a cross-thread call.</b> The render thread publishes the request and
/// plays silence; the feeder performs the decoder's seek, flushes the ring and publishes that it is
/// done. A seek is therefore followed by a short gap - the refill - and a player that pauses, seeks
/// and resumes hides it entirely.
/// </para>
/// </remarks>
public sealed class StreamSourceNode : IAudioNode, IAudioNodeInternal, IEndedNotifier
{
    /// <summary>How many frames the feeder decodes at a time.</summary>
    internal const int BlockFrames = 1024;

    private readonly AudioNodeCore _core;
    private readonly StreamSourceProcessor _processor;
    private readonly IAudioStreamDecoder _decoder;
    private readonly AudioStreamRing _ring;
    private readonly float[] _scratch;
    private readonly int _channels;
    private readonly int _sourceRate;
    private readonly int _contextRate;
    private readonly double _ratePerFrame;
    private readonly bool _threaded;

    private readonly ManualResetEventSlim _wake = new(false);

    private Thread? _feeder;
    private int _feeding = 1;

    private double _position;
    private double _startTime = double.PositiveInfinity;
    private double _stopTime = double.PositiveInfinity;
    private bool _started;
    private bool _finished;

    private int _parked;
    private int _buffering;
    private int _inputEnded;
    private int _faulted;
    private string? _failure;
    private long _playedFrames;
    private long _underruns;
    private long _seekTargetFrames;
    private int _seekRequested;
    private int _seekApplied;

    /// <summary>Creates a source over a decoder, starting its feeder on the first play.</summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="decoder">The decoder, which this borrows and does not dispose.</param>
    public StreamSourceNode(AudioContext context, IAudioStreamDecoder decoder)
        : this(context, decoder, thread: true)
    {
    }

    /// <summary>
    /// Creates a source over a decoder, with the feeding mode chosen by the caller.
    /// </summary>
    /// <param name="context">The context to render in.</param>
    /// <param name="decoder">The decoder, which this borrows and does not dispose.</param>
    /// <param name="thread">
    /// True to feed on a dedicated thread - production - or false to feed only when
    /// <see cref="Fill"/> is called, which is how a test renders a stream one quantum at a time
    /// without a thread existing at all.
    /// </param>
    internal StreamSourceNode(AudioContext context, IAudioStreamDecoder decoder, bool thread)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(decoder);
        context.ThrowIfDisposed();

        _decoder = decoder;
        _contextRate = context.SampleRate;
        _sourceRate = decoder.Format.SampleRate;
        _channels = decoder.Format.Channels;
        _ratePerFrame = (double)_sourceRate / _contextRate;
        _threaded = thread;

        // Half a second of source frames: deep enough that a slow decode is absorbed, shallow enough
        // that a seek's refill stays short.
        _ring = new AudioStreamRing(_channels, Math.Max(BlockFrames * 2, _sourceRate / 2));
        _scratch = new float[BlockFrames * _channels];

        _processor = new StreamSourceProcessor(this, context);
        _core = new AudioNodeCore(
            context,
            nameof(StreamSourceNode),
            inputCount: 0,
            outputCount: 1,
            _processor,
            [],
            ChannelCountMode.Max,
            channelCount: Math.Max(1, _channels),
            // The decoder's format decides the width, exactly as the buffer decides it for a decoded
            // clip: a stereo stream is a stereo output port, so its two planes reach the destination
            // as two channels instead of one plane spread across both speakers.
            fixedOutputChannels: [Math.Max(1, _channels)]);
    }

    /// <summary>Raised on the render thread when the decoder reaches the end of its input.</summary>
    /// <remarks>
    /// The same contract <see cref="AudioBufferSourceNode.Ended"/> has: never for a stop, and a handler
    /// must not block or touch a control. A decode failure arrives as an end as well, which is why
    /// <see cref="Faulted"/> and <see cref="Failure"/> exist.
    /// </remarks>
    public event Action? Ended;

    /// <summary>The decoder being played, which this node borrows.</summary>
    public IAudioStreamDecoder Decoder => _decoder;

    /// <summary>
    /// Marks the end of the input as already reached, which is how a second pass starts where it is.
    /// </summary>
    /// <remarks>
    /// A finished pass leaves the node believing the stream is spent, and a node that believed that
    /// after a rewind would play nothing - so the voice that ended its pass tells the source. It is on
    /// the node rather than in the voice because the flag is the node's, and it is a method rather
    /// than a settable property because there is exactly one caller: the end of a pass.
    /// </remarks>
    internal void MarkInputEnded() => Volatile.Write(ref _inputEnded, 1);

    /// <inheritdoc />
    AudioNodeCore IAudioNodeInternal.Core => _core;

    /// <summary>The rate and channel count of the source.</summary>
    public AudioFormat Format => _decoder.Format;

    /// <summary>How many source frames have been handed to the graph.</summary>
    public long FramesPlayed => Interlocked.Read(ref _playedFrames);

    /// <summary>How many quanta had to be filled with silence because the ring ran dry.</summary>
    public long Underruns => Interlocked.Read(ref _underruns);

    /// <summary>Whether the last quantum played silence because the ring ran dry.</summary>
    public bool IsBuffering => Volatile.Read(ref _buffering) != 0;

    /// <summary>Whether the decoder failed, which is an end with a reason rather than a finish.</summary>
    public bool Faulted => Volatile.Read(ref _faulted) != 0;

    /// <summary>What the decoder said when it failed, or null.</summary>
    public string? Failure => Volatile.Read(ref _failure);

    /// <summary>Where the stream is, in its own timeline.</summary>
    public TimeSpan Position
    {
        get
        {
            int rate = _sourceRate > 0 ? _sourceRate : 1;

            return TimeSpan.FromSeconds((double)Interlocked.Read(ref _playedFrames) / rate);
        }
    }

    /// <summary>Whether the decoder can go back to a position.</summary>
    public bool CanSeek => _decoder.CanSeek;

    /// <inheritdoc />
    public AudioContext Context => _core.Context;

    /// <inheritdoc />
    public int NumberOfInputs => _core.InputCount;

    /// <inheritdoc />
    public int NumberOfOutputs => _core.OutputCount;

    /// <inheritdoc />
    public ChannelCountMode ChannelCountMode
    {
        get => _core.ChannelCountMode;
        set => _core.ChannelCountMode = value;
    }

    /// <inheritdoc />
    public ChannelInterpretation ChannelInterpretation
    {
        get => _core.ChannelInterpretation;
        set => _core.ChannelInterpretation = value;
    }

    /// <inheritdoc />
    public int ChannelCount
    {
        get => _core.ChannelCount;
        set => _core.ChannelCount = value;
    }

    /// <summary>Starts playback at a time, and starts the feeder the first time it is called.</summary>
    /// <param name="when">When to begin, in context seconds; zero means as soon as possible.</param>
    /// <remarks>
    /// The feeder starts on play rather than when the node was built, because a clip that was opened
    /// and never played should not spend a thread on the common "load a track and do nothing" case.
    /// </remarks>
    public void Start(double when = 0)
    {
        Context.ThrowIfDisposed();

        _processor.Begin(when <= 0 ? Context.CurrentTime : when);
        StartFeeder();
    }

    /// <summary>Stops playback at a time, without raising <see cref="Ended"/>.</summary>
    /// <param name="when">When to stop, in context seconds; zero means as soon as possible.</param>
    public void Stop(double when = 0) => _processor.Halt(when <= 0 ? Context.CurrentTime : when);

    /// <summary>
    /// Continues a source that was stopped, from where it stopped.
    /// </summary>
    /// <remarks>
    /// A stop is not an end, so a resume clears it and carries on with the same decoder - there is no
    /// seek and no lost audio. It is only valid while the stream still has frames left: a source that
    /// ran out of input has ended, and resuming one would play silence that never finishes.
    /// </remarks>
    public void Resume()
    {
        Context.ThrowIfDisposed();

        Volatile.Write(ref _parked, 0);
        _processor.Continue();

        if (_threaded)
        {
            _wake.Set();

            return;
        }

        // A manual source is fed by its owner, so the resume itself has to say whether there is
        // anything left to play.
        Fill();
    }

    /// <summary>Pauses the sound without stopping the feeder or losing the position.</summary>
    /// <remarks>
    /// The node stops consuming and outputs silence; the feeder fills the ring and then blocks, so
    /// resuming picks up exactly where the read position stopped, on a stream that cannot seek.
    /// </remarks>
    public void Pause() => Volatile.Write(ref _parked, 1);

    /// <summary>Moves the stream to a position, refilling the ring from there.</summary>
    /// <param name="position">Where to move to, in the stream's own timeline.</param>
    /// <remarks>
    /// A no-op when <see cref="CanSeek"/> is false rather than an exception, so a slider event on a
    /// live stream does not throw. The seek is applied by the feeder, so it is followed by a short
    /// gap; the render thread plays silence until frames are back.
    /// </remarks>
    public void Seek(TimeSpan position)
    {
        if (!_decoder.CanSeek)
        {
            return;
        }

        long frames = Math.Max(0, (long)Math.Round(position.TotalSeconds * _sourceRate));

        Interlocked.Exchange(ref _seekTargetFrames, frames);
        Volatile.Write(ref _buffering, 1);
        Volatile.Write(ref _seekRequested, 1);
        _wake.Set();
    }

    /// <summary>How many frames the ring holds, which is the bound on how far the feeder can read ahead.</summary>
    internal int CapacityFrames => _ring.CapacityFrames;

    /// <summary>Feeds one block by hand: one step of what the feeder thread does in a loop.</summary>
    /// <remarks>
    /// It exists so a test can render a stream a quantum at a time with no thread anywhere, and it
    /// does exactly what the thread does - apply a seek, or read and append a block - so the two
    /// paths cannot drift.
    /// </remarks>
    internal void Fill() => Feed(applySeek: true, readBlock: true);

    /// <summary>One step of the feeder, shared by the thread and by a test's hand-feeding.</summary>
    /// <param name="applySeek">Whether a seek the render thread posted may be performed.</param>
    /// <param name="readBlock">Whether a block may be read.</param>
    /// <returns>False when the feeder must stop, which is a seek or a read that failed.</returns>
    private bool Feed(bool applySeek, bool readBlock)
    {
        if (Volatile.Read(ref _seekRequested) != 0)
        {
            return applySeek && ApplySeek();
        }

        if (Volatile.Read(ref _inputEnded) != 0 || Volatile.Read(ref _faulted) != 0)
        {
            return false;
        }

        if (_ring.FreeFrames < BlockFrames)
        {
            return true;
        }

        return !readBlock || ReadBlock();
    }

    /// <inheritdoc />
    public IAudioNode Connect(IAudioNode destination, int output = 0, int input = 0)
    {
        NodeConnections.Connect(_core, destination, output, input);
        return destination;
    }

    /// <inheritdoc />
    public void Disconnect() => _core.Disconnect(null);

    /// <inheritdoc />
    public void Disconnect(IAudioNode destination) => NodeConnections.Disconnect(_core, destination, -1, -1);

    /// <inheritdoc />
    public void Disconnect(IAudioNode destination, int output) =>
        NodeConnections.Disconnect(_core, destination, output, -1);

    /// <inheritdoc />
    public void Disconnect(IAudioNode destination, int output, int input) =>
        NodeConnections.Disconnect(_core, destination, output, input);

    /// <summary>Stops the feeder and releases the node. The decoder is not disposed here.</summary>
    /// <remarks>
    /// It signals the feeder and does not join it: the render thread must not wait for a decode and
    /// neither must the thread that owns the UI. A feeder parked inside a read that never returns
    /// outlives the node until that read does, which is why the clip closes the stream it owns.
    /// </remarks>
    public void Dispose()
    {
        Volatile.Write(ref _feeding, 0);
        _wake.Set();
        _core.Dispose();
    }

    /// <summary>The seek's second half, performed where the decoder lives.</summary>
    /// <returns>False when the decoder could not seek, which stops the feeder.</returns>
    private bool ApplySeek()
    {
        long target = Interlocked.Read(ref _seekTargetFrames);

        try
        {
            _decoder.Seek(TimeSpan.FromSeconds((double)target / _sourceRate));

            // The ring is renumbered so the next frame written is the one the seek asked for, which
            // is what lets the render thread name its position with a plain frame number.
            _ring.Clear(target);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fault(ex);
            return false;
        }

        Volatile.Write(ref _seekRequested, 0);
        Volatile.Write(ref _seekApplied, 1);

        return true;
    }

    /// <summary>Reads one block from the decoder and appends what came back.</summary>
    /// <returns>False when the decoder failed, which stops the feeder and ends the sound.</returns>
    private bool ReadBlock()
    {
        int read;

        try
        {
            read = _decoder.Read(_scratch);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fault(ex);
            return false;
        }

        if (read <= 0)
        {
            Volatile.Write(ref _inputEnded, 1);
            return true;
        }

        _ring.Write(_scratch.AsSpan(0, read));

        return true;
    }

    private void Fault(Exception ex)
    {
        Volatile.Write(ref _failure, ex.Message);
        Volatile.Write(ref _faulted, 1);
    }

    private void StartFeeder()
    {
        if (!_threaded || _feeder is not null)
        {
            return;
        }

        var feeder = new Thread(FeedLoop)
        {
            IsBackground = true,
            Name = $"Kolvir audio decode ({_decoder.Codec})",
        };

        try
        {
            // Bulk background work: below the UI and the render thread where the platform honours it.
            feeder.Priority = ThreadPriority.BelowNormal;
        }
        catch (PlatformNotSupportedException)
        {
            // Not every platform lets managed code set a thread's priority, and the decode is
            // correct without it.
        }

        _feeder = feeder;
        feeder.Start();
    }

    /// <summary>Fills while there is room, waits when there is not, and stops when told to.</summary>
    /// <remarks>
    /// It is a dedicated thread rather than a pool work item because it block-waits - on ring room
    /// and inside <c>Stream.Read</c> - and a parked pool thread starves a pool that re-ramps in
    /// hundreds of milliseconds.
    /// </remarks>
    private void FeedLoop()
    {
        while (Volatile.Read(ref _feeding) != 0)
        {
            if (!Feed(applySeek: true, readBlock: true))
            {
                // Either the decoder failed or the input ended: there is nothing left to fill, and
                // the render thread is the one that reports it.
                return;
            }

            if (Volatile.Read(ref _seekRequested) != 0
                || Volatile.Read(ref _inputEnded) != 0
                || Volatile.Read(ref _faulted) != 0
                || _ring.FreeFrames < BlockFrames)
            {
                // Nothing to do until something is consumed, so wait for that rather than spin. The
                // reset-then-check is what keeps a wake-up that arrives between them from being lost.
                _wake.Reset();

                if (Volatile.Read(ref _feeding) != 0
                    && Volatile.Read(ref _seekRequested) == 0
                    && (Volatile.Read(ref _inputEnded) != 0
                        || Volatile.Read(ref _faulted) != 0
                        || _ring.FreeFrames < BlockFrames))
                {
                    _wake.Wait();
                }
            }
        }
    }

    /// <inheritdoc />
    void IEndedNotifier.RaiseEnded() => Ended?.Invoke();

    /// <summary>
    /// The reading: one output frame at a time, at the context's rate, with the buffer source's own
    /// interpolation so the two sources produce the same samples from the same content.
    /// </summary>
    private sealed class StreamSourceProcessor(StreamSourceNode owner, AudioContext context) : AudioProcessor
    {
        private readonly int _contextRate = context.SampleRate;
        private readonly int _sourceRate = owner._sourceRate;
        private readonly int _sourceChannels = owner._channels;
        private readonly double _ratePerFrame = owner._ratePerFrame;

        public override TimeSpan TailTime => TimeSpan.Zero;

        /// <summary>Schedules the start, which takes effect on the render thread at its own time.</summary>
        public void Begin(double when)
        {
            if (owner._started)
            {
                return;
            }

            owner._started = true;
            owner._startTime = when;
        }

        /// <summary>Schedules the stop, which is not an end and raises nothing.</summary>
        public void Halt(double when) => owner._stopTime = when;

        /// <summary>Undoes a stop, unless the stream has ended, in which case nothing can continue.</summary>
        public void Continue()
        {
            if (owner._finished && Volatile.Read(ref owner._inputEnded) != 0)
            {
                return;
            }

            owner._finished = false;
            owner._stopTime = double.PositiveInfinity;
        }

        public override void Process(in AudioQuantum quantum)
        {
            int frames = quantum.Frames;
            int channels = quantum.GetOutputChannelCount(0);

            if (owner._finished || !owner._started)
            {
                return;
            }

            double startTime = Volatile.Read(ref owner._startTime);
            double stopTime = Volatile.Read(ref owner._stopTime);
            double quantumStart = (double)context.Renderer.FramesRendered / _contextRate;

            if (quantumStart + ((double)frames / _contextRate) <= startTime)
            {
                return;
            }

            // A parked voice is silence that advances nothing: the feeder fills the ring and blocks.
            if (Volatile.Read(ref owner._parked) != 0)
            {
                return;
            }

            if (Volatile.Read(ref owner._faulted) != 0)
            {
                owner._finished = true;
                context.Renderer.MarkEnded(owner);
                return;
            }

            // Adopt a seek the feeder has finished, once, before reading anything.
            if (Volatile.Read(ref owner._seekApplied) != 0 && Volatile.Read(ref owner._seekRequested) == 0)
            {
                owner._position = Interlocked.Read(ref owner._seekTargetFrames);
                Volatile.Write(ref owner._seekApplied, 0);
                Interlocked.Exchange(ref owner._playedFrames, (long)owner._position);
            }

            // Still refilling after a seek: the gap the plan documents, played as silence.
            if (Volatile.Read(ref owner._seekRequested) != 0)
            {
                return;
            }

            int first = 0;

            if (quantumStart < startTime)
            {
                first = (int)Math.Ceiling((startTime - quantumStart) * _contextRate);
                first = Math.Clamp(first, 0, frames);
            }

            var ring = owner._ring;
            long write = ring.WrittenFrames;
            long read = ring.ReadFrames;
            bool inputEnded = Volatile.Read(ref owner._inputEnded) != 0;
            bool starved = false;

            for (int frame = first; frame < frames; frame++)
            {
                double time = quantumStart + ((double)frame / _contextRate);

                if (time >= stopTime)
                {
                    owner._finished = true;
                    break;
                }

                long index = (long)owner._position;

                if (index < read)
                {
                    // The ring was renumbered under this quantum, which only a seek can do.
                    starved = true;
                    break;
                }

                if (index >= write)
                {
                    if (inputEnded)
                    {
                        owner._finished = true;
                        context.Renderer.MarkEnded(owner);
                    }
                    else
                    {
                        starved = true;
                    }

                    break;
                }

                double fraction = owner._position - index;

                for (int channel = 0; channel < channels; channel++)
                {
                    int sourceChannel = Math.Min(channel, _sourceChannels - 1);
                    float sample = ring.Sample(index, sourceChannel);
                    float next = index + 1 < write ? ring.Sample(index + 1, sourceChannel) : sample;

                    quantum.GetOutput(0, channel)[frame] = (float)(sample + ((next - sample) * fraction));
                }

                owner._position += _ratePerFrame;
            }

            ring.AdvanceTo((long)owner._position);
            Interlocked.Exchange(ref owner._playedFrames, (long)owner._position);
            Volatile.Write(ref owner._buffering, starved ? 1 : 0);

            if (starved)
            {
                Interlocked.Increment(ref owner._underruns);
            }

            // Room was made, so a feeder waiting for some can go on.
            if (ring.FreeFrames >= BlockFrames)
            {
                owner._wake.Set();
            }
        }
    }
}
