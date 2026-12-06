using System.Runtime.InteropServices;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The Linux half: sinks through PulseAudio, and one continuous <c>pa_stream</c> per context.
/// </summary>
/// <remarks>
/// <para>
/// PulseAudio is the lowest common denominator on a Linux desktop: GNOME and KDE both run it, and
/// PipeWire's <c>pipewire-pulse</c> speaks the same protocol, which is why one implementation covers
/// both. When the library or the server is missing - a container, a bare VM, a CI runner - this half
/// says so and the engine falls back to the silent device.
/// </para>
/// <para>
/// <b>The stream is asynchronous and this thread drives the loop.</b> A sink has to answer "is there
/// room" without blocking, and <c>pa_simple_write</c> is precisely the call that answers it by
/// blocking - so playback moved to <c>pa_stream</c>, whose writable size is a question that can be
/// asked. The main loop is pumped by the calling thread between blocks, which is why the feature has
/// one audio thread rather than one per stream.
/// </para>
/// </remarks>
internal sealed class PulseAudioPlatform : IPlatformAudio
{
    private readonly object _gate = new();

    // Rooted for the life of the process: libpulse keeps this pointer for as long as an operation runs.
    private readonly PulseNative.SinkInfoCallback _sinkInfo;

    private readonly List<(string Name, string Description, int Rate)> _sinks = [];
    private string? _defaultSink;

    public PulseAudioPlatform() => _sinkInfo = OnSinkInfo;

    /// <inheritdoc/>
    public string Path => PulseNative.IsAvailable ? "PulseAudio" : "audio (libpulse is not installed)";

    /// <inheritdoc/>
    public string EmptyReason => PulseNative.IsAvailable ? "no sound server" : "libpulse is not installed";

    /// <inheritdoc/>
    public IReadOnlyList<PlatformDevice> Enumerate()
    {
        if (!PulseNative.IsAvailable)
        {
            return [];
        }

        lock (_gate)
        {
            _sinks.Clear();
            _defaultSink = null;
        }

        var mainloop = PulseNative.Context.pa_mainloop_new();

        if (mainloop == IntPtr.Zero)
        {
            return [];
        }

        var context = IntPtr.Zero;

        try
        {
            context = PulseNative.Context.pa_context_new(
                PulseNative.Context.pa_mainloop_get_api(mainloop), "kolvir-audio");

            if (context == IntPtr.Zero ||
                PulseNative.Context.pa_context_connect(context, null, 0, IntPtr.Zero) != 0)
            {
                return [];
            }

            if (!PumpUntil(mainloop, () => PulseNative.Context.pa_context_get_state(context) == PulseNative.ContextReady))
            {
                return [];
            }

            Pump(mainloop, PulseNative.Context.pa_context_get_sink_info_list(context, _sinkInfo, IntPtr.Zero));

            // The default sink is asked for by the name the server understands rather than read out of
            // pa_server_info, whose layout differs between PulseAudio and pipewire-pulse in practice.
            Pump(
                mainloop,
                PulseNative.Context.pa_context_get_sink_info_by_name(context, "@DEFAULT_SINK@", _sinkInfo, IntPtr.Zero));

            lock (_gate)
            {
                var devices = new List<PlatformDevice>(_sinks.Count);

                foreach (var sink in _sinks)
                {
                    devices.Add(new PlatformDevice(sink.Name, sink.Description, sink.Name == _defaultSink));
                }

                return devices;
            }
        }
        finally
        {
            if (context != IntPtr.Zero)
            {
                PulseNative.Context.pa_context_disconnect(context);
                PulseNative.Context.pa_context_unref(context);
            }

            PulseNative.Context.pa_mainloop_free(mainloop);
        }
    }

    /// <inheritdoc/>
    public int PreferredSampleRate(PlatformDevice device)
    {
        lock (_gate)
        {
            foreach (var sink in _sinks)
            {
                if (sink.Name == device.Id && sink.Rate >= 3_000 && sink.Rate <= 384_000)
                {
                    return sink.Rate;
                }
            }
        }

        return 44_100;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Null, and deliberately: a PulseAudio stream states the format <em>it</em> carries - which this
    /// half now does, channel map included - and the server converts that to whatever the sink is. The
    /// sink's own width is never part of opening a stream, so there is nothing here for a sink to need.
    /// </remarks>
    public ChannelLayout? Channels(PlatformDevice device) => null;

    /// <inheritdoc/>
    /// <remarks>
    /// <paramref name="layout"/> is ignored for the reason <see cref="Channels"/> gives: the stream's
    /// own map is what the server converts from.
    /// </remarks>
    public IPlatformSink OpenSink(PlatformDevice device, int sampleRate, int channels, ChannelLayout? layout) =>
        PulseNative.IsAvailable
            ? new PulseSink(device, sampleRate, channels)
            : new FailedSink("libpulse is not installed");

    /// <summary>Turns one callback into a sink, or notes the end of the list.</summary>
    private void OnSinkInfo(IntPtr context, IntPtr info, int eol, IntPtr userData)
    {
        if (eol != 0 || info == IntPtr.Zero)
        {
            return;
        }

        var sink = Marshal.PtrToStructure<PulseNative.SinkInfo>(info);
        var name = PulseNative.String(sink.name);

        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (_gate)
        {
            // The by-name query is the one that carries the default; it reports the sink under a real
            // name, so it is added once and remembered rather than added twice.
            if (_sinks.Exists(entry => entry.Name == name))
            {
                _defaultSink = name;
                return;
            }

            _sinks.Add((name, PulseNative.String(sink.description), (int)sink.spec.rate));
        }
    }

    /// <summary>Runs the main loop until <paramref name="done"/>, which is how a context reaches READY.</summary>
    private static bool PumpUntil(IntPtr mainloop, Func<bool> done)
    {
        for (int i = 0; i < 2000; i++)
        {
            if (done())
            {
                return true;
            }

            if (PulseNative.Context.pa_mainloop_iterate(mainloop, 1, out _) < 0)
            {
                return false;
            }
        }

        return done();
    }

    /// <summary>Runs the main loop until one operation finished, then releases it.</summary>
    private static void Pump(IntPtr mainloop, IntPtr operation)
    {
        if (operation == IntPtr.Zero)
        {
            return;
        }

        try
        {
            for (int i = 0;
                 i < 4000 && PulseNative.Context.pa_operation_get_state(operation) == PulseNative.OperationRunning;
                 i++)
            {
                if (PulseNative.Context.pa_mainloop_iterate(mainloop, 1, out _) < 0)
                {
                    return;
                }
            }
        }
        finally
        {
            PulseNative.Context.pa_operation_unref(operation);
        }
    }
}

/// <summary>
/// One continuous stream: a <c>pa_stream</c> carrying float blocks, with the main loop driven by
/// whoever asks it a question.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing here blocks waiting for the server.</b> <see cref="TryWrite"/> asks the stream how much
/// it will take and answers false when the answer is "not this block"; the engine's driver takes the
/// slow path only when it has to, and that path pumps the loop with a bounded timeout so a close can
/// be honoured in a few milliseconds rather than after a server that has stopped answering.
/// </para>
/// <para>
/// The window is small: this is the only half where a mistake is both easy to make and inaudible in
/// CI, because a build machine has no sound server to be wrong against.
/// </para>
/// </remarks>
internal sealed class PulseSink : IPlatformSink
{
    /// <summary>How long one pump waits for the server before the caller gets to look at its token.</summary>
    private const int PollMicroseconds = 5_000;

    private readonly object _gate = new();

    private IntPtr _mainloop;
    private IntPtr _context;
    private IntPtr _stream;
    private string? _failure;
    private bool _disposed;

    /// <summary>Connects a context and opens a playback stream on the device.</summary>
    /// <param name="device">The sink to play on, by name.</param>
    /// <param name="sampleRate">The rate the blocks arrive at.</param>
    /// <param name="channels">How many interleaved channels each frame has.</param>
    public PulseSink(PlatformDevice device, int sampleRate, int channels)
    {
        _mainloop = PulseNative.Context.pa_mainloop_new();

        if (_mainloop == IntPtr.Zero)
        {
            Volatile.Write(ref _failure, "pa_mainloop_new failed.");
            return;
        }

        _context = PulseNative.Context.pa_context_new(
            PulseNative.Context.pa_mainloop_get_api(_mainloop), "kolvir-audio");

        if (_context == IntPtr.Zero ||
            PulseNative.Context.pa_context_connect(_context, null, 0, IntPtr.Zero) != 0)
        {
            Volatile.Write(ref _failure, "pa_context_connect failed.");
            Release();
            return;
        }

        if (!PumpUntilReady(_context))
        {
            Volatile.Write(ref _failure, "the sound server did not answer.");
            Release();
            return;
        }

        var spec = new PulseNative.SampleSpec
        {
            format = PulseNative.SampleFloat32Le,
            rate = (uint)sampleRate,
            channels = (byte)Math.Clamp(channels, 1, 32),
        };

        // The map, not just the count: a stream opened with no map is one whose layout the server may
        // re-guess, and on a sink with more channels than two that guess is allowed to remix the pair.
        // Naming the channels is what makes the stream's left and right stay the sink's front pair.
        var map = default(PulseNative.ChannelMap);

        if (spec.channels == 1)
        {
            PulseNative.Channel.pa_channel_map_init_mono(ref map);
        }
        else if (spec.channels == 2)
        {
            PulseNative.Channel.pa_channel_map_init_stereo(ref map);
        }
        else
        {
            PulseNative.Channel.pa_channel_map_init_extend(ref map, spec.channels, 0);
        }

        _stream = PulseNative.Stream.pa_stream_new(_context, "Kolvir audio", ref spec, ref map);

        if (_stream == IntPtr.Zero)
        {
            Volatile.Write(ref _failure, "pa_stream_new failed.");
            Release();
            return;
        }

        // Aimed at the sink by name, which is the one thing the simple API could still do that the
        // asynchronous one would otherwise be needed for.
        if (PulseNative.Stream.pa_stream_connect_playback(
                _stream, device.Id, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero) != 0)
        {
            Volatile.Write(ref _failure, "pa_stream_connect_playback failed.");
            Release();
            return;
        }

        if (!PumpUntilStreamReady())
        {
            Volatile.Write(ref _failure, "the stream never became ready.");
            Release();
        }
    }

    /// <inheritdoc/>
    public string? Failure => Volatile.Read(ref _failure);

    /// <inheritdoc/>
    public TimeSpan? OutputLatency
    {
        get
        {
            if (_stream == IntPtr.Zero)
            {
                return null;
            }

            Pump(0);

            return PulseNative.Stream.pa_stream_get_latency(_stream, out long microseconds, out int negative) == 0 &&
                negative == 0 &&
                microseconds >= 0
                ? TimeSpan.FromMicroseconds(microseconds)
                : null;
        }
    }

    /// <inheritdoc/>
    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        Pump(0);
    }

    /// <inheritdoc/>
    public bool TryWrite(ReadOnlyMemory<byte> block)
    {
        var stream = _stream;

        if (stream == IntPtr.Zero || Failure is not null)
        {
            return false;
        }

        Pump(0);

        if (PulseNative.Stream.pa_stream_get_state(stream) != PulseNative.StreamReady)
        {
            return false;
        }

        int bytes = block.Length;

        if ((long)PulseNative.Stream.pa_stream_writable_size(stream) < bytes)
        {
            return false;
        }

        return Write(stream, block);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The wait happens here rather than in a continuation, because this sink's pacing is the main
    /// loop and the main loop belongs to the caller: parking a thread and expecting the server to
    /// wake it would be a second thread driving one loop. The pump that waits has a bounded timeout,
    /// so a cancellation is honoured within a few milliseconds.
    /// </remarks>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        while (!TryWrite(block))
        {
            if (Failure is not null || _disposed)
            {
                return ValueTask.CompletedTask;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Pump(PollMicroseconds);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public void Stop()
    {
        var stream = _stream;

        if (stream == IntPtr.Zero)
        {
            return;
        }

        // Corking rather than disconnecting: a stop is a pause on this platform, and the stream is
        // what a resume would need again.
        PulseNative.Stream.pa_stream_cork(stream, 1, IntPtr.Zero, IntPtr.Zero);
        Pump(0);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Release();
    }

    /// <summary>
    /// Waits for room by driving the main loop, with a bounded wait so that cancellation is honoured
    /// rather than parked behind a server that has stopped answering.
    /// </summary>
    private bool WaitForRoom(ReadOnlyMemory<byte> block, CancellationToken cancellationToken)
    {
        while (!TryWrite(block))
        {
            if (Failure is not null || _disposed)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // The loop is ours, so waiting is a pump with a timeout rather than a block: the server
            // draining its buffer is what will make this quantum fit, and asking again is cheap.
            Pump(PollMicroseconds);
        }

        return true;
    }

    private unsafe bool Write(IntPtr stream, ReadOnlyMemory<byte> block)
    {
        using var handle = block.Pin();

        // A null free callback asks libpulse to copy the block, which it must: the memory belongs to
        // the graph and is overwritten by the next quantum.
        if (PulseNative.Stream.pa_stream_write(
                stream, (IntPtr)handle.Pointer, (nuint)block.Length, IntPtr.Zero, 0, PulseNative.SeekRelative) != 0)
        {
            Volatile.Write(ref _failure, "pa_stream_write failed.");
            return false;
        }

        return true;
    }

    private void Pump(int timeoutMicroseconds)
    {
        if (_mainloop == IntPtr.Zero)
        {
            return;
        }

        if (PulseNative.Context.pa_mainloop_prepare(_mainloop, timeoutMicroseconds) < 0 ||
            PulseNative.Context.pa_mainloop_poll(_mainloop) < 0)
        {
            return;
        }

        PulseNative.Context.pa_mainloop_dispatch(_mainloop);
    }

    private bool PumpUntilReady(IntPtr context)
    {
        for (int i = 0; i < 500; i++)
        {
            int state = PulseNative.Context.pa_context_get_state(context);

            if (state == PulseNative.ContextReady)
            {
                return true;
            }

            Pump(PollMicroseconds);
        }

        return PulseNative.Context.pa_context_get_state(context) == PulseNative.ContextReady;
    }

    private bool PumpUntilStreamReady()
    {
        for (int i = 0; i < 500; i++)
        {
            int state = PulseNative.Stream.pa_stream_get_state(_stream);

            if (state == PulseNative.StreamReady)
            {
                return true;
            }

            if (state > PulseNative.StreamReady && i > 10)
            {
                return false;
            }

            Pump(PollMicroseconds);
        }

        return PulseNative.Stream.pa_stream_get_state(_stream) == PulseNative.StreamReady;
    }

    private void Release()
    {
        var stream = _stream;
        var context = _context;
        var mainloop = _mainloop;

        _stream = IntPtr.Zero;
        _context = IntPtr.Zero;
        _mainloop = IntPtr.Zero;

        if (stream != IntPtr.Zero)
        {
            PulseNative.Stream.pa_stream_disconnect(stream);
            PulseNative.Stream.pa_stream_unref(stream);
        }

        if (context != IntPtr.Zero)
        {
            PulseNative.Context.pa_context_disconnect(context);
            PulseNative.Context.pa_context_unref(context);
        }

        if (mainloop != IntPtr.Zero)
        {
            PulseNative.Context.pa_mainloop_free(mainloop);
        }
    }
}