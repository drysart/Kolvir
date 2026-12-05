using System.Text.Json;
using Kolvir.Backend.Headless;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// A real application, a real command table and a session, with no socket in the way.
/// </summary>
/// <remarks>
/// <para>
/// This is the harness every protocol test starts from, and it is deliberately the production
/// objects: <see cref="CommandRegistry.CreateDefault"/>, a real <see cref="AutomationSession"/> and
/// a real <see cref="Application"/>, over the headless backend. What it omits is the transport,
/// which is what makes a framing or dispatch case a sentence rather than a race.
/// </para>
/// <para>
/// One application per process at a time, so the harness has to be disposed before the next test
/// creates one; every test does that with <c>using</c>.
/// </para>
/// </remarks>
internal sealed class ProtocolHarness : IDisposable
{
    private ProtocolHarness(
        Application application,
        AutomationOptions options,
        IReadOnlyList<Screen> screens,
        ControlAccessorSet? accessors,
        AutomationOutbox? outbox)
    {
        Application = application;
        Options = options;
        Frames = new FrameClock();
        Registry = CommandRegistry.CreateDefault();
        Renderer = new ForcedRenderer(application);
        Windows = new WindowRegistry();
        Controls = new ControlRegistry();
        Outbox = outbox;
        Events = outbox is null ? null : new ControlEventHub(Controls, Frames, outbox);

        // Layer 1's argument order, with each layer's addition appended: the renderer is layer 1's,
        // the window registry layer 2's, and the control registry this layer's.
        Context = new CommandContext(application, options, Frames, Renderer, Registry, Windows, () => screens, Controls)
        {
            Accessors = accessors,
            Events = Events,
        };
        Session = new AutomationSession(Context);
    }

    public Application Application { get; }

    public AutomationOptions Options { get; }

    public FrameClock Frames { get; }

    public ForcedRenderer Renderer { get; }

    public CommandRegistry Registry { get; }

    /// <summary>The window ids, which a test reads to know what a listing handed out.</summary>
    public WindowRegistry Windows { get; }

    /// <summary>The control ids, which a test reads to know what a tree handed out.</summary>
    public ControlRegistry Controls { get; }

    /// <summary>The queue a control event's notification lands in, or null when there are no accessors.</summary>
    public AutomationOutbox? Outbox { get; }

    /// <summary>This connection's subscriptions, or null when there are no accessors.</summary>
    public ControlEventHub? Events { get; }

    /// <summary>How long a test waits for a command it sent to answer before calling it stuck.</summary>
    public static TimeSpan CommandDeadline { get; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a frame-recording loop waits for the answer before it records another frame.</summary>
    private static readonly TimeSpan FramePollInterval = TimeSpan.FromMilliseconds(2);

    public CommandContext Context { get; }

    public AutomationSession Session { get; }

    /// <summary>The display list the <c>app</c> command reports while the application is not running.</summary>
    public static IReadOnlyList<Screen> DefaultScreens { get; } =
    [
        new Screen(
            new SKRect(0f, 0f, 1920f, 1080f),
            new SKRect(0f, 0f, 1920f, 1040f),
            scaleFactor: 1.5f,
            isPrimary: true,
            refreshRate: 60f),
    ];

    public static ProtocolHarness Create(
        Action<AutomationOptions>? configure = null,
        ApplicationOptions? applicationOptions = null,
        ControlAccessorSet? accessors = null)
    {
        var options = new AutomationOptions(0) { Log = _ => { } };

        configure?.Invoke(options);

        var application = new Application(
            new HeadlessApplicationBackend(),
            applicationOptions ?? new ApplicationOptions { ApplicationName = "Automation Test" });

        // The outbox and the hub exist whenever there is an accessor set to subscribe through; a
        // harness without one is how the "this build has no accessors" answer is exercised.
        return new ProtocolHarness(
            application,
            options,
            DefaultScreens,
            accessors,
            accessors is null ? null : new AutomationOutbox());
    }

    /// <summary>Sends a request and records frames until it answers, for the commands D4 makes wait.</summary>
    /// <remarks>
    /// Nothing paints in a harness - there is no message loop - so a command that waits for a frame
    /// would time out on a condition the test itself has to produce. Recording a frame while the send
    /// is in flight is what a real application's paint does, and it keeps the assertion about the
    /// reply rather than about the timing.
    /// </remarks>
    public string SendWithFrame(string request)
    {
        Task<string?> sending = Task.Run(() => Send(request));

        Assert.IsTrue(
            RecordFramesUntilCompleted(sending, Frames.RecordFrame, CommandDeadline),
            "the command did not answer");

        return sending.Result ?? throw new IOException("the command answered nothing");
    }

    /// <summary>
    /// Records a frame at a time until <paramref name="command"/> completes, and answers whether it did.
    /// </summary>
    /// <remarks>
    /// The wait is on the command's own completion - the handle its continuation sets - so the loop
    /// wakes the moment the answer is in rather than sleeping for a guessed span, and the deadline is
    /// a hang guard rather than a threshold: a slow runner waits longer instead of failing
    /// (dev-docs/TESTING-RUNBOOK.md, "Deterministic tests").
    /// </remarks>
    public static bool RecordFramesUntilCompleted(Task command, Action recordFrame, TimeSpan deadline)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(recordFrame);

        // The task's own handle, which is signalled when it completes however it completed - running
        // out of frames to record is a pause, never a busy spin.
        WaitHandle answered = ((IAsyncResult)command).AsyncWaitHandle;
        using var timeoutSource = new CancellationTokenSource(deadline);

        while (!command.IsCompleted && !timeoutSource.IsCancellationRequested)
        {
            recordFrame();
            answered.WaitOne(FramePollInterval);
        }

        return command.IsCompleted;
    }

    /// <summary>
    /// Registers a window the way the server does: its painted frames feed the clock, and its client
    /// size is what a forced frame renders at.
    /// </summary>
    /// <remarks>
    /// The server does this from its startup and window-opened hooks, which a test never reaches -
    /// there is no loop to start - so a test that cares about frames or about forced renders asks
    /// for the same wiring by hand.
    /// </remarks>
    public IDisposable Observe(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        Renderer.Observe(window);

        return window.Host.AddFramePaintedHandler(_ => Frames.RecordFrame());
    }

    /// <summary>Sends one request line, terminated, and returns the response line with its newline removed.</summary>
    /// <returns>The response, or null when the protocol answered nothing.</returns>
    public string? Send(string request)
    {
        var lines = new List<FramedLine>();
        new LineFramer().Append(ProtocolText.Utf8.GetBytes(request + "\n"), lines);

        string? response = null;

        foreach (FramedLine line in lines)
        {
            response = Wire.Text(Session.Handle(line));
        }

        return response;
    }

    /// <summary>Sends a frame the framer produced, for the cases a string cannot express.</summary>
    public string? SendFrame(FramedLine line) => Wire.Text(Session.Handle(line));

    public void Dispose() => Application.Dispose();

    /// <summary>Parses a response line, for a test that has to assert more than one field of it.</summary>
    public static JsonDocument Json(string? line)
    {
        Assert.IsNotNull(line, "the server answered nothing");
        return JsonDocument.Parse(line);
    }
}

/// <summary>Turns the session's bytes back into the text a test can read.</summary>
internal static class Wire
{
    public static string? Text(byte[]? response) =>
        response is null ? null : ProtocolText.Utf8.GetString(response).TrimEnd('\n');
}
