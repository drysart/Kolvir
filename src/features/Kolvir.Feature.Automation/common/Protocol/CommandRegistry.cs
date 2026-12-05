namespace Kolvir.Feature.Automation;

/// <summary>
/// The command table: name to handler, one registration per command, and the list of names that
/// becomes <c>hello</c>'s capabilities.
/// </summary>
/// <remarks>
/// <para>
/// A dictionary of delegates rather than a switch, because the two things that must never disagree
/// are what the build dispatches and what <c>hello</c> advertises. A command exists when it is
/// registered, and the capability list is read from the same table, so a layer that adds a command,
/// a feature switch that removes one and a build that ships a subset all report themselves honestly
/// without anyone having to remember to edit a second list.
/// </para>
/// <para>
/// Adding a command is therefore one line in <see cref="CreateDefault"/>. Nothing else is
/// a list of commands: not the dispatcher, not the capability list, not the authentication gate,
/// which asks the table whether a name exists before deciding what to answer.
/// </para>
/// </remarks>
internal sealed class CommandRegistry
{
    private readonly Dictionary<string, CommandHandler> _handlers = new(StringComparer.Ordinal);
    private readonly List<string> _names = [];

    /// <summary>The registered names, sorted, which is the order <c>hello</c> reports them in.</summary>
    public IReadOnlyList<string> Names => _names;

    /// <summary>
    /// The commands this build implements.
    /// </summary>
    /// <remarks>
    /// One registration per command and no other place that knows the list. <c>auth</c> is here
    /// whether or not a token is configured: it is a command this build implements either way, and
    /// <c>hello</c> says separately whether authentication is required.
    /// </remarks>
    public static CommandRegistry CreateDefault() => new CommandRegistry()
        .Add(HelloCommand.Name, HelloCommand.Handle)
        .Add(PingCommand.Name, PingCommand.Handle)
        .Add(AppCommand.Name, AppCommand.Handle)
        .Add(SyncCommand.Name, SyncCommand.Handle)
        .Add(AuthCommand.Name, AuthCommand.Handle)
        .Add(WindowListCommand.Name, WindowListCommand.Handle)
        .Add(WindowGetCommand.Name, WindowGetCommand.Handle)
        .Add(WindowSubwindowsCommand.Name, WindowSubwindowsCommand.Handle)
        .Add(WindowMenuCommand.Name, WindowMenuCommand.Handle)
        .Add(WindowActionCommand.Name, WindowActionCommand.Handle)
        .Add(ControlTreeCommand.Name, ControlTreeCommand.Handle)
        .Add(ControlPropsCommand.Name, ControlPropsCommand.Handle)
        .Add(ControlActionCommand.Name, ControlActionCommand.Handle)
        .Add(EventSubscribeCommand.Name, EventSubscribeCommand.Handle)
        .Add(EventUnsubscribeCommand.Name, EventUnsubscribeCommand.Handle)
        .Add(WaitCommand.Name, WaitCommand.Handle)
        .Add(InputCommand.Name, InputCommand.Handle)
        .Add(ShotCommand.Name, ShotCommand.Handle);

    /// <summary>Registers <paramref name="handler"/> under <paramref name="name"/>, keeping the list sorted.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or already registered.</exception>
    public CommandRegistry Add(string name, CommandHandler handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);

        if (!_handlers.TryAdd(name, handler))
        {
            throw new ArgumentException($"The automation command '{name}' is already registered.", nameof(name));
        }

        _names.Add(name);
        _names.Sort(StringComparer.Ordinal);
        return this;
    }

    /// <summary>Finds the handler for <paramref name="name"/>, or null when nothing implements it.</summary>
    public CommandHandler? Find(string name) =>
        _handlers.TryGetValue(name, out var handler) ? handler : null;
}
