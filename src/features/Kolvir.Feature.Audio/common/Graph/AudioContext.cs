namespace Kolvir.Feature.Audio;

/// <summary>
/// A graph of nodes rendering into one output: the object that owns the clocks, the thread and the
/// device.
/// </summary>
/// <remarks>
/// <para>
/// A context starts suspended and costs almost nothing: no thread, no stream, no graph. Its render
/// thread is created by the first resume and lives from then on, and its sink lives only as long as
/// the running state - so pausing and resuming never pays for either, and an application that never
/// plays a sound never pays for anything.
/// </para>
/// <para>
/// <b><see cref="CurrentTime"/> is frames rendered, not wall-clock time.</b> It is exact,
/// monotonic, and the same in a realtime context and an offline one; it does not advance while the
/// context is suspended, and it does not jump when the render thread is late. That is what makes
/// every scheduled time in the API mean the same thing on every machine.
/// </para>
/// <para>
/// The three transitions return a <see cref="Task"/> and never fault for an environmental reason:
/// a device that is gone is reported through <see cref="Path"/> and a null sink, not thrown at a
/// caller who may not be awaiting. They are idempotent, and a close always wins over a resume, so a
/// close during a resume cannot leave a context rendering behind it.
/// </para>
/// </remarks>
public class AudioContext : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<AudioNodeCore> _nodes = [];
    private readonly IAudioDriver _driver;
    private int _state = (int)AudioContextState.Suspended;
    private string? _sinkFailure;
    private bool _disposed;

    /// <summary>
    /// Creates a suspended context at a rate and channel count of its own.
    /// </summary>
    /// <param name="options">The rate and channel count, or null for the defaults.</param>
    /// <remarks>
    /// Nothing is opened and no thread is created, so this is cheap enough to call while building a
    /// window. Until the platform halves land, a context created here renders into the null sink:
    /// the graph, the clock and every node behave exactly as they will on a device, and the sound
    /// arrives when the sinks do.
    /// </remarks>
    public AudioContext(AudioContextOptions? options = null)
        : this(options ?? new AudioContextOptions(), static context => new RealtimeDriver(context))
    {
    }

    /// <summary>Creates a context with the driver it should render through.</summary>
    /// <param name="options">The rate and channel count.</param>
    /// <param name="driverFactory">How to obtain the driver, given the context it drives.</param>
    /// <param name="rendererFactory">
    /// How to obtain the renderer, or null for the managed walk. It exists for the port: a test
    /// injects a renderer here to prove that a context renders through whatever it is handed, which
    /// is the property a native renderer has to rest on before it can be switched on.
    /// </param>
    internal AudioContext(
        AudioContextOptions options,
        Func<AudioContext, IAudioDriver> driverFactory,
        Func<AudioContext, IAudioGraphRenderer>? rendererFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SampleRate, 3_000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.SampleRate, 384_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ChannelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ChannelCount, AudioGraphConstants.MaxChannelsPerPort);

        SampleRate = options.SampleRate;
        ChannelCount = options.ChannelCount;
        Renderer = rendererFactory?.Invoke(this) ?? CreateRenderer(this);
        Destination = new AudioDestinationNode(this, ChannelCount);
        _driver = driverFactory(this);
    }

    /// <summary>The rate every node computes at, in Hz.</summary>
    public int SampleRate { get; }

    /// <summary>How many channels the context's output has.</summary>
    public int ChannelCount { get; }

    /// <summary>
    /// Frames rendered, divided by the rate: exact, monotonic, and frozen while suspended.
    /// </summary>
    public double CurrentTime => (double)Renderer.FramesRendered / SampleRate;

    /// <summary>What the context is doing.</summary>
    public AudioContextState State => (AudioContextState)Volatile.Read(ref _state);

    /// <summary>
    /// The AppContext switch that renders this context natively instead of walking it in managed code.
    /// </summary>
    /// <remarks>
    /// <b>Temporary, and internal on purpose.</b> The port's destination is a context that always
    /// renders natively, with no switch and nothing for an application to know about; this is how that
    /// is reached one node at a time. It is read once per context, so it is a decision about a context
    /// rather than something that can change under one. The environment variable of the same name does
    /// the same thing, which is how the demo is run against the native renderer by hand:
    /// <c>KOLVIR_AUDIO_NATIVE=1</c>.
    /// </remarks>
    internal const string NativeRendererSwitch = "Kolvir.Feature.Audio.NativeRenderer";

    /// <summary>Which renderer this context draws its frames through.</summary>
    /// <remarks>
    /// Read once, when the context was built, and never changing: an application that shows this is
    /// showing which arithmetic produced the sound rather than a mode it can be in.
    /// </remarks>
    public AudioRendererKind RendererKind => Renderer is NativeGraphRenderer
        ? AudioRendererKind.Native
        : AudioRendererKind.Managed;

    /// <summary>Which renderer a context built right now would use.</summary>
    /// <remarks>
    /// <see cref="RendererKind"/> answers for a context that exists; this answers for one that does not yet,
    /// which is the question an application asks before it has played anything - a settings line, or a
    /// label on a page that has not started a voice. Both read the same switch, so they cannot disagree.
    /// </remarks>
    public static AudioRendererKind CurrentRendererKind =>
        NativeRequested ? AudioRendererKind.Native : AudioRendererKind.Managed;

    /// <summary>Whether the switch or the environment variable asks for the native renderer.</summary>
    private static bool NativeRequested =>
        AppContext.TryGetSwitch(NativeRendererSwitch, out bool switched) && switched ||
        Environment.GetEnvironmentVariable("KOLVIR_AUDIO_NATIVE") is "1" or "true";

    /// <summary>Chooses the renderer for a context that was not handed one.</summary>
    private static IAudioGraphRenderer CreateRenderer(AudioContext context) =>
        NativeRequested
            ? new NativeGraphRenderer(context, context.SampleRate, context.ChannelCount)
            : new GraphRenderer(context, context.SampleRate, context.ChannelCount);

    /// <summary>
    /// How long between a sample being rendered and it being heard, as far as the context can say.
    /// </summary>
    /// <remarks>
    /// The prefill plus one quantum for a realtime context, and zero for an offline one. It is the
    /// number the graph itself can honestly give, which is one block and one quantum.
    /// </remarks>
    public TimeSpan BaseLatency => _driver.BaseLatency;

    /// <summary>
    /// The delay to what is actually on the speaker, measured where the platform can and estimated
    /// where it cannot.
    /// </summary>
    public AudioLatency OutputLatency => _driver.OutputLatency;

    /// <summary>The one line that says what this context renders into.</summary>
    public string Path => _driver.Path;

    /// <summary>The context's output, which is where a graph that makes a sound has to end.</summary>
    public AudioDestinationNode Destination { get; }

    /// <summary>
    /// How many commands the UI thread has had to drop because the render thread was behind.
    /// </summary>
    /// <remarks>
    /// Always zero in a healthy application. It is public because a dropped topology command is a
    /// missing edge and a dropped work command is work that never happened, and a graph that is
    /// quietly not what it was asked to be is the hardest kind of bug to see.
    /// </remarks>
    public long DroppedCommands => Renderer.DroppedCommands;

    /// <summary>
    /// What the context renders through, which is the managed walk until a native one can render every
    /// node.
    /// </summary>
    /// <remarks>
    /// Every node reaches this through <see cref="IAudioGraphRenderer"/> - to post a command, to read
    /// the frame count, to write the destination's block - so which side does the arithmetic is not a
    /// question any node asks. A context never changes its renderer, which is why it needs no lock
    /// here and why a caller cannot be handed two halves of a graph.
    /// </remarks>
    internal IAudioGraphRenderer Renderer { get; }

    /// <summary>How many nodes the renderer still walks, which is how a test sees a voice release its own.</summary>
    internal int ActiveNodes => Renderer.NodeCount;

    /// <summary>
    /// Raised on the render thread when the output stream fails, which is what makes a voice lost.
    /// </summary>
    /// <remarks>
    /// The context itself keeps rendering: <see cref="CurrentTime"/> must not freeze, because an
    /// application that sequences sounds off it would hang, and a sound that would have finished
    /// still finishes. Only the audio goes away.
    /// </remarks>
    internal event Action? SinkLost;

    /// <summary>Records that the output stream failed and tells everything that cares.</summary>
    /// <param name="reason">Why it failed, for <see cref="Path"/>.</param>
    internal void ReportSinkLost(string reason)
    {
        Volatile.Write(ref _sinkFailure, reason);
        SinkLost?.Invoke();
    }

    /// <summary>Why the output stream failed, or null while it is healthy.</summary>
    internal string? SinkFailure => Volatile.Read(ref _sinkFailure);

    /// <summary>How the context is driven, for the offline context that has to start a render.</summary>
    internal IAudioDriver Driver => _driver;

    /// <summary>
    /// Creates a silent buffer at any rate, which is the specification's way to make one.
    /// </summary>
    /// <param name="numberOfChannels">How many channels, at least one.</param>
    /// <param name="length">How many frames, at least one.</param>
    /// <param name="sampleRate">The rate the samples are at, in Hz.</param>
    /// <returns>The buffer, which the caller disposes.</returns>
    public AudioBuffer CreateBuffer(int numberOfChannels, int length, int sampleRate) =>
        new(numberOfChannels, length, sampleRate);

    /// <summary>
    /// Starts rendering, and completes when the context is actually running.
    /// </summary>
    /// <returns>A task that completes when the context is running, or immediately when it already is.</returns>
    /// <remarks>
    /// A caller that cares can bound it - <c>await context.ResumeAsync().WaitAsync(timeout)</c> -
    /// and a caller that does not can drop it on the floor. That choice is the reason this returns
    /// a task at all: the work of opening a device happens off the caller's thread, so a device that
    /// stalls is a stall somewhere else.
    /// </remarks>
    public Task ResumeAsync()
    {
        if (State == AudioContextState.Closed)
        {
            // Idempotent rather than throwing: a resume that arrives after a close is a teardown
            // racing itself, and the contract for these three is that they never fault.
            return Task.CompletedTask;
        }

        ThrowIfDisposed();
        return _driver.ResumeAsync(this);
    }

    /// <summary>Stops rendering, leaving <see cref="CurrentTime"/> where the last quantum ended.</summary>
    /// <returns>A task that completes when rendering has stopped.</returns>
    public Task SuspendAsync()
    {
        if (State == AudioContextState.Closed)
        {
            return Task.CompletedTask;
        }

        ThrowIfDisposed();
        return _driver.SuspendAsync(this);
    }

    /// <summary>
    /// Ends rendering for good: the thread is joined, the device is released and the graph is
    /// disposed.
    /// </summary>
    /// <returns>A task that completes once nothing can render again.</returns>
    /// <remarks>
    /// Idempotent, and it wins over a resume in flight, so a close racing a resume cannot leave a
    /// context rendering behind it. After it completes no node renders again.
    /// </remarks>
    public async Task CloseAsync()
    {
        lock (_gate)
        {
            if (State == AudioContextState.Closed)
            {
                return;
            }
        }

        await _driver.CloseAsync(this).ConfigureAwait(false);

        lock (_gate)
        {
            if (State == AudioContextState.Closed)
            {
                return;
            }

            Volatile.Write(ref _state, (int)AudioContextState.Closed);

            foreach (var node in _nodes)
            {
                node.Release();
            }

            _nodes.Clear();
            Renderer.Release();
        }
    }

    /// <summary>Closes the context and waits for it, which is for a process shutting down.</summary>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    /// <summary>Closes the context, which a caller can await.</summary>
    /// <returns>A task that completes once the context is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await CloseAsync().ConfigureAwait(false);
        _driver.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Moves the context's state, which only the driver does.</summary>
    /// <param name="state">The state it is now in.</param>
    internal void TransitionTo(AudioContextState state)
    {
        if (State != AudioContextState.Closed)
        {
            Volatile.Write(ref _state, (int)state);
        }
    }

    /// <summary>Remembers a node so that closing the context can release it.</summary>
    /// <param name="node">The node that was just created.</param>
    internal void Track(AudioNodeCore node) => _nodes.Add(node);

    /// <summary>Refuses to work on a closed context, which is a programmer's error rather than a device condition.</summary>
    internal void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(State == AudioContextState.Closed, this);
    }
}
