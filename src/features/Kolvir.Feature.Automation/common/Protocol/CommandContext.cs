using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// A command refusing a request with a code the client can switch on.
/// </summary>
/// <remarks>
/// Throwing rather than returning a result is what keeps a command's happy path linear: the session
/// turns one of these into the error envelope, and a command that fails has no other way to end.
/// </remarks>
internal sealed class AutomationCommandException : Exception
{
    public AutomationCommandException(string code, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>One of the <see cref="AutomationErrorCodes"/> values.</summary>
    public string Code { get; }
}

/// <summary>
/// One command: reads the request, writes the <c>result</c> value, and throws
/// <see cref="AutomationCommandException"/> to answer an error instead.
/// </summary>
internal delegate void CommandHandler(CommandContext context, JsonElement request, Utf8JsonWriter result);

/// <summary>
/// Everything a command is allowed to touch: the application, the options it was started with, the
/// frame clock, the command table (so <c>hello</c> can report what exists), the window ids and this
/// connection's own state.
/// </summary>
/// <remarks>
/// One context per connection. That is where authentication state lives, and it is why two clients
/// authenticating differently do not see each other's state. The window registry is the one thing
/// here that is shared with the server rather than owned by the connection: an id has to mean the
/// same window in every transcript, or it is not an id.
/// </remarks>
internal sealed class CommandContext
{
    public CommandContext(
        Application application,
        AutomationOptions options,
        FrameClock frames,
        ForcedRenderer renderer,
        CommandRegistry registry,
        WindowRegistry windows,
        Func<IReadOnlyList<Screen>> screens,
        ControlRegistry? controls = null,
        WindowModeLedger? modes = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(screens);

        Application = application;
        Options = options;
        Frames = frames;
        Renderer = renderer;
        Registry = registry;
        Windows = windows;
        Screens = screens;
        Controls = controls ?? new ControlRegistry();
        Modes = modes ?? new WindowModeLedger();
    }

    /// <summary>The application being driven. Every member of it is UI-thread only.</summary>
    public Application Application { get; }

    /// <summary>The options the server was attached with.</summary>
    public AutomationOptions Options { get; }

    /// <summary>The process-wide frame clock <c>sync</c> waits on.</summary>
    public FrameClock Frames { get; }

    /// <summary>
    /// The forced render that answers a window the platform will not paint, and that
    /// <c>sync</c>'s <c>force</c> asks for directly.
    /// </summary>
    public ForcedRenderer Renderer { get; }

    /// <summary>The command table, which is what <c>hello</c> reports as its capabilities.</summary>
    public CommandRegistry Registry { get; }

    /// <summary>
    /// The ids the window commands address windows by, shared by every connection this server serves.
    /// </summary>
    public WindowRegistry Windows { get; }

    /// <summary>
    /// The ids the control commands address controls by, shared by every connection this server serves.
    /// </summary>
    /// <remarks>
    /// Shared for the same reason the window ids are: an id from one transcript has to mean the same
    /// control in another, or it is not an id.
    /// </remarks>
    public ControlRegistry Controls { get; }

    /// <summary>
    /// Which input modes each window's interactions have arrived in, shared by every connection this
    /// server serves.
    /// </summary>
    /// <remarks>
    /// Shared for the reason the ids are: two clients driving one window are in the same world, so the
    /// divergence a mixed run creates is a fact about the window rather than about either of them. D3
    /// is the rule this carries.
    /// </remarks>
    public WindowModeLedger Modes { get; }

    /// <summary>
    /// The generated accessor set this build was given, or null when the application attached
    /// automation without one.
    /// </summary>
    /// <remarks>
    /// Null is a supported state rather than a bug: every property and event command then answers
    /// <see cref="AutomationErrorCodes.NoAccessors"/> naming the reason, and <c>hello</c> says the same
    /// thing before one is attempted. That is what lets a script tell "this property does not exist"
    /// from "this build was generated without accessors".
    /// </remarks>
    public ControlAccessorSet? Accessors { get; init; }

    /// <summary>This connection's event subscriptions, or null when the build has no accessors.</summary>
    public ControlEventHub? Events { get; init; }

    /// <summary>
    /// The displays to report when the application is not running, and therefore cannot be asked.
    /// </summary>
    public Func<IReadOnlyList<Screen>> Screens { get; }

    /// <summary>True once this connection has presented the token, or when none is configured.</summary>
    public bool IsAuthenticated { get; set; }

    /// <summary>Cancelled when the server stops, so a waiting command ends instead of holding shutdown up.</summary>
    public CancellationToken Stopping { get; init; }

    /// <summary>
    /// Lines this request wants written after its own response, each with the request's id in it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The continuation a large result needs, and the reason it lives here.</b> The protocol caps a
    /// line at <see cref="AutomationProtocol.MaxLineLength"/> bytes, and a 1080p PNG base64-encoded is
    /// past it; raising the cap would let one screenshot make the server hold megabytes for one client,
    /// and truncating silently would hand back an image that decodes halfway. So a <c>shot</c> reply is
    /// allowed to be more than one line: the first carries the header, and each continuation carries one
    /// slice of the payload. Every line is an ordinary response with the request's id in it, so a client
    /// dispatches on the id exactly as it already does.
    /// </para>
    /// <para>
    /// The id is filled in by the session rather than by the command, because the id belongs to the
    /// request and the session is what echoes it. A command adds the lines it wants and the session
    /// writes them; nothing else in the protocol knows about continuations.
    /// </para>
    /// </remarks>
    public void AddContinuation(Func<JsonElement, byte[]> line)
    {
        ArgumentNullException.ThrowIfNull(line);

        _continuations.Add(line);
    }

    /// <summary>Takes the continuations this request added, and forgets them.</summary>
    public IReadOnlyList<Func<JsonElement, byte[]>> TakeContinuations()
    {
        if (_continuations.Count == 0)
        {
            return [];
        }

        Func<JsonElement, byte[]>[] taken = [.. _continuations];
        _continuations.Clear();
        return taken;
    }

    private readonly List<Func<JsonElement, byte[]>> _continuations = [];
}
