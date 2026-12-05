using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The end-to-end proof: the sample application, started from the command line with
/// <c>--automation</c>, driven over a real socket.
/// </summary>
/// <remarks>
/// <para>
/// Everything else in this suite uses a headless application that never enters a message loop, which
/// is what makes the protocol cases cheap and deterministic - and also what means none of them
/// proves the feature works in an application. This one does: it spawns the real demo, waits for the
/// socket, and round-trips <c>hello</c> -&gt; <c>app</c> -&gt; <c>sync</c> before disconnecting.
/// <c>sync</c> in particular cannot be faked: it needs a window, a message loop and a frame that
/// really painted.
/// </para>
/// <para>
/// <b>Windows only, and deliberately not in the filtered CI matrix.</b> The demo is a windowed
/// application on every platform, and this test opens a real window on the machine running it. The
/// hosted Linux runners have no display at all, macOS needs the workload and an app bundle, and the
/// Windows runners have no interactive desktop - which is why every other suite in this repository
/// goes through the headless backend. Run it with the category filter off:
/// <c>dotnet test tests/features/Kolvir.Feature.Automation.Tests</c> on a Windows desktop runs it; the
/// matrix that excludes <c>Platform.Win32</c> does not.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
[TestCategory("Platform.Win32")]
public sealed class DemoAutomationSessionTests
{
    [TestMethod]
    public void TheDemoAnswersHelloAppAndSyncOverARealSocket()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The demo is spawned as a windowed application, so this test runs on Windows only.");
        }

        string? project = FindDemoProject();

        if (project is null)
        {
            Assert.Inconclusive("The repository root was not found above the test binaries.");
        }

        int port = FreePort();
        var output = new StringBuilder();

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(project)!,
        };

        start.ArgumentList.Add("run");
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("--");
        start.ArgumentList.Add("--automation");
        start.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));

        using var process = new Process { StartInfo = start };

        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            using RawAutomationClient client = Connect(process, port, output);

            using (JsonDocument hello = ProtocolHarness.Json(client.Send("""{"id":"hello","cmd":"hello"}""")))
            {
                JsonElement result = hello.RootElement.GetProperty("result");

                Assert.AreEqual("hello", hello.RootElement.GetProperty("id").GetString(), "the id is echoed");
                Assert.AreEqual(AutomationProtocol.Version, result.GetProperty("protocol").GetInt32());
                Assert.AreEqual("Kolvir", result.GetProperty("application").GetString());
                Assert.AreEqual("virtual", result.GetProperty("defaultMode").GetString());
                Assert.IsFalse(result.GetProperty("authenticationRequired").GetBoolean());

                string[] capabilities = result.GetProperty("capabilities")
                    .EnumerateArray()
                    .Select(element => element.GetString()!)
                    .ToArray();

                CollectionAssert.Contains(capabilities, "hello");
                CollectionAssert.Contains(capabilities, "app");
                CollectionAssert.Contains(capabilities, "sync");
            }

            using (JsonDocument app = ProtocolHarness.Json(client.Send("""{"id":2,"cmd":"app"}""")))
            {
                JsonElement result = app.RootElement.GetProperty("result");

                Assert.IsTrue(
                    result.GetProperty("processId").GetInt32() > 0,
                    "the process answering reports its own id - `dotnet run` starts the demo as its child");
                Assert.AreEqual("Kolvir", result.GetProperty("name").GetString());
                Assert.IsTrue(result.GetProperty("privateBytes").GetInt64() > 0);
                Assert.IsTrue(result.GetProperty("workingSetBytes").GetInt64() > 0);
                StringAssert.Contains(result.GetProperty("backend").GetString(), "Win32");
                Assert.IsTrue(
                    result.GetProperty("screens").GetArrayLength() >= 1,
                    "a desktop has at least one display to report");
            }

            using (JsonDocument sync = ProtocolHarness.Json(client.Send("""{"id":3,"cmd":"sync","timeoutMs":20000}""")))
            {
                JsonElement result = sync.RootElement.GetProperty("result");

                Assert.IsTrue(
                    result.GetProperty("frame").GetInt64() >= 1,
                    "sync settles on a frame the demo really painted");
                Assert.IsFalse(
                    result.TryGetProperty("forced", out _),
                    "a visible window paints for itself, so this was not a forced frame and must not claim one");
            }
        }
        catch (Exception ex)
        {
            Assert.Fail($"{ex.Message}{Environment.NewLine}demo output:{Environment.NewLine}{Text(output)}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit(10000);
        }
    }

    private static RawAutomationClient Connect(Process process, int port, StringBuilder output)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);

        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"The demo exited with code {process.ExitCode} before its automation socket came up.");
            }

            try
            {
                return RawAutomationClient.Connect(port);
            }
            catch (SocketException)
            {
                // The build may still be running, or the window may not be up yet.
            }

            Thread.Sleep(250);
        }

        throw new TimeoutException(
            $"Nothing accepted a connection on 127.0.0.1:{port} within five minutes.{Environment.NewLine}{Text(output)}");
    }

    /// <summary>A port nothing is listening on, so the demo can be told which one to bind.</summary>
    private static int FreePort()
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

    private static string? FindDemoProject()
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

    private static void Append(StringBuilder output, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (output)
        {
            output.AppendLine(line);
        }
    }

    private static string Text(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString();
        }
    }
}
