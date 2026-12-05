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
        ControlRegistry? controls = null)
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
}
