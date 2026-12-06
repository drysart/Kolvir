using Kolvir.Undo;

namespace Kolvir.Feature.Audio;

/// <summary>
/// One clip playing on one device, with a position, a volume, and a notification when it finishes.
/// </summary>
/// <remarks>
/// <para>
/// What <see cref="AudioClip.Start"/> returns, and the object that answers "how far into the sound
/// are we" - so a progress bar or a synchronised animation can follow it. Reach it through the clip;
/// there is no way to create one.
/// </para>
/// <para>
/// <b>A voice is two graph nodes and nothing else.</b> A source node carrying the clip's buffer and a
/// gain node for the volume, connected to the context's destination; a pause is a short fade and a
/// scheduled stop, a resume is a new source started at the remembered offset. There is no
/// per-voice platform stream any more, which is why the six behaviours that used to exist three
/// times now exist once.
/// </para>
/// <para>
/// <b>The position is computed, never accumulated.</b> A voice records the position it was started
/// from and the timestamp it was started at, and <see cref="Position"/> is that anchor plus however
/// long the clock has run since - the same rule <see cref="ImageData"/> uses, for the same reason: a
/// counter advanced by a callback is wrong the moment a callback is late, and wrong again when the
/// clock is a test's. It also means <see cref="Position"/> is right for a looping voice, where the
/// position wraps inside the clip.
/// </para>
/// <para>
/// <b>Nothing calls the application on the audio thread.</b> The source node reports the end of a
/// clip from the render thread; the handlers <see cref="AddFinishedHandler"/> adds are called through
/// <see cref="Application.BeginInvoke"/>, so a handler may touch controls. Before an application
/// exists - in a test, or before the loop starts - handlers run inline on the thread that noticed.
/// </para>
/// <para>
/// A voice belongs to the device it was started on. If that device disappears the voice stops and
/// reports <see cref="IsLost"/>; it does not migrate to the new default, because the device is part
/// of what the voice is.
/// </para>
/// </remarks>
public sealed class Voice : IDisposable
{
    /// <summary>How long the fade at each end of a pause lasts.</summary>
    /// <remarks>
    /// A source stopped at a quantum boundary is a step discontinuity, and a step in a running sound
    /// is a click - so the pause is a five-millisecond ramp and a stop scheduled at the instant the
    /// ramp arrives. Five milliseconds is short enough not to be heard as a fade and long enough that
    /// the step is not.
    /// </remarks>
    private static readonly double FadeSeconds = 0.005;

    private readonly object _gate = new();
    private readonly AudioClip _clip;
    private readonly AudioDeviceInfo _device;
    private readonly AudioContext _context;
    private readonly GainNode _gain;
    private readonly bool _loops;

    private AudioBufferSourceNode? _source;
    private StreamSourceNode? _stream;
    private Action<Voice>? _finished;
    private long _anchorTimestamp;
    private TimeSpan _anchorPosition;
    private float _volume;
    private string? _failure;
    private State _state;
    private bool _detached;
    private bool _disposed;

    /// <summary>
    /// Creates the voice and starts it, which is why a voice is never observed in a stopped state: it
    /// begins playing when the application asks for it and not a moment later.
    /// </summary>
    internal Voice(
        AudioClip clip,
        AudioDeviceInfo device,
        AudioContext context,
        AudioBufferSourceNode source,
        GainNode gain,
        bool loop,
        float volume)
    {
        _clip = clip;
        _device = device;
        _context = context;
        _source = source;
        _gain = gain;
        _loops = loop;
        _volume = Clamp(volume);
        _anchorTimestamp = UndoClock.Current.GetTimestamp();
        _state = State.Playing;

        source.Ended += OnSourceEnded;
        context.SinkLost += OnSinkLost;
    }

    /// <summary>Creates a voice over a streaming source, which is the same voice with other samples.</summary>
    internal Voice(
        AudioClip clip,
        AudioDeviceInfo device,
        AudioContext context,
        StreamSourceNode source,
        GainNode gain,
        bool loop,
        float volume)
    {
        _clip = clip;
        _device = device;
        _context = context;
        _stream = source;
        _gain = gain;
        _loops = loop;
        _volume = Clamp(volume);
        _anchorTimestamp = UndoClock.Current.GetTimestamp();
        _state = State.Playing;

        source.Ended += OnSourceEnded;
        context.SinkLost += OnSinkLost;
    }

    /// <summary>Whether the voice repeats until it is stopped.</summary>
    public bool Loops => _loops;

    /// <summary>The clip this voice plays.</summary>
    public AudioClip Clip => _clip;

    /// <summary>The device this voice was started on.</summary>
    public AudioDeviceInfo Device => _device;

    /// <summary>How long one pass of the clip lasts, or null when the clip does not know.</summary>
    public TimeSpan? Duration => _clip.Duration;

    /// <summary>
    /// Whether this voice can be seeked, which is a fact about its clip rather than about the UI.
    /// </summary>
    /// <remarks>
    /// A UI asks before it enables a scrubber, which is the only way the refusal
    /// <see cref="Seek"/> makes when it cannot move is not a surprise. A decoded clip can always be
    /// seeked; a streamed one only if its stream can go back.
    /// </remarks>
    public bool CanSeek => _clip.CanSeek;

    /// <summary>
    /// Whether the sound is currently waiting for the decoder to catch up: a streamed clip whose ring
    /// ran dry played silence in the last block.
    /// </summary>
    /// <remarks>
    /// Polled rather than notified, and that is deliberate: at 344 quanta a second an event per
    /// underrun would flood <see cref="Application.BeginInvoke"/>, and the thing that wants to know is
    /// a spinner that is already redrawing. Always false for a decoded clip, which cannot run dry.
    /// </remarks>
    public bool IsBuffering => _stream?.IsBuffering ?? false;

    /// <summary>
    /// How many blocks this voice has played as silence because its decoder had not caught up.
    /// </summary>
    /// <remarks>
    /// A count rather than a rate, so a player can show that the connection is struggling without
    /// keeping its own history. Always zero for a decoded clip.
    /// </remarks>
    public long Underruns => _stream?.Underruns ?? 0;

    /// <summary>
    /// Why the voice stopped, or null while it is still playing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read it in a finished handler, where the notification means the end happened but not why it
    /// did. <see cref="PlaybackEndReason.Stopped"/> is reported for a voice the application stopped,
    /// while <see cref="AddFinishedHandler"/> stays what it was: one notification, on the UI thread,
    /// for the reasons the caller did not ask for.
    /// </para>
    /// <para>
    /// A voice whose device disappeared is <see cref="IsLost"/> and has no end reason, because it did
    /// not finish - the sound was cut off.
    /// </para>
    /// </remarks>
    public PlaybackEndReason? EndReason
    {
        get
        {
            lock (_gate)
            {
                return _state switch
                {
                    // A streamed clip that reaches the end of its input has not completed a known
                    // length; it has run out, which is a different fact and a different word.
                    State.Finished => _clip.IsStreamed
                        ? PlaybackEndReason.StreamEnded
                        : PlaybackEndReason.Completed,
                    State.Stopped or State.Disposed => PlaybackEndReason.Stopped,
                    State.Faulted => PlaybackEndReason.Faulted,
                    _ => null,
                };
            }
        }
    }

    /// <summary>
    /// The decoder's message when <see cref="EndReason"/> is
    /// <see cref="PlaybackEndReason.Faulted"/>, and null otherwise.
    /// </summary>
    /// <remarks>
    /// A decode failure mid-playback is not the same thing as the end of the input, so it says what
    /// went wrong rather than reporting a track that finished early. Nothing in this version can
    /// fault: a file that cannot be read fails at load time instead.
    /// </remarks>
    public string? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure;
            }
        }
    }

    /// <summary>
    /// Moves the voice to <paramref name="position"/>, and keeps playing from there.
    /// </summary>
    /// <param name="position">
    /// Where to go, clamped to the clip: zero and no further when the duration is unknown.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>It is a no-op when the clip cannot seek</b>, rather than an exception, because the
    /// alternative is that a slider event throws on a stream that cannot go back. <see cref="CanSeek"/>
    /// is the question a UI asks first.
    /// </para>
    /// <para>
    /// A playing voice seeks by fading out, restarting its source at the offset and fading back in -
    /// exactly the machinery <see cref="Resume"/> uses, so a seek and a resume cannot disagree about
    /// what "continue from here" means. A paused voice just moves: <see cref="Resume"/> then plays
    /// from the new place. A voice that has already ended has nothing to move.
    /// </para>
    /// <para>
    /// A streamed voice asks its decoder instead, which is a command to the feeder rather than a cross
    /// thread call: the sound pauses, the decoder seeks and the ring refills, and playback continues
    /// from the new position. A short gap is the price, and <see cref="IsBuffering"/> is how a UI knows
    /// it is happening.
    /// </para>
    /// </remarks>
    public void Seek(TimeSpan position)
    {
        if (!_clip.CanSeek)
        {
            return;
        }

        if (_stream is { } stream)
        {
            lock (_gate)
            {
                if (_state is not (State.Playing or State.Paused))
                {
                    return;
                }

                _anchorPosition = ClampPosition(position);
                _anchorTimestamp = UndoClock.Current.GetTimestamp();
            }

            stream.Seek(ClampPosition(position));
            return;
        }

        lock (_gate)
        {
            if (_state == State.Paused)
            {
                _anchorPosition = ClampPosition(position);
                return;
            }

            if (_state != State.Playing)
            {
                return;
            }
        }

        RestartAt(position);
    }

    /// <summary>
    /// How far into the clip the voice is, which for a looping voice wraps back to the start.
    /// </summary>
    /// <remarks>
    /// Frozen while the voice is paused, and the full duration once it has finished, so a progress
    /// bar ends where it should rather than at whatever the clock said afterwards.
    /// </remarks>
    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                return PositionLocked();
            }
        }
    }

    /// <summary>
    /// The volume of this voice, between 0 and 1. Values outside that range are clamped.
    /// </summary>
    /// <remarks>
    /// A step rather than a ramp, heard at the next quantum: the gain node's value is assigned, and
    /// an assignment is immediate. A caller who wants a fade has the graph's own
    /// <see cref="AudioParam.LinearRampToValueAtTime"/>, which is the whole reason the parameter
    /// exists.
    /// </remarks>
    public float Volume
    {
        get => _volume;
        set
        {
            var volume = Clamp(value);

            lock (_gate)
            {
                if (_volume == volume)
                {
                    return;
                }

                _volume = volume;
            }

            _gain.Gain.CancelScheduledValues(_context.CurrentTime);
            _gain.Gain.Value = volume;
        }
    }

    /// <summary>Whether the voice is paused, in which case its position is frozen.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _state == State.Paused;
            }
        }
    }

    /// <summary>Whether the clip played to its end, as opposed to being stopped or lost.</summary>
    public bool IsFinished
    {
        get
        {
            lock (_gate)
            {
                return _state == State.Finished;
            }
        }
    }

    /// <summary>
    /// Whether the device the voice was playing on disappeared, which is why it stopped.
    /// </summary>
    /// <remarks>
    /// A lost voice does not follow the new default device: the sound the user was hearing has
    /// already been interrupted, and restarting it somewhere else would be worse than stopping.
    /// </remarks>
    public bool IsLost
    {
        get
        {
            lock (_gate)
            {
                return _state == State.Lost;
            }
        }
    }

    /// <summary>
    /// Adds a handler that runs when the clip finishes, on the UI thread.
    /// </summary>
    /// <param name="handler">The handler, which is given the voice.</param>
    /// <returns>A token that removes the handler.</returns>
    /// <remarks>
    /// Runs once, for a clip that reached its end or was lost - not for a voice the application
    /// stopped, which the application already knows about. This is how a sequence of sounds is
    /// chained, and how a looping voice that was stopped is told apart from one whose device went
    /// away.
    /// </remarks>
    public IDisposable AddFinishedHandler(Action<Voice> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _finished += handler;
        return new HandlerToken<Action<Voice>>(RemoveFinishedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddFinishedHandler"/> added.</summary>
    /// <param name="handler">The handler to remove.</param>
    public void RemoveFinishedHandler(Action<Voice> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _finished -= handler;
    }

    /// <summary>Stops the sound without ending the voice: <see cref="Resume"/> continues from here.</summary>
    /// <remarks>
    /// The pause is a five-millisecond fade and a stop scheduled at the instant the fade arrives,
    /// which is why the two are scheduled as one pair: an immediate stop truncates the ramp and
    /// produces the very click the ramp exists to prevent. On a context that is not rendering the
    /// fade would never happen, so there it stops at once - there is no sound to click.
    /// </remarks>
    public void Pause()
    {
        AudioBufferSourceNode? source;
        StreamSourceNode? stream;
        double now;

        lock (_gate)
        {
            if (_state != State.Playing)
            {
                return;
            }

            _anchorPosition = PositionLocked();
            _anchorTimestamp = UndoClock.Current.GetTimestamp();
            _state = State.Paused;
            source = _source;
            stream = _stream;
            now = _context.CurrentTime;
        }

        if (stream is not null)
        {
            // A park consumes nothing and plays silence, so the position stops where it was and a
            // stream that cannot seek resumes without one - which is what makes pausing a live stream
            // possible at all.
            stream.Pause();
            return;
        }

        if (source is null)
        {
            return;
        }

        if (_context.State == AudioContextState.Running)
        {
            double fadeEnd = now + FadeSeconds;

            _gain.Gain.LinearRampToValueAtTime(0f, fadeEnd);
            source.Stop(fadeEnd);
            return;
        }

        _gain.Gain.SetValueAtTime(0f, now);
        source.Stop();
    }

    /// <summary>Continues a paused voice from where <see cref="Pause"/> stopped it.</summary>
    public void Resume()
    {
        TimeSpan offset;

        lock (_gate)
        {
            if (_state != State.Paused)
            {
                return;
            }

            offset = _anchorPosition;
        }

        if (_stream is { } stream)
        {
            // A stop is not an end, so a streamed voice continues on the same decoder - no seek, no
            // lost audio, and it works on a stream that cannot seek.
            lock (_gate)
            {
                _state = State.Playing;
                _anchorTimestamp = UndoClock.Current.GetTimestamp();
            }

            stream.Resume();
            return;
        }

        RestartAt(offset);
    }

    /// <summary>
    /// Restarts the sound at <paramref name="offset"/> behind a fade-in: the one implementation behind
    /// <see cref="Resume"/> and <see cref="Seek"/>, so the two cannot disagree about what continuing
    /// from a position means.
    /// </summary>
    private void RestartAt(TimeSpan offset)
    {
        AudioBufferSourceNode? previous;
        AudioBufferSourceNode source;
        TimeSpan target;
        double now;

        lock (_gate)
        {
            if (_state is not (State.Playing or State.Paused))
            {
                return;
            }

            now = _context.CurrentTime;
            target = ClampPosition(offset);
            _anchorPosition = target;
            _anchorTimestamp = UndoClock.Current.GetTimestamp();
            _state = State.Playing;
            previous = _source;

            source = new AudioBufferSourceNode(_context, _clip.Buffer!) { Loop = _loops };
            _source = source;
        }

        source.Ended += OnSourceEnded;
        source.Connect(_gain);

        // The old source scheduled a ramp that may end after this instant, and it is no longer
        // wanted: cancelling from now drops it, and the value it left behind is at most a few
        // milliseconds of gain, well below a step anyone hears.
        _gain.Gain.CancelScheduledValues(now);

        // The sound was at or near zero; it ramps back, so playback continues from where it was
        // asked to rather than arriving as a step.
        _gain.Gain.SetValueAtTime(0f, now);
        _gain.Gain.LinearRampToValueAtTime(_volume, now + FadeSeconds);

        source.Start(now, target.TotalSeconds);

        // The old source is silent by now - its stop was scheduled at the end of the fade - and it
        // is this voice's, so it goes now rather than at the next pause.
        previous?.Dispose();

        _ = _context.ResumeAsync();
    }

    /// <summary>Stops the voice for good, which is what disposing it does too.</summary>
    public void Stop()
    {
        AudioBufferSourceNode? source;
        StreamSourceNode? stream;
        bool autoDispose;

        lock (_gate)
        {
            if (_state is State.Stopped or State.Finished or State.Lost or State.Disposed)
            {
                return;
            }

            _anchorPosition = PositionLocked();
            _state = State.Stopped;
            source = _source;
            stream = _stream;
            _source = null;
            _stream = null;
            autoDispose = _detached;
        }

        if (stream is not null)
        {
            stream.Ended -= OnSourceEnded;
            stream.Stop();
            stream.Dispose();

            // The clip learns the voice is gone, so a second Start is allowed - and rewinds a stream
            // that can, which is what makes stopping and starting a track behave.
            _clip.EndStream(stream);
        }

        if (source is not null)
        {
            source.Ended -= OnSourceEnded;
            source.Stop();
            source.Dispose();
        }

        _gain.Gain.CancelScheduledValues(_context.CurrentTime);
        _gain.Gain.Value = 0f;

        if (autoDispose)
        {
            Dispose();
        }
    }

    /// <summary>Stops the voice and releases the nodes it holds.</summary>
    public void Dispose()
    {
        AudioBufferSourceNode? source;
        StreamSourceNode? stream;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _state = State.Disposed;
            source = _source;
            stream = _stream;
            _source = null;
            _stream = null;
        }

        _context.SinkLost -= OnSinkLost;

        if (stream is not null)
        {
            stream.Ended -= OnSourceEnded;
            stream.Stop();
            stream.Dispose();
            _clip.EndStream(stream);
        }

        if (source is not null)
        {
            source.Ended -= OnSourceEnded;
            source.Stop();
            source.Dispose();
        }

        _gain.Dispose();
    }

    /// <summary>Marks the voice as owned by nobody: it releases itself when it finishes.</summary>
    internal void Detach() => _detached = true;

    /// <summary>
    /// Ends the voice because its decoder failed mid-playback, which is a finished notification with
    /// a reason rather than a silent stop.
    /// </summary>
    /// <param name="message">What the decoder said, which <see cref="Failure"/> reports.</param>
    internal void Fault(string message)
    {
        Action<Voice>? handler;
        bool autoDispose;

        lock (_gate)
        {
            if (_state is not (State.Playing or State.Paused))
            {
                return;
            }

            _anchorPosition = PositionLocked();
            _state = State.Faulted;
            _failure = message;
            handler = _finished;
            autoDispose = _detached;
        }

        Deliver(handler, autoDispose);
    }

        /// <summary>Delivers the end of the clip to the application, on the UI thread.</summary>
    private void End(bool lost)
    {
        Action<Voice>? handler;
        bool autoDispose;

        lock (_gate)
        {
            if (_state is not (State.Playing or State.Paused))
            {
                return;
            }

            _anchorPosition = PositionLocked();

            // A pass that reached the end of its input has spent the stream, whether the source knows
            // it yet or not: the node that stopped exactly on the last frame never made the read that
            // discovers the end, and a second Start on it would otherwise play silence for ever.
            _stream?.MarkInputEnded();

            _state = lost ? State.Lost : State.Finished;
            handler = _finished;
            autoDispose = _detached;
        }

        Deliver(handler, autoDispose);
    }

    /// <summary>Runs the finished handlers on the UI thread, and releases a detached voice.</summary>
    private void Deliver(Action<Voice>? handler, bool autoDispose)
    {
        var application = Application.Current;

        if (handler is not null)
        {
            if (application is null)
            {
                handler(this);
            }
            else
            {
                application.BeginInvoke(() => handler(this));
            }
        }

        if (autoDispose)
        {
            Dispose();
        }
    }

    /// <summary>The source reports the end, from the render thread.</summary>
    private void OnSourceEnded()
    {
        if (_stream is { } stream)
        {
            // A decoder that failed reports an end as well, and the reason has to survive: a track
            // that stopped because the network broke is not a track that finished.
            string? failure = stream.Failure;

            _clip.EndStream(stream);

            if (failure is not null)
            {
                Fault(failure);
                return;
            }

            End(lost: false);
            return;
        }

        End(lost: false);
    }

    /// <summary>The context reports that its stream failed, from the render thread.</summary>
    private void OnSinkLost() => End(lost: true);

    /// <summary>
    /// The position, for callers that already hold the gate: the anchor plus the clock, wrapped or
    /// clamped to the clip.
    /// </summary>
    private TimeSpan PositionLocked()
    {
        if (_state is State.Paused or State.Stopped or State.Disposed or State.Lost or State.Faulted)
        {
            return ClampPosition(_anchorPosition);
        }

        if (_state == State.Finished)
        {
            return _clip.Duration ?? _anchorPosition;
        }

        if (_stream is { } stream)
        {
            // A streamed voice reports frames it actually handed to the graph, not a clock estimate:
            // when an underrun stalls the feeder the clock keeps running past the audio, and a
            // progress bar driven by it would keep moving while nothing was heard.
            return ClampPosition(stream.Position);
        }

        var advance = UndoClock.Current.GetElapsedTime(_anchorTimestamp);

        return ClampPosition(_anchorPosition + advance);
    }

    /// <summary>
    /// Keeps a position inside the clip: the end for a voice that plays once, and a wrap for one that
    /// loops, which is where the loop is heard. A clip that does not know its length has no end to be
    /// kept inside, so only the lower bound applies to it.
    /// </summary>
    private TimeSpan ClampPosition(TimeSpan position)
    {
        if (position <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (_clip.Duration is not { } duration || duration <= TimeSpan.Zero)
        {
            return position;
        }

        if (position < duration)
        {
            return position;
        }

        return _loops ? TimeSpan.FromTicks(position.Ticks % duration.Ticks) : duration;
    }

    private static float Clamp(float volume) => float.IsNaN(volume) ? 0f : Math.Clamp(volume, 0f, 1f);

    /// <summary>Where a voice is in its life, which is more states than the public surface exposes.</summary>
    private enum State
    {
        Playing,
        Paused,
        Finished,
        Stopped,
        Lost,
        Faulted,
        Disposed,
    }
}