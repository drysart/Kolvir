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
/// <b>A voice is a stream source and a gain node.</b> The source decodes the clip as it plays and the
/// gain node carries the volume, connected to the context's destination; a pause parks the source, a
/// resume unparks it, and a seek moves the decoder and refills. There is no second path for a
/// pre-decoded buffer, because every clip streams.
/// </para>
/// <para>
/// <b>The position is what the source handed the graph, never a clock.</b> When an underrun stalls the
/// feeder the clock keeps running past the audio, so a position driven by it would keep moving while
/// nothing was heard. A paused voice is frozen at the position it parked at.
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
    private readonly object _gate = new();
    private readonly AudioClip _clip;
    private readonly AudioDeviceInfo _device;
    private readonly AudioContext _context;
    private readonly GainNode _gain;
    private readonly StreamSourceNode _stream;

    private Action<Voice>? _finished;
    private TimeSpan _anchorPosition;
    private float _volume;
    private string? _failure;
    private State _state;
    private bool _detached;
    private bool _disposed;

    // Read outside the gate by the position clamp, and written under it, so it is volatile.
    private volatile bool _loops;

    /// <summary>
    /// Creates the voice and starts it, which is why a voice is never observed in a stopped state: it
    /// begins playing when the application asks for it and not a moment later.
    /// </summary>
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
        _state = State.Playing;

        source.Ended += OnSourceEnded;
        context.SinkLost += OnSinkLost;
    }

    /// <summary>
    /// Whether the voice repeats until it is stopped. It can be changed while the voice plays.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It is live, not fixed when the voice starts.</b> Turning it off lets the pass in progress
    /// end at the end of the stream, which is an ordinary finish and not a failure. Turning it on
    /// wraps the current pass: gaplessly when the feeder has not yet read the whole pass, and out of
    /// the audio already buffered otherwise - see <see cref="IsBuffering"/> for whether that gap
    /// actually happened (<see cref="Underruns"/> counts it).
    /// </para>
    /// <para>
    /// <b>A voice that has already ended cannot be brought back.</b> Setting this on a finished,
    /// stopped or lost voice is a no-op rather than a restart: the sound it would have played has
    /// already been handed to the device, and a resurrected voice would be a second start wearing the
    /// first one's name. Start a new voice instead.
    /// </para>
    /// <para>
    /// <b>A stream that cannot seek cannot loop</b>, so setting this to true there throws
    /// <see cref="NotSupportedException"/> - the same refusal <c>Start(loop: true)</c> makes, so the
    /// two routes behave alike. Ask <see cref="CanSeek"/> first, which is what a checkbox that offers
    /// looping should bind its enabled state to.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// Set to true when <see cref="CanSeek"/> is false.
    /// </exception>
    public bool Loops
    {
        get
        {
            lock (_gate)
            {
                return _loops;
            }
        }

        set
        {
            lock (_gate)
            {
                if (_state is not (State.Playing or State.Paused) || _loops == value)
                {
                    return;
                }

                // The source holds the flag itself, so it refuses a stream that cannot seek before
                // anything here changes: a throw leaves the voice exactly as it was.
                _stream.Loops = value;
                _loops = value;
            }
        }
    }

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
    /// <see cref="Seek"/> makes when it cannot move is not a surprise. A clip can be seeked only if
    /// its stream can go back.
    /// </remarks>
    public bool CanSeek => _clip.CanSeek;

    /// <summary>
    /// Whether the sound is currently waiting for the decoder to catch up: a streamed clip whose ring
    /// ran dry played silence in the last block.
    /// </summary>
    /// <remarks>
    /// Polled rather than notified, and that is deliberate: at 344 quanta a second an event per
    /// underrun would flood <see cref="Application.BeginInvoke"/>, and the thing that wants to know is
    /// a spinner that is already redrawing.
    /// </remarks>
    public bool IsBuffering => _stream.IsBuffering;

    /// <summary>
    /// How many blocks this voice has played as silence because its decoder had not caught up.
    /// </summary>
    /// <remarks>
    /// A count rather than a rate, so a player can show that the connection is struggling without
    /// keeping its own history.
    /// </remarks>
    public long Underruns => _stream.Underruns;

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
                    // A clip that reaches the end of its input has run out of stream, which is the one
                    // way a clip ends now that every clip streams.
                    State.Finished => PlaybackEndReason.StreamEnded,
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
    /// went wrong rather than reporting a track that finished early. A bad container fails at the
    /// open; a stream that is corrupt further in fails here.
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
    /// A seek is a command to the feeder rather than a cross-thread call: the sound pauses, the
    /// decoder moves and the ring refills, and playback continues from the new position. A short gap
    /// is the price, and <see cref="IsBuffering"/> is how a UI knows it is happening.
    /// </para>
    /// </remarks>
    public void Seek(TimeSpan position)
    {
        if (!_clip.CanSeek)
        {
            return;
        }

        lock (_gate)
        {
            if (_state is not (State.Playing or State.Paused))
            {
                return;
            }

            _anchorPosition = ClampPosition(position);
        }

        _stream.Seek(ClampPosition(position));
    }

    /// <summary>
    /// How far into the clip the voice is.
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
    /// A park consumes nothing and plays silence, so the position stops where it was and a stream that
    /// cannot seek resumes without one - which is what makes pausing a live stream possible at all.
    /// </remarks>
    public void Pause()
    {
        lock (_gate)
        {
            if (_state != State.Playing)
            {
                return;
            }

            _anchorPosition = PositionLocked();
            _state = State.Paused;
        }

        _stream.Pause();
    }

    /// <summary>Continues a paused voice from where <see cref="Pause"/> stopped it.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_state != State.Paused)
            {
                return;
            }

            _state = State.Playing;
        }

        // A stop is not an end, so a streamed voice continues on the same decoder - no seek, no lost
        // audio, and it works on a stream that cannot seek.
        _stream.Resume();
    }

    /// <summary>Stops the voice for good, which is what disposing it does too.</summary>
    public void Stop()
    {
        bool autoDispose;

        lock (_gate)
        {
            if (_state is State.Stopped or State.Finished or State.Lost or State.Disposed)
            {
                return;
            }

            _anchorPosition = PositionLocked();
            _state = State.Stopped;
            autoDispose = _detached;
        }

        ReleaseSource();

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
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _state = State.Disposed;
        }

        _context.SinkLost -= OnSinkLost;
        ReleaseSource();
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

    /// <summary>Releases the source and tells the clip the voice is gone.</summary>
    private void ReleaseSource()
    {
        _stream.Ended -= OnSourceEnded;
        _stream.Stop();
        _stream.Dispose();

        // The clip learns the voice is gone, so a second Start is allowed - and rewinds a stream that
        // can, which is what makes stopping and starting a track behave.
        _clip.EndStream(_stream);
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
            _stream.MarkInputEnded();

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
        // A decoder that failed reports an end as well, and the reason has to survive: a track that
        // stopped because the stream broke is not a track that finished.
        string? failure = _stream.Failure;

        _clip.EndStream(_stream);

        if (failure is not null)
        {
            Fault(failure);
            return;
        }

        End(lost: false);
    }

    /// <summary>The context reports that its stream failed, from the render thread.</summary>
    private void OnSinkLost() => End(lost: true);

    /// <summary>
    /// The position, for callers that already hold the gate: what the source handed the graph, or the
    /// anchor once the voice is no longer consuming.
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

        return ClampPosition(_stream.Position);
    }

    /// <summary>
    /// Keeps a position inside the clip: the end for a voice that plays once. A clip that does not
    /// know its length has no end to be kept inside, so only the lower bound applies to it.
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

        // A looping voice wraps at the end of a pass; one that plays once stops at it.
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
