using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The end-to-end proof against a desktop: the sample application, started from the command line with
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
/// Windows runners have no interactive desktop. What keeps the feature's end-to-end coverage in CI is
/// <see cref="HeadlessDemoAutomationTests"/>, which drives the same sample on the headless backend and
/// runs on all three legs. Run this one with the category filter off:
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
            return;
        }

        string? project = DemoProcess.FindProject();

        if (project is null)
        {
            Assert.Inconclusive("The repository root was not found above the test binaries.");
            return;
        }

        int port = DemoProcess.FreePort();
        var output = new StringBuilder();

        using Process process = DemoProcess.Start(project, output, "--automation", port.ToString());

        try
        {
            using RawAutomationClient client = DemoProcess.Connect(process, port, output);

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
            Assert.Fail($"{ex.Message}{Environment.NewLine}demo output:{Environment.NewLine}{DemoProcess.Output(output)}");
        }
        finally
        {
            DemoProcess.Kill(process);
        }
    }
}
