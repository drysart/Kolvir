namespace Kolvir.Feature.Audio;

/// <summary>
/// Plays an <see cref="IAudioStreamDecoder"/>: a sound that is decoded as it is heard rather than
/// held in memory.
/// </summary>
/// <remarks>
/// <para>
/// <b>The source every clip uses.</b> A stream is a decoder on one thread writing into a bounded ring
/// that this node drains on the render thread. Everything above the source is identical - the same
/// gain, the same destination, the same <see cref="Voice"/> - so a click and a track take the same
/// path. <see cref="AudioBufferSourceNode"/> remains for synthetic buffers and the zero-input worklet
/// path, which are graph primitives rather than clips.
/// </para>
/// <para>
/// <b>A loop wraps a pass ahead of its end, and it is a live switch.</b> When the voice loops and the
/// decoder declares a length, the feeder seeks back to the start a reserve before the tail is
/// reached, so the frames already decoded cover the seek and refill. The junction is a continuous
/// FIFO read: no frame is dropped and none repeats. <see cref="Loops"/> is read before every pass
/// rather than captured when the node starts, so a loop turned on mid-play wraps the pass in
/// progress - including one whose input has already ended, from the tail still in the ring - and one
/// turned off lets that pass end. A decoder that declares no length can only wrap when it reports its
/// end, which is the case that can underrun.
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
public sealed class StreamSourceNode : IAudioNode, IAudioNodeInternal, IEndedNotifier, IStreamWaker
{
    /// <summary>How many frames the feeder decodes at a time.</summary>
    internal const int BlockFrames = 1024;

    /// <summary>
    /// How much audio a looped stream keeps ahead of playback: the time a wrap's seek and refill has
    /// to finish in.
    /// </summary>
    /// <remarks>
    /// It is internal and constant on purpose - a public knob would be a value an application could
    /// set to zero and then hear a gap. Half a second is what a 44.1 or 48 kHz stream can keep
    /// buffered, because its ring is 32 768 frames there; a low rate falls back to the ring's own
    /// depth less one block, which is 3 072 frames - 384 ms - at 8 kHz. It is sized against the
    /// slowest format's seek: an MP3 rebuilds a frame in about 2 ms, and WAV, raw PCM and FLAC
    /// reposition by index or arithmetic in far less. A format that declares no length cannot wrap
    /// ahead of its end and may underrun there; that is the one case this does not cover.
    /// </remarks>
    internal const double LoopReserveSeconds = 0.5;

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
    private readonly long _loopFrames;
    private readonly long _loopReserve;

    // Written on the thread that owns the voice and read by the feeder and by Position, so it is
    // volatile rather than locked: a flag that changes the next decision needs no more than that.
    private volatile bool _loop;

    private long _decodedThisPass;
    private long _wraps;
    private int _wrappedEmpty;
    private int _retired;

    private readonly ManualResetEventSlim _wake = new(false);
    private long _wakeGeneration;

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
    /// <param name="loop">
    /// True to wrap at the end of the input instead of ending. A decoder that cannot seek cannot
    /// wrap, so the caller asks <see cref="CanSeek"/> first. A node started without it can be given
    /// one later through <see cref="Loops"/>.
    /// </param>
    internal StreamSourceNode(AudioContext context, IAudioStreamDecoder decoder, bool thread, bool loop = false)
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

        // A wrap is only possible when the decoder can go back. The reserve is what the ring can hold
        // once the feeder has stopped for want of room: the frames already decoded cover the seek and
        // the refill that follow it, so the junction is continuous rather than silent.
        _loop = loop && decoder.CanSeek;

        // A declared length is a fact about the decoder, not about how this node was started: the
        // frames one pass holds are recorded whenever there is a length to record, so a loop turned
        // on later still knows where its pass ends.
        _loopFrames = decoder.Duration is { } duration && duration > TimeSpan.Zero
            ? (long)Math.Round(duration.TotalSeconds * _sourceRate)
            : 0;
        _loopReserve = Math.Clamp(
            (long)Math.Round(LoopReserveSeconds * _sourceRate),
            BlockFrames,
            Math.Max(BlockFrames, _ring.CapacityFrames - BlockFrames));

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
            fixedOutputChannels: [Math.Max(1, _channels)],
            // The ring is the crate's when the crate renders, and its depth is the crate's own sizing
            // for this rate - which is the same half second, rounded up to a power of two.
            native: new StreamNodeSpec(
                Math.Max(1, _channels),
                _sourceRate,
                _loopFrames,
                _loop)
            {
                Kind = KolvirAudioAbi.NodeStreamSource,
            });

        _core.EndedNotifier = this;

        // Only a native graph needs telling: the managed processor runs inside the node and signals the
        // feeder itself, at the point where it has consumed a quantum.
        if (_core.NativeIndex >= 0)
        {
            _core.StreamWaker = this;
        }
    }

    /// <summary>Whether this source's feeder is waiting rather than looking for work.</summary>
    /// <remarks>
    /// The feeder blocks when the ring has no room, so this is the difference between a feeder that is
    /// parked and one that is spinning - a distinction no sample comparison can make, and the one that
    /// decides whether a streamed sound costs a core or nothing.
    /// </remarks>
    internal bool FeederIsWaiting =>
        _feeder is { } feeder && (feeder.ThreadState & ThreadState.WaitSleepJoin) != 0;

    /// <summary>Tells the feeder there is room to read into, if there is.</summary>
    /// <remarks>
    /// Called by the renderer after the quantum, because a native graph renders a slot rather than a
    /// processor and has no other way to reach this thread. Asking first is what keeps a full ring from
    /// waking the decoder only to find nothing to do.
    /// </remarks>
    void IStreamWaker.WakeIfRoom()
    {
        if (FreeFrames >= BlockFrames)
        {
            Wake();
        }
    }

    /// <summary>Wakes the feeder, counting the wake so one that arrives while it is deciding is kept.</summary>
    /// <remarks>
    /// The count moves before the event is set, so a feeder that snapshotted it before this wake cannot
    /// then take it for the wake it has already had. The event alone cannot say that: it is a level, and
    /// a reset destroys a wake nobody has looked at yet.
    /// </remarks>
    private void Wake()
    {
        Interlocked.Increment(ref _wakeGeneration);
        _wake.Set();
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
    /// <para>
    /// It also retires the node, because the voice that reported the end can no longer be given a
    /// loop: a feeder that was waiting to be revived by one stops instead of waiting for ever.
    /// </para>
    /// </remarks>
    internal void MarkInputEnded()
    {
        Volatile.Write(ref _inputEnded, 1);
        Volatile.Write(ref _retired, 1);
        Native?.MarkInputEnded(_core);
        Wake();
    }

    /// <summary>
    /// What a native graph offers this source, or null when the managed walk renders it.
    /// </summary>
    /// <remarks>
    /// A stream is the only node whose state lives on both sides of the thread boundary, so it is the
    /// only node whose feeder has a native form: the ring and the flags belong to the crate there, and
    /// the feeder drives them instead of its own. Everything else about the feeder - the decoder, the
    /// read-ahead, the wrap-ahead - is the same code on both paths, which is what keeps the two from
    /// drifting.
    /// </remarks>
    private INativeStreamSink? Native => _core.NativeIndex >= 0 ? _core.StreamSink : null;

    /// <summary>How many frames the ring would take right now.</summary>
    private long FreeFrames => Native is { } native ? native.FreeFrames(_core) : _ring.FreeFrames;

    /// <summary>Appends interleaved frames, as many as fit, and answers with how many that was.</summary>
    private int Write(float[] samples, int count) =>
        Native is { } native ? native.Write(_core, samples, count / _channels) : _ring.Write(samples.AsSpan(0, count));

    /// <summary>Whether a looping pass is whole and due to wrap.</summary>
    private bool WantsWrap =>
        Native is { } native
            ? native.WantsWrap(_core)
            : _loop && _loopFrames > 0 && _decodedThisPass >= _loopFrames;

    /// <summary>How many frames the walk has played, in the source's own timeline.</summary>
    private long PlayedFrames =>
        Native is { } native ? native.FramesPlayed(_core) : Interlocked.Read(ref _playedFrames);

    /// <inheritdoc />
    AudioNodeCore IAudioNodeInternal.Core => _core;

    /// <summary>The rate and channel count of the source.</summary>
    public AudioFormat Format => _decoder.Format;

    /// <summary>How many source frames have been handed to the graph.</summary>
    public long FramesPlayed => PlayedFrames;

    /// <summary>
    /// Whether this source wraps at the end of its input rather than ending, which may be changed
    /// while it plays.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The feeder reads this before every pass, so the flag is live: turning it off lets the pass end
    /// at the end of the stream, and turning it on wraps the one in progress. Turning it on once the
    /// feeder has already stopped at the end of a non-looping pass still works, because the frames of
    /// that pass are in the ring: the tail plays out, the stream is re-seeked to zero and the next
    /// pass is appended behind it.
    /// </para>
    /// <para>
    /// A stream that cannot seek cannot wrap, so setting it there throws rather than being accepted
    /// and ignored - the same refusal <c>Start(loop: true)</c> makes, so the two routes agree.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">Set when the decoder cannot seek.</exception>
    internal bool Loops
    {
        get => _loop;

        set
        {
            if (value && !_decoder.CanSeek)
            {
                throw new NotSupportedException(
                    "This clip cannot loop: looping seeks back to the start, and its stream cannot seek.");
            }

            if (_loop == value)
            {
                return;
            }

            _loop = value;

            Context.Renderer.SetLoop(_core, value);

            if (value)
            {
                // A pass that ran to its end left the node believing the stream was spent. Clearing
                // that is what lets the feeder wrap instead of waiting for a read that never comes,
                // and it has to happen after the flag, so a feeder that wakes early sees the loop.
                Interlocked.Exchange(ref _inputEnded, 0);
                Volatile.Write(ref _wrappedEmpty, 0);
            }

            Wake();
        }
    }

    /// <summary>How many times a loop has wrapped, which a test reads to prove the junction happened.</summary>
    internal long Wraps => Native is { } native ? native.Wraps(_core) : Interlocked.Read(ref _wraps);

    /// <summary>
    /// The frames a wrap can rely on already being decoded: the ring's depth less one block.
    /// </summary>
    /// <remarks>
    /// It is internal and computed rather than configured on purpose. A public knob would be a tuning
    /// value an application could set to zero and then hear a gap; there is one behaviour, and this
    /// is the slack it has.
    /// </remarks>
    internal long LoopReserveFrames => _loopReserve;

    /// <summary>The frames one declared pass holds, or zero when the decoder declares no length.</summary>
    internal long LoopFrames => _loopFrames;

    /// <summary>How many quanta had to be filled with silence because the ring ran dry.</summary>
    public long Underruns => Native is { } native ? native.Underruns(_core) : Interlocked.Read(ref _underruns);

    /// <summary>Whether the last quantum played silence because the ring ran dry.</summary>
    public bool IsBuffering =>
        Native is { } native ? native.Buffering(_core) : Volatile.Read(ref _buffering) != 0;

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
            long played = PlayedFrames;

            // A looping source reports the position inside a pass, so a progress bar wraps with the
            // sound; the frame count underneath stays monotonic because the ring is a FIFO.
            if (_loop && _loopFrames > 0)
            {
                played %= _loopFrames;
            }

            return TimeSpan.FromSeconds((double)played / rate);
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

        double at = when <= 0 ? Context.CurrentTime : when;

        _processor.Begin(at);
        _core.StartNatively(at);
        StartFeeder();
    }

    /// <summary>Stops playback at a time, without raising <see cref="Ended"/>.</summary>
    /// <param name="when">When to stop, in context seconds; zero means as soon as possible.</param>
    public void Stop(double when = 0)
    {
        double at = when <= 0 ? Context.CurrentTime : when;

        _processor.Halt(at);
        _core.StopNatively(at);
    }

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
        Native?.SetPaused(_core, false);

        if (_threaded)
        {
            Wake();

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
    public void Pause()
    {
        Volatile.Write(ref _parked, 1);
        Native?.SetPaused(_core, true);
    }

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
        Native?.Seek(_core, frames);
        Wake();
    }

    /// <summary>How many frames the ring holds, which is the bound on how far the feeder can read ahead.</summary>
    internal int CapacityFrames => Native is { } native ? (int)native.CapacityFrames(_core) : _ring.CapacityFrames;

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

        if (Volatile.Read(ref _faulted) != 0)
        {
            return false;
        }

        // A spent pass is not a dead feeder: a loop turned on during the tail clears this and expects
        // the reading to go on, so a start at the end of the input parks here (the loop below waits
        // on the same flag) instead of stopping. The feeder leaves when the voice retires the node.
        if (Volatile.Read(ref _inputEnded) != 0)
        {
            return true;
        }

        if (FreeFrames < BlockFrames)
        {
            return true;
        }

        // A looped stream wraps the moment the whole pass has been decoded, which is while its tail
        // is still in the ring: the frames already decoded cover the seek and the refill. Wrapping
        // when the decoder reports its end instead would leave the ring empty for exactly the time
        // the decode takes, which is the gap this exists to remove.
        if (WantsWrap && !Wrap())
        {
            return false;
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
        Wake();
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
            // is what lets the render position be named by a plain frame number.
            if (Native is { } native)
            {
                native.FinishSeek(_core, target);
            }
            else
            {
                _ring.Clear(target);

                // A seek moves the pass as well: the next wrap is due a pass further on, from here.
                _decodedThisPass = target;
            }

            Volatile.Write(ref _wrappedEmpty, 0);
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
            // The declared length was absent or short, so there was nothing to wrap ahead of. A loop
            // wraps here anyway rather than ending; this is the path that can underrun, and the one
            // the documentation names.
            if (_loop && Volatile.Read(ref _wrappedEmpty) == 0)
            {
                Volatile.Write(ref _wrappedEmpty, 1);

                return Wrap();
            }

            Volatile.Write(ref _inputEnded, 1);
            Native?.MarkInputEnded(_core);
            return true;
        }

        Volatile.Write(ref _wrappedEmpty, 0);

        if (Native is null)
        {
            _decodedThisPass += read / _channels;
        }

        Write(_scratch, read);

        return true;
    }

    /// <summary>Seeks the decoder back to the start without renumbering the ring.</summary>
    /// <returns>False when the decoder could not seek, which stops the feeder.</returns>
    /// <remarks>
    /// The frames of the previous pass stay in the ring and are played out; the frames read after this
    /// are appended behind them. A FIFO makes the junction sample-for-sample continuous, so nothing is
    /// dropped or repeated, which a seek that cleared the ring could not promise.
    /// </remarks>
    private bool Wrap()
    {
        try
        {
            _decoder.Seek(TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fault(ex);
            return false;
        }

        _decodedThisPass = 0;

        if (Native is { } native)
        {
            native.Wrapped(_core);
        }
        else
        {
            Interlocked.Increment(ref _wraps);
        }

        return true;
    }

    private void Fault(Exception ex)
    {
        Volatile.Write(ref _failure, ex.Message);
        Volatile.Write(ref _faulted, 1);
        Native?.Fault(_core);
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
    /// <para>
    /// It is a dedicated thread rather than a pool work item because it block-waits - on ring room
    /// and inside <c>Stream.Read</c> - and a parked pool thread starves a pool that re-ramps in
    /// hundreds of milliseconds.
    /// </para>
    /// <para>
    /// A pass that reaches the end of its input parks here rather than returning, because a loop
    /// switched on while its tail is still playing expects a feeder when it clears the end. The
    /// thread leaves when the voice reports the end (which retires the node) or when the source is
    /// stopped, so a finished voice that nobody disposes parks one thread until it is disposed.
    /// </para>
    /// </remarks>
    private void FeedLoop()
    {
        while (Volatile.Read(ref _feeding) != 0)
        {
            // Taken before the decision, so a wake that arrives between the decision and the wait is
            // seen as new rather than being cleared by the reset below and lost with it.
            long wake = Volatile.Read(ref _wakeGeneration);

            if (!Feed(applySeek: true, readBlock: true))
            {
                // The decoder failed: there is nothing left to fill, and the render thread is the
                // one that reports it.
                return;
            }

            if (Volatile.Read(ref _retired) != 0)
            {
                // The voice has reported the end of its pass, so no loop can arrive to revive it and
                // the frames still in the ring play out without a feeder behind them.
                return;
            }

            if (Volatile.Read(ref _seekRequested) != 0
                || Volatile.Read(ref _inputEnded) != 0
                || Volatile.Read(ref _faulted) != 0
                || FreeFrames < BlockFrames)
            {
                // Nothing to do until something is consumed, so wait for that rather than spin.
                //
                // The ring asked about is the one this feeder fills, which under a native renderer is the
                // crate's and not `_ring`: asking the managed one there answers "always room", the wait is
                // never taken, and the thread spins for the life of the sound.
                //
                // A reset alone is not enough to make the wait safe: a wake that arrives after `Wait`
                // returned and before the reset is cleared by it, and if the producer then stops - which
                // is what the end of a block does - that last wake is lost and the feeder sleeps with room
                // to spare. The generation is what distinguishes a new wake from the one just taken.
                _wake.Reset();

                if (Volatile.Read(ref _feeding) != 0
                    && Volatile.Read(ref _seekRequested) == 0
                    && Volatile.Read(ref _wakeGeneration) == wake
                    && (Volatile.Read(ref _inputEnded) != 0
                        || Volatile.Read(ref _faulted) != 0
                        || FreeFrames < BlockFrames))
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
                owner.Wake();
            }
        }
    }
}
