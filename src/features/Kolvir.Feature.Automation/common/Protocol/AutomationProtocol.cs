namespace Kolvir.Feature.Automation;

/// <summary>
/// The parts of the automation protocol that are part of the contract rather than an
/// implementation detail.
/// </summary>
/// <remarks>
/// Every value here is fixed by `dev-docs/AUTOMATION.md`, which is the specification the window,
/// control-tree and input layers are written against. A build that changes one of them changes the
/// protocol, and the version number goes with it.
/// </remarks>
public static class AutomationProtocol
{
    /// <summary>
    /// The protocol version this build speaks, reported by <c>hello</c>.
    /// </summary>
    /// <remarks>
    /// A client states the version it wants in its own <c>hello</c> and gets a clean
    /// <see cref="AutomationErrorCodes.UnsupportedProtocol"/> error when this build does not speak
    /// it, rather than a sequence of commands that behave subtly differently from what it expects.
    /// </remarks>
    public const int Version = 1;

    /// <summary>
    /// The longest request line this build accepts, in bytes, counted before the terminating
    /// newline.
    /// </summary>
    /// <remarks>
    /// A request that reaches this length is not buffered any further: the connection answers
    /// <see cref="AutomationErrorCodes.LineTooLong"/> once, discards everything up to the next
    /// newline, and carries on serving the connection. One megabyte is roughly a thousand times the
    /// largest request any command in v1 takes, so the limit costs a script nothing and bounds what
    /// a single client can make the server hold.
    /// </remarks>
    public const int MaxLineLength = 1024 * 1024;

    /// <summary>
    /// The longest a <c>sync</c> request may ask to wait, in milliseconds, whatever it says.
    /// </summary>
    /// <remarks>
    /// The cap is what keeps one client's request from holding a connection - and a thread - for as
    /// long as it likes. A request that asks for more waits this long and answers
    /// <see cref="AutomationErrorCodes.SyncTimeout"/>.
    /// </remarks>
    public const int MaxSyncTimeoutMs = 30_000;
}
