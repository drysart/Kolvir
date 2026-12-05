using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// Starts the sample application and talks to it over a real socket.
/// </summary>
/// <remarks>
/// <para>
/// Both end-to-end tests spawn the real <c>KolvirDemoApp</c> through <c>dotnet run</c>, because that
/// is what an application that opted into the feature looks like: a process, a command line and a
/// socket, with nothing of the test in the middle. What they disagree about is the backend - the
/// windowed run for a desktop, <c>--automation-headless</c> for everything else - so the plumbing is
/// here rather than duplicated.
/// </para>
/// <para>
/// The port is picked by asking the operating system for one and handing that number over, because
/// the demo binds exactly what it is told and a port chosen by hand is a port another run may hold.
/// The deadline is generous on purpose: <c>dotnet run</c> may still be building the sample when the
/// client first tries to connect, and on a cold CI runner that is minutes rather than seconds.
/// </para>
/// </remarks>
internal static class DemoProcess
{
    /// <summary>How long <c>dotnet run</c> and the demo's startup are given to open the port.</summary>
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromMinutes(4);

    /// <summary>
    /// How long the sample is given to answer one request once its socket is up.
    /// </summary>
    /// <remarks>
    /// Generous against a cold runner and short against the workflow's five-minute hang timeout, so a
    /// server that answers nothing is reported as a failure with its own log rather than killed by the
    /// test runner as a hang. The sample answers in well under a second on an idle machine.
    /// </remarks>
    private static readonly TimeSpan AnsweringDeadline = TimeSpan.FromSeconds(90);

    /// <summary>How long the socket is given to appear after the process the test holds has gone.</summary>
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(15);

    /// <summary>How long each attempt waits before the next connect.</summary>
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The sample's project file, or null when the repository root is not above the binaries.</summary>
    public static string? FindProject()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Kolvir.slnx")))
            {
                return Path.Combine(
                    directory.FullName,
                    "src",
                    "demo",
                    "Kolvir.Demo.App",
                    "Kolvir.Demo.App.csproj");
            }

            directory = directory.Parent;
        }

        return null;
    }

    /// <summary>The repository root above <paramref name="project"/>, which is where a profile run starts.</summary>
    private static string RepositoryRoot(string project)
    {
        DirectoryInfo? directory = new DirectoryInfo(Path.GetDirectoryName(project)!);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Kolvir.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return Path.GetDirectoryName(project)!;
    }

    /// <summary>A port nothing is listening on, so the demo can be told which one to bind.</summary>
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();

        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    /// <summary>
    /// Builds the sample, which macOS needs before the launch profile can find its app bundle.
    /// </summary>
    /// <param name="project">The path <see cref="FindProject"/> returned.</param>
    /// <param name="output">Receives what the build wrote.</param>
    /// <returns>True when the build succeeded.</returns>
    /// <remarks>
    /// <c>dotnet run</c> builds a project, but a launch profile's <c>executablePath</c> is resolved when
    /// the application starts - so on macOS, where the runnable thing is an <c>.app</c> bundle the
    /// <c>net10.0-macos</c> target produces, the profile can point at a bundle that does not exist yet and
    /// the process dies with "No such file or directory". <c>MACOS-TESTRUN.md</c> puts the build first for
    /// that reason, and so does this.
    /// </remarks>
    public static bool Build(string project, StringBuilder output)
    {
        ArgumentException.ThrowIfNullOrEmpty(project);
        ArgumentNullException.ThrowIfNull(output);

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(project)!,
        };

        start.ArgumentList.Add("build");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("Debug");

        var process = new Process { StartInfo = start };

        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit(180_000);

        return process.HasExited && process.ExitCode == 0;
    }

    /// <summary>
    /// Starts the sample with <paramref name="arguments"/>, collecting what it writes.
    /// </summary>
    /// <param name="project">The path <see cref="FindProject"/> returned.</param>
    /// <param name="output">Receives its standard output and error, for a failure message.</param>
    /// <param name="arguments">What follows the <c>--</c> on the demo's own command line.</param>
    public static Process Start(string project, StringBuilder output, params string[] arguments) =>
        Begin(project, output, launchProfile: null, arguments);

    /// <summary>
    /// Starts the sample under a launch profile, which macOS needs to run the windowed sample at all.
    /// </summary>
    /// <param name="project">The path <see cref="FindProject"/> returned.</param>
    /// <param name="output">Receives its standard output and error, for a failure message.</param>
    /// <param name="launchProfile">
    /// The profile to add as <c>--launch-profile</c>. On macOS a plain <c>dotnet run</c> resolves to a
    /// managed exec and exits having drawn nothing, so the windowed tests name the <c>mac</c> profile,
    /// whose <c>executablePath</c> is the app bundle's binary - <c>dev-docs/MACOS-TESTRUN.md</c> has the
    /// details.
    /// </param>
    /// <param name="arguments">What follows the <c>--</c> on the demo's own command line.</param>
    /// <remarks>
    /// A separate name rather than a fourth parameter with a default, because two <c>params</c> overloads
    /// differ only by precedence: a call written as <c>Start(project, output, "--automation", port)</c>
    /// binds to the profile one and passes the first argument as a profile name. That is not a
    /// hypothetical - it is how this method's first version broke every headless test in the suite, with
    /// "a launch profile named '--automation-headless' doesn't exist" arriving four minutes later as a
    /// connection timeout.
    /// </remarks>
    public static Process StartWithProfile(
        string project,
        StringBuilder output,
        string launchProfile,
        params string[] arguments) =>
        Begin(project, output, launchProfile, arguments);

    private static Process Begin(
        string project,
        StringBuilder output,
        string? launchProfile,
        string[] arguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(project);
        ArgumentNullException.ThrowIfNull(output);

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,

            // A launch profile's executablePath is resolved against the directory `dotnet run` starts in,
            // and the profile's path carries the `src/demo/` segment - so a profile run has to start at
            // the repository root, where that path means what it says. Everything else starts in the
            // project directory, which is where the sample's own relative paths expect to be.
            // dev-docs/MACOS-TESTRUN.md states the same rule for a person at a shell.
            WorkingDirectory = launchProfile is null
                ? Path.GetDirectoryName(project)!
                : RepositoryRoot(project),
        };

        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add(project);

        if (launchProfile is not null)
        {
            start.ArgumentList.Add("--launch-profile");
            start.ArgumentList.Add(launchProfile);
        }

        start.ArgumentList.Add("--");

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = start };

        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return process;
    }

    /// <summary>Connects to <paramref name="port"/>, retrying until the demo's socket is up.</summary>
    /// <remarks>
    /// The connect is attempted before the process is judged: on macOS <c>dotnet run</c> can hand the
    /// application to a process of its own and return, so the process this test holds is a launcher
    /// that has already exited while the application is still coming up. A process that exited
    /// therefore only ends the wait once the socket has had a grace period to appear without it.
    /// </remarks>
    public static RawAutomationClient Connect(Process process, int port, StringBuilder output)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(output);

        using var startupSource = new CancellationTokenSource(StartupDeadline);
        using var graceSource = new CancellationTokenSource();
        bool graceStarted = false;

        // Both deadlines are the sources' own: startupSource bounds the wait for the socket and
        // graceSource starts the moment the process is first seen to have gone. The pause between
        // attempts is a wait on startupSource's handle, so a slow runner waits longer rather than
        // failing (dev-docs/TESTING-RUNBOOK.md, "Deterministic tests").
        while (!startupSource.IsCancellationRequested)
        {
            try
            {
                return RawAutomationClient.Connect(port);
            }
            catch (SocketException)
            {
                // Either the sample is still being built, or it is up and not there yet.
            }

            if (process.HasExited)
            {
                if (!graceStarted)
                {
                    graceStarted = true;
                    graceSource.CancelAfter(ExitGrace);
                }
                else if (graceSource.IsCancellationRequested)
                {
                    throw new InvalidOperationException(
                        $"The demo exited with code {process.ExitCode} and nothing was listening on "
                        + $"127.0.0.1:{port} fifteen seconds later."
                        + $"{Environment.NewLine}{Text(output)}");
                }
            }

            startupSource.Token.WaitHandle.WaitOne(RetryInterval);
        }

        throw new TimeoutException(
            $"Nothing accepted a connection on 127.0.0.1:{port} within {StartupDeadline}."
            + $"{Environment.NewLine}{Text(output)}");
    }

    /// <summary>
    /// Waits until the sample answers anything at all, which is what says the harness is up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The socket is up before the window tree is, and on a cold runner the process may still be
    /// building the sample's sixty-page UI, decoding its images and initialising fonts when the client
    /// connects. Every command a script drives is answered on the connection's own thread, so the wait
    /// is not for the UI - it is for the process itself to be scheduled and warm enough to read a line.
    /// A first request that arrives at the worst possible moment is a fact about the runner, not about
    /// the server, and a test that calls it a server failure is a test that fails for the machine.
    /// </para>
    /// <para>
    /// <c>ping</c> is the probe because it needs nothing from the application: no window, no UI thread,
    /// no accessors. Once it is answered, a later request that times out is a statement about the
    /// server, which is what the rest of the test asserts.
    /// </para>
    /// <para>
    /// This uses a connection of its own and the caller throws it away, because a probe that had to be
    /// retried leaves a reply in flight and the real test's first read would take it.
    /// </para>
    /// </remarks>
    public static void WaitUntilAnswering(RawAutomationClient probe, Process process, StringBuilder output)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(output);

        using var timeoutSource = new CancellationTokenSource(AnsweringDeadline);
        string last = "no attempt was made";

        // The pause between attempts is a wait on the deadline's own handle, so this is a bounded
        // retry whose bound is a hang guard rather than a threshold.
        while (!timeoutSource.IsCancellationRequested)
        {
            try
            {
                using JsonDocument reply = ProtocolHarness.Json(probe.Send("""{"id":"ready","cmd":"ping"}"""));

                if (reply.RootElement.TryGetProperty("result", out JsonElement result)
                    && result.TryGetProperty("pong", out _))
                {
                    return;
                }

                last = "the sample answered something that is not a pong";
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                last = ex.Message;
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"The demo exited with code {process.ExitCode} before it answered a request. "
                    + $"The last attempt said: {last}{Environment.NewLine}{Text(output)}");
            }

            timeoutSource.Token.WaitHandle.WaitOne(RetryInterval);
        }

        throw new TimeoutException(
            $"The sample listened and accepted a connection, but answered nothing within {AnsweringDeadline}. "
            + $"The last attempt said: {last}{Environment.NewLine}{Text(output)}");
    }

    /// <summary>
    /// Connects to the sample, waits until it answers, and returns a connection for the test itself.
    /// </summary>
    /// <remarks>
    /// Two connections on purpose: the wait retries, and a retried request leaves its reply in flight,
    /// so the connection the test then uses is one that has never had an unanswered request on it.
    /// </remarks>
    public static RawAutomationClient ConnectAnswering(Process process, int port, StringBuilder output)
    {
        using (RawAutomationClient probe = Connect(process, port, output))
        {
            WaitUntilAnswering(probe, process, output);
        }

        return Connect(process, port, output);
    }

    /// <summary>
    /// Waits briefly for a process that is exiting to finish writing what it has to say.
    /// </summary>
    /// <remarks>
    /// A failure is often the moment the sample crashed or stopped, and its last line - the exception it
    /// died of - is read asynchronously. Capturing the output the instant the test notices a closed
    /// socket can therefore miss exactly the line that explains why.
    /// </remarks>
    public static void Flush(Process process, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(process);

        try
        {
            if (process.HasExited || process.WaitForExit(timeout))
            {
                // The overload without a timeout waits for the redirected streams to be drained.
                process.WaitForExit();
            }
        }
        catch (InvalidOperationException)
        {
            // Not started, or already cleaned up; there is nothing left to read.
        }
    }

    /// <summary>Kills the process if it is still running, and waits for it.</summary>
    public static void Kill(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit(10000);
        }
        catch (InvalidOperationException)
        {
            // It exited between the check and the kill, which is the outcome this wanted anyway.
        }
    }

    /// <summary>The socket the demo bound, as a client connects to it.</summary>
    private static void Append(StringBuilder output, string? line)
    {
        if (line is null)
        {
            return;
        }

        // Timestamped, because the ordering of these lines is the diagnosis. "listening", "client
        // connected" and no answer is one failure when the connect was a second before the timeout and
        // a different one when the client closed immediately after it, and the raw lines look alike.
        lock (output)
        {
            // wall-clock-exempt: this only stamps a line of the sample's own output for a human
            // reading a failure - nothing asserts on the value, and real times are the diagnosis.
            output.Append(DateTime.UtcNow.ToString("HH:mm:ss.fff")).Append(' ').AppendLine(line);
        }
    }

    private static string Text(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString();
        }
    }

    /// <summary>Everything the sample wrote so far, for a failure message.</summary>
    public static string Output(StringBuilder output) => Text(output);

    /// <summary>
    /// What the sample's process is doing now: still running, or the code it exited with.
    /// </summary>
    /// <remarks>
    /// A run whose socket answered nothing has two very different causes - the application is alive and
    /// silent, or it exited while the client was connected - and the captured output says neither. This
    /// is the line that does.
    /// </remarks>
    public static string Describe(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);

        try
        {
            return process.HasExited
                ? $"the sample exited with code {process.ExitCode}"
                : "the sample is still running";
        }
        catch (InvalidOperationException)
        {
            return "the sample's process is not attached";
        }
    }
}
