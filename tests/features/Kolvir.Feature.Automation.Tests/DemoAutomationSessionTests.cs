using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SkiaSharp;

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
            using RawAutomationClient client = DemoProcess.ConnectAnswering(process, port, output);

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

    /// <summary>
    /// The native half of layer 4, driven against the real windowed sample.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the only place <c>SendInput</c> and <c>PrintWindow</c> are exercised by the suite, because
    /// they only exist in the package's <c>net10.0-windows</c> build and the suite itself targets
    /// <c>net10.0</c>. It drives the demo over a socket rather than referring to any type, so what it
    /// proves is what a script would get.
    /// </para>
    /// <para>
    /// <b>A capture is asserted; a delivered click is reported.</b> <c>PrintWindow</c> needs a window and
    /// nothing else, so a real capture of a real window is a hard assertion. <c>SendInput</c> needs an
    /// input desktop that is attached and interactive, and an RDP session at a logon screen or a locked
    /// workstation silently drops the events - so a refusal there is reported as inconclusive with the
    /// server's own message rather than turned into a failure the machine cannot help. Everything either
    /// way is driven through the protocol, so the refusal's text is part of what is checked.
    /// </para>
    /// </remarks>
    [TestMethod]
    public void TheDemoTakesANativeCaptureAndReportsAMixedModeWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Native input and screenshots are the Windows half of this layer.");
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

        using Process process = DemoProcess.Start(
            project,
            output,
            "--automation",
            port.ToString(),
            "--automation-mode",
            "native");

        try
        {
            using RawAutomationClient client = DemoProcess.ConnectAnswering(process, port, output);

            using (JsonDocument hello = ProtocolHarness.Json(client.Send("""{"id":"hello","cmd":"hello"}""")))
            {
                JsonElement result = hello.RootElement.GetProperty("result");

                Assert.AreEqual("native", result.GetProperty("defaultMode").GetString());

                JsonElement modes = result.GetProperty("modes");
                string[] available = [.. modes.GetProperty("available").EnumerateArray().Select(e => e.GetString()!)];

                CollectionAssert.Contains(
                    available,
                    "native",
                    "a Windows build says so before a script has to try it");
                Assert.IsTrue(modes.GetProperty("native").GetProperty("available").GetBoolean());
                StringAssert.Contains(
                    modes.GetProperty("native").GetProperty("mechanism").GetString(),
                    "SendInput",
                    "and names the facility it will use");
            }

            client.Send("""{"id":2,"cmd":"window.list"}""");

            double width;
            double height;
            double scale;

            // The socket is open from the moment the feature is attached, which is before the sample
            // has shown its window, so the first listing can be empty. A script asks again.
            string windowId = WaitForAWindow(client);

            using (JsonDocument window = ProtocolHarness.Json(
                client.Send($$"""{"id":3,"cmd":"window.get","window":"{{windowId}}"}""")))
            {
                JsonElement result = window.RootElement.GetProperty("result");

                width = result.GetProperty("clientSize").GetProperty("width").GetDouble();
                height = result.GetProperty("clientSize").GetProperty("height").GetDouble();
                scale = result.GetProperty("scaleFactor").GetDouble();

                Assert.IsTrue(result.GetProperty("shown").GetBoolean(), "the demo's window is really up");
            }

            ShotPayload.Read(
                client,
                $$"""{"id":4,"cmd":"shot","window":"{{windowId}}","mode":"native"}""",
                out JsonDocument shot,
                out byte[] png);

            using (shot)
            {
                JsonElement result = shot.RootElement.GetProperty("result");

                Assert.AreEqual("native", result.GetProperty("mode").GetString());
                Assert.AreEqual(
                    (int)Math.Round(width * scale),
                    result.GetProperty("width").GetInt32(),
                    "a native shot is the client area in physical pixels");

                Assert.AreEqual(
                    result.GetProperty("bytes").GetInt32(),
                    png.Length,
                    "the payload the slices add up to is the size the header said");

                using var image = SKBitmap.Decode(png);

                Assert.IsNotNull(image, "the capture decoded as a PNG");
                Assert.AreEqual((int)Math.Round(width * scale), image.Width);
                Assert.AreEqual((int)Math.Round(height * scale), image.Height);

                // A PrintWindow of a swap-chain window returns the frame, and a capture that returned the
                // class brush instead would be one flat colour. So "more than one colour" is the assertion
                // that separates a picture from a blank.
                SKColor first = image.GetPixel(0, 0);
                bool varied = false;

                for (int y = 0; y < image.Height && !varied; y += 7)
                {
                    for (int x = 0; x < image.Width; x += 7)
                    {
                        if (image.GetPixel(x, y) != first)
                        {
                            varied = true;
                            break;
                        }
                    }
                }

                Assert.IsTrue(varied, "the capture has content in it rather than the class brush");
            }

            string? refusal = null;

            using (JsonDocument move = ProtocolHarness.Json(
                client.Send($$"""{"id":5,"cmd":"input","action":"move","window":"{{windowId}}","x":40,"y":40,"mode":"native"}""")))
            {
                if (move.RootElement.TryGetProperty("error", out JsonElement error))
                {
                    refusal = error.GetProperty("message").GetString();
                    Assert.AreEqual("native_unavailable", error.GetProperty("code").GetString());
                }
                else
                {
                    JsonElement result = move.RootElement.GetProperty("result");

                    Assert.AreEqual("native", result.GetProperty("mode").GetString());
                    Assert.IsTrue(
                        result.GetProperty("screen").GetProperty("x").GetInt32() > 0,
                        "the reply reports the physical screen point the platform was told to move to");
                }
            }

            // A virtual move into the same window, which is what makes the window a mixed one. That is
            // reported whether or not the pointer could really be moved: it is a fact about what this
            // window's interactions have consisted of.
            client.Send($$"""{"id":6,"cmd":"input","action":"move","window":"{{windowId}}","x":60,"y":60,"mode":"virtual"}""");

            using (JsonDocument after = ProtocolHarness.Json(client.Send($$"""{"id":7,"cmd":"window.get","window":"{{windowId}}"}""")))
            {
                JsonElement desync = after.RootElement.GetProperty("result").GetProperty("desync");

                Assert.IsTrue(
                    desync.GetProperty("mixed").GetBoolean(),
                    "the window was driven in both modes, and the server says so instead of leaving it to a screenshot");

                string[] modes = [.. desync.GetProperty("modes").EnumerateArray().Select(e => e.GetString()!)];

                CollectionAssert.Contains(modes, "virtual");
            }

            if (refusal is not null)
            {
                Assert.Inconclusive(
                    "PrintWindow captured the window, but SendInput was refused on this desktop: " + refusal);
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

    /// <summary>The id of the first window the sample eventually shows, waiting for it to exist.</summary>
    /// <remarks>
    /// The listener binds during startup, before the sample has shown a window - a deliberate property
    /// of the feature, so a client can ask what the application is during startup. A script therefore
    /// asks again rather than assuming the first listing has anything in it.
    /// </remarks>
    private static string WaitForAWindow(RawAutomationClient client)
    {
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // The pause between listings is a wait on the deadline's own handle: the listing is the
        // condition, and the deadline is a hang guard rather than a threshold.
        while (!timeoutSource.IsCancellationRequested)
        {
            using JsonDocument listing = ProtocolHarness.Json(client.Send("""{"id":"list","cmd":"window.list"}"""));

            if (listing.RootElement.TryGetProperty("result", out JsonElement result)
                && result.GetProperty("windows").GetArrayLength() > 0)
            {
                return result.GetProperty("windows")[0].GetProperty("id").GetString()!;
            }

            timeoutSource.Token.WaitHandle.WaitOne(100);
        }

        throw new TimeoutException("The demo never showed a window.");
    }
}
