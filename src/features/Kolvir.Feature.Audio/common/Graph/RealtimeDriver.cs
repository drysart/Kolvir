namespace Kolvir.Feature.Audio;

/// <summary>
/// The realtime driver: one thread per context, one sink, and blocks pushed into it as fast as the
/// device asks for them.
/// </summary>
/// <remarks>
/// <para>
/// <b>One thread per context, created once.</b> The first resume starts it; a later resume unparks
/// it; only closing joins it. A pause and a resume therefore cost neither a thread nor a thread
/// start, which is why an application can pause a sound a thousand times without paying for it.
/// The thread is a real thread rather than a pool work item, is named after the device so that it
/// can be found in a debugger, and is a background thread so that a context an application forgot
/// to close cannot keep the process alive.
/// </para>
/// <para>
/// <b>The sink belongs to the running state, not to the thread</b>, and the two lifetimes are
/// deliberately separate: coupling them would turn every pause into a device teardown and every
/// resume into an open.
/// </para>
/// <para>
/// A test builds one of these in manual mode, where nothing runs on its own and the test asks for
/// blocks. That is the same code path - the same renderer, the same block, the same sink - with the
/// waiting removed, so a test of the realtime path never has to race a thread.
/// </para>
/// </remarks>
internal sealed class RealtimeDriver : IAudioDriver
{
    private readonly AudioContext _context;
    private readonly Func<IPlatformSink> _sinkFactory;
    private readonly bool _manual;
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private IPlatformSink? _sink;
    private Thread? _thread;
    private TaskCompletionSource? _resume;
    private TaskCompletionSource? _suspend;
    private volatile bool _running;
    private volatile bool _closing;
    private bool _closed;
    private bool _sinkStarted;
    private bool _reported;
    private string? _reason;

    /// <summary>Builds a driver for one context.</summary>
    /// <param name="context">The context whose renderer it drives.</param>
    /// <param name="manual">
    /// True to render only when the caller asks, which is how a deterministic test drives the
    /// realtime path without a thread.
    /// </param>
    /// <param name="sinkFactory">
    /// How to obtain the sink, or null to use the null sink - which is what a context built before
    /// the platform halves land renders into.
    /// </param>
    public RealtimeDriver(AudioContext context, bool manual = false, Func<IPlatformSink>? sinkFactory = null)
    {
        _context = context;
        _manual = manual;
        _sinkFactory = sinkFactory ?? (() => new NullSink(context.SampleRate, context.ChannelCount));
    }

    /// <inheritdoc/>
    public string Path => _sink?.Failure ?? _reason ?? "null sink";

    /// <inheritdoc/>
    public TimeSpan BaseLatency =>
        TimeSpan.FromSeconds((double)((AudioGraphConstants.QuantaPerBlock + 1) * AudioGraphConstants.FramesPerQuantum) / _context.SampleRate);

    /// <inheritdoc/>
    public AudioLatency OutputLatency
    {
        get
        {
            TimeSpan? measured = _sink?.OutputLatency;

            return measured is { } value
                ? new AudioLatency(value, isEstimate: false)
                : new AudioLatency(
                    BaseLatency +
                    TimeSpan.FromSeconds((double)(AudioGraphConstants.QuantaPerBlock * AudioGraphConstants.FramesPerQuantum) / _context.SampleRate),
                    isEstimate: true);
        }
    }

    /// <inheritdoc/>
    public Task ResumeAsync(AudioContext context)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return Task.CompletedTask;
            }

            if (_manual)
            {
                _running = true;
                EnsureSink();
                context.TransitionTo(AudioContextState.Running);
                return Task.CompletedTask;
            }

            if (context.State == AudioContextState.Running)
            {
                return Task.CompletedTask;
            }

            _suspend = null;

            // Held in a local as well as the field: the loop thread completes this and clears the
            // field without the lock - it cannot take one from the audio callback - so reading the
            // field back below races a wake that is already returning. The field is the loop's copy
            // of the same object, not the only one.
            TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _resume = resume;
            _running = true;

            if (_thread is null)
            {
                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "Kolvir audio (default device)",
                };

                _thread.Start();
            }

            _wake.Set();
            return resume.Task;
        }
    }

    /// <inheritdoc/>
    public Task SuspendAsync(AudioContext context)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return Task.CompletedTask;
            }

            _running = false;

            if (_manual || _thread is null || context.State != AudioContextState.Running)
            {
                context.TransitionTo(AudioContextState.Suspended);
                return Task.CompletedTask;
            }

            _resume = null;
            _suspend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _suspend.Task;
        }
    }

    /// <inheritdoc/>
    public Task CloseAsync(AudioContext context)
    {
        Thread? thread;

        lock (_gate)
        {
            if (_closed)
            {
                return Task.CompletedTask;
            }

            _closed = true;
            _closing = true;
            _running = false;
            thread = _thread;
            _thread = null;
            _resume?.TrySetResult();
            _suspend?.TrySetResult();
        }

        _wake.Set();

        if (thread is null)
        {
            DisposeSink();
            return Task.CompletedTask;
        }

        // The join is the blocking part, so it happens on a pool thread rather than on the caller.
        // The returned task is the completion signal, which is the whole reason these three
        // transitions return one.
        return Task.Run(() =>
        {
            thread.Join();
            DisposeSink();
        });
    }

    /// <summary>Renders one block and hands it to the sink, which is one step of the realtime loop.</summary>
    public void RenderBlock()
    {
        EnsureSink();

        for (int i = 0; i < AudioGraphConstants.QuantaPerBlock; i++)
        {
            _context.Renderer.RenderQuantum();
        }

        var sink = _sink;

        if (sink is null)
        {
            return;
        }

        if (sink.TryWrite(_context.Renderer.OutputBlock))
        {
            return;
        }

        if (sink.Failure is { } reason)
        {
            // A stream that failed mid-run is replaced by silence rather than by a stopped context:
            // the graph keeps its clock, everything keeps its timing, and only the sound is gone.
            FallBackToSilence(reason);
            return;
        }

        // The async path is the rare one: it is entered only when the device has no room.
        try
        {
            sink.WriteAsync(_context.Renderer.OutputBlock, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            FallBackToSilence(error.Message);
        }
    }

    /// <summary>Renders a number of blocks, for a test that owns the pump.</summary>
    /// <param name="blocks">How many blocks to render, each of two quanta.</param>
    public void Pump(int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            RenderBlock();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _wake.Dispose();
        DisposeSink();
    }

    private void Loop()
    {
        while (true)
        {
            if (_closing)
            {
                return;
            }

            if (!_running)
            {
                _context.TransitionTo(AudioContextState.Suspended);
                _suspend?.TrySetResult();
                _wake.WaitOne();
                continue;
            }

            RenderBlock();

            if (_resume is { } resume)
            {
                _context.TransitionTo(AudioContextState.Running);
                resume.TrySetResult();
                _resume = null;
            }
        }
    }

    private void EnsureSink()
    {
        if (_sink is not null)
        {
            return;
        }

        var sink = _sinkFactory();

        if (sink.Failure is { } reason)
        {
            // A device that could not be opened is the null sink, not a stopped context: the graph
            // behaves identically on a machine with no sound, and Path says why.
            sink.Dispose();
            FallBackToSilence(reason);
            return;
        }

        _sink = sink;

        if (!_sinkStarted)
        {
            sink.Start();
            _sinkStarted = true;
        }
    }

    /// <summary>Replaces a failed stream with the silent one, and reports it once.</summary>
    private void FallBackToSilence(string reason)
    {
        var failed = _sink;

        // Kept after the failed sink has gone, so that Path still says why the machine is silent.
        _reason = reason;
        _sink = new NullSink(_context.SampleRate, _context.ChannelCount, paced: !_manual);

        if (!_sinkStarted)
        {
            _sink.Start();
            _sinkStarted = true;
        }

        try
        {
            failed?.Dispose();
        }
        catch (Exception)
        {
            // A stream that has already gone is not a condition a fallback should propagate.
        }

        if (_reported)
        {
            return;
        }

        _reported = true;
        _context.ReportSinkLost(reason);
    }

    private void DisposeSink()
    {
        var sink = _sink;
        _sink = null;

        if (sink is null)
        {
            return;
        }

        try
        {
            sink.Stop();
        }
        catch (Exception)
        {
            // Closing a device that has already gone is not a condition worth propagating.
        }

        sink.Dispose();
    }
}
