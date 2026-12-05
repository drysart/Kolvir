using System.Net;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Everything the automation surface is told at startup.
/// </summary>
/// <remarks>
/// <para>
/// This is a remote-control surface, so the defaults are the safe ones and the unsafe ones have to
/// be asked for: the listener binds loopback only, the token is empty (which means no
/// authentication), and binding anywhere else fails at startup unless
/// <see cref="AllowRemote"/> is set rather than quietly listening on every interface.
/// </para>
/// <para>
/// An automation client can drive the application, so a token is the difference between a process on
/// the machine and a process on the network. It is deliberately not generated: an application that
/// wants one passes its own.
/// </para>
/// <para>
/// The loopback default is not only about who can reach the socket. Binding anything but loopback
/// makes Windows raise a firewall prompt for the process, and that prompt is modal: in an automated
/// run nothing can dismiss it, so the run hangs instead of failing with a reason. `127.0.0.1` is
/// therefore the only address a pipelined test can rely on, and moving off it is the one action that
/// may stop for a human.
/// </para>
/// </remarks>
public sealed class AutomationOptions
{
    /// <summary>
    /// The IPv4 loopback address the listener binds unless <see cref="BindAddress"/> names another.
    /// </summary>
    /// <remarks>
    /// IPv4 explicitly, so there is one address to connect to: a client written against the string
    /// <c>localhost</c> may try <c>::1</c> first and find nothing there. Loopback also keeps Windows
    /// from raising its firewall prompt for the process, which a non-loopback bind does - and a
    /// modal prompt during an automated run is a hang rather than a failure.
    /// </remarks>
    public const string LoopbackAddress = "127.0.0.1";

    /// <summary>
    /// Creates the options for a listener on <paramref name="port"/>.
    /// </summary>
    /// <param name="port">
    /// The TCP port to listen on, or 0 to let the operating system choose one - which
    /// <see cref="AutomationServer.Endpoint"/> then reports.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="port"/> is negative or above 65535.</exception>
    public AutomationOptions(int port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        Port = port;
    }

    /// <summary>The TCP port to listen on, or 0 for one the operating system chooses.</summary>
    public int Port { get; }

    /// <summary>
    /// The address to bind, as an IP literal or <c>localhost</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="LoopbackAddress"/> by default. A non-loopback address needs
    /// <see cref="AllowRemote"/>, and a value that is neither a literal nor <c>localhost</c> fails at
    /// startup rather than being resolved: a name that resolves differently on the client's machine
    /// is exactly the confusion a control surface cannot afford.
    /// </remarks>
    public string BindAddress { get; set; } = LoopbackAddress;

    /// <summary>
    /// True to permit a bind to an address other than loopback.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the explicit decision the feature requires, in the same form and for the same reason
    /// as a web framework's host-filtering flag: the listener is a control surface, and binding it
    /// to a routable address makes every credential-less command reachable from the network.
    /// </para>
    /// <para>
    /// It is also the flag with a visible side effect: on Windows a non-loopback bind makes the
    /// system raise a firewall prompt for the process, and that prompt is modal. A run that sets
    /// this without a person in front of it can therefore stop until someone answers, which is why
    /// it is never the default and why the loopback default is load-bearing for CI.
    /// </para>
    /// </remarks>
    public bool AllowRemote { get; set; }

    /// <summary>
    /// The shared secret every connection must present with <c>auth</c> before it may run any other
    /// command, or null or empty for no authentication.
    /// </summary>
    /// <remarks>
    /// The whole of the v1 authentication model: one secret, compared in constant time, held by the
    /// process for its lifetime. A connection that has not presented it is answered
    /// <see cref="AutomationErrorCodes.NotAuthenticated"/>.
    /// </remarks>
    public string? Token { get; set; }

    /// <summary>
    /// The input and screenshot mode the session starts in, reported by <c>hello</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="AutomationInputMode.Virtual"/> by default, so a script never needs a visible
    /// window. The window layer reads it as the default for <c>window.action</c>, and refuses a
    /// session whose mode is <see cref="AutomationInputMode.Native"/> rather than performing the
    /// virtual action: a native window action is the platform's, and it arrives with the input layer.
    /// </remarks>
    public AutomationInputMode DefaultMode { get; set; } = AutomationInputMode.Virtual;

    /// <summary>
    /// How long a <c>sync</c> request waits for a frame when it does not say.
    /// </summary>
    /// <remarks>
    /// Five seconds by default, capped at
    /// <see cref="AutomationProtocol.MaxSyncTimeoutMs"/>. A frame that never arrives is answered
    /// with <see cref="AutomationErrorCodes.SyncTimeout"/> rather than held open, so a stuck client
    /// sees a result instead of a hang.
    /// </remarks>
    public TimeSpan SyncTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Where the server writes its start, stop and per-connection lines, or null for the console.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="Console.WriteLine(string?)"/>, which is what a developer watching a
    /// terminal expects. A test supplies a collector instead, so what the server reports is asserted
    /// rather than watched.
    /// </remarks>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// True to trace each request as it reaches dispatch, and again when its answer is written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off by default: a client that sends hundreds of requests a second would drown its own log in
    /// them, and the four lines a connection already writes are the ones an operator wants.
    /// </para>
    /// <para>
    /// It exists for the failure that is hardest to diagnose from the outside - a client that is
    /// connected and never answered. The first question there is whether the request ever reached
    /// dispatch, and without a trace the log cannot tell "nothing was read" from "the request is stuck
    /// in a command", because both look like silence. A scripted run that turns this on answers it:
    /// the last line names the request that hung, or there is no line at all, which means the bytes
    /// never arrived.
    /// </para>
    /// </remarks>
    public bool LogRequests { get; set; }

    /// <summary>True when a token was configured, so a connection must authenticate first.</summary>
    internal bool RequiresAuthentication => !string.IsNullOrEmpty(Token);

    /// <summary>
    /// The endpoint to bind, resolving and validating the address and the remote-bind rule.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The address is not an IP literal or <c>localhost</c>, or it is not loopback and
    /// <see cref="AllowRemote"/> is false.
    /// </exception>
    internal IPEndPoint CreateEndpoint()
    {
        IPAddress address;

        if (IPAddress.TryParse(BindAddress, out var parsed))
        {
            address = parsed;
        }
        else if (string.Equals(BindAddress, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = IPAddress.Loopback;
        }
        else
        {
            throw new InvalidOperationException(
                $"AutomationOptions.BindAddress is '{BindAddress}', which is neither an IP address nor "
                + $"'localhost'. Use an address literal such as {LoopbackAddress}.");
        }

        if (!IPAddress.IsLoopback(address) && !AllowRemote)
        {
            throw new InvalidOperationException(
                $"AutomationOptions.BindAddress is {address}, which is not a loopback address. Automation "
                + "is a remote-control surface, so a non-loopback bind has to be asked for: set "
                + "AutomationOptions.AllowRemote to true, and set a Token unless every host that can "
                + "reach this port is trusted.");
        }

        return new IPEndPoint(address, Port);
    }
}
