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
    private ProtocolHarness(Application application, AutomationOptions options, IReadOnlyList<Screen> screens)
    {
        Application = application;
        Options = options;
        Frames = new FrameClock();
        Registry = CommandRegistry.CreateDefault();
        Renderer = new ForcedRenderer(application);
        Windows = new WindowRegistry();
        Context = new CommandContext(application, options, Frames, Renderer, Registry, Windows, () => screens);
        Session = new AutomationSession(Context);
    }

    public Application Application { get; }

    public AutomationOptions Options { get; }

    public FrameClock Frames { get; }

    public ForcedRenderer Renderer { get; }

    public CommandRegistry Registry { get; }

    /// <summary>The window ids, which a test reads to know what a listing handed out.</summary>
    public WindowRegistry Windows { get; }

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
        ApplicationOptions? applicationOptions = null)
    {
        var options = new AutomationOptions(0) { Log = _ => { } };

        configure?.Invoke(options);

        var application = new Application(
            new HeadlessApplicationBackend(),
            applicationOptions ?? new ApplicationOptions { ApplicationName = "Automation Test" });

        return new ProtocolHarness(application, options, DefaultScreens);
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
