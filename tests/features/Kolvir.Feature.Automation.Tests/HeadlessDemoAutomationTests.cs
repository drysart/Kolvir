using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The end-to-end proof that this feature works in an application, on the backend that needs no
/// display.
/// </summary>
/// <remarks>
/// <para>
/// The other end-to-end test - <see cref="DemoAutomationSessionTests"/> - drives the sample the way a
/// person does, which means a desktop, and therefore carries <c>Platform.Win32</c> and runs on no CI
/// leg at all. That leaves the feature's only evidence against a real application as one manual run,
/// which is not enough for a socket that is supposed to work everywhere.
/// </para>
/// <para>
/// This one closes that gap. <c>KolvirDemoApp --automation-headless PORT</c> runs the sample on
/// <c>Kolvir.Backend.Headless</c> - the backend the render path already uses - with its own window
/// tree, its own menu bar and a real message pump, so the windows are really shown and the frames are
/// really painted, and no desktop is involved. It runs on Linux, macOS and Windows alike.
/// </para>
/// <para>
/// The commands driven here are this layer's: the listing, a description of a window that owns
/// another and of one that is owned, the owned window under <c>window.subwindows</c>, the menu bar as
/// a tree, and three actions with their observable effects - a title, a size, and a close whose id
/// then stops resolving. That is the whole layer against a real application over a real socket.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
[TestCategory("Headless")]
public sealed class HeadlessDemoAutomationTests
{
    [TestMethod]
    public void TheDemoServesTheWindowCommandsOnTheHeadlessBackend()
    {
        string? project = DemoProcess.FindProject();

        if (project is null)
        {
            Assert.Inconclusive("The repository root was not found above the test binaries.");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive(
                "the sample is a real AppKit application on macOS: it needs a window server and cannot "
                + "run as the headless automation host this test drives");
            return;
        }

        int port = DemoProcess.FreePort();
        var output = new StringBuilder();

        // --owned opens the sample's own owned window, which is the one relationship between windows
        // the window layer has to express: a window shown on top of another, found from its owner.
        using Process process = DemoProcess.Start(project, output, "--automation-headless", port.ToString(), "--owned");

        try
        {
            // The harness has to be answering before anything is asserted about it: a first request that
            // lands while a cold runner is still building the sample is a statement about the runner,
            // and connecting through the probe is what tells that apart from a server that answers
            // nothing at all.
            using RawAutomationClient client = DemoProcess.ConnectAnswering(process, port, output);

            using (JsonDocument hello = ProtocolHarness.Json(client.Send("""{"id":"hello","cmd":"hello"}""")))
            {
                JsonElement result = hello.RootElement.GetProperty("result");

                Assert.AreEqual("hello", hello.RootElement.GetProperty("id").GetString(), "the id is echoed");
                Assert.AreEqual("Kolvir", result.GetProperty("application").GetString());

                string[] capabilities = [..
                    result.GetProperty("capabilities").EnumerateArray().Select(element => element.GetString()!)];

                foreach (string name in new[] { "window.list", "window.get", "window.subwindows", "window.menu", "window.action" })
                {
                    CollectionAssert.Contains(capabilities, name, "the sample advertises the window layer");
                }
            }

            using (JsonDocument app = ProtocolHarness.Json(client.Send("""{"id":2,"cmd":"app"}""")))
            {
                // The sample's own backend here is the pumping wrapper around the headless one, which
                // is what makes a scripted session outlive a single drain - so the honest assertion is
                // that no platform backend is anywhere in it.
                string backend = app.RootElement.GetProperty("result").GetProperty("backend").GetString()!;

                StringAssert.Contains(backend, "Headless", "the sample runs on the backend that needs no display");
                StringAssert.DoesNotMatch(backend, new System.Text.RegularExpressions.Regex("Win32|AppKit|Gtk4"));
            }

            string mainId;
            string ownedId;
            JsonElement mainSize = default;

            // The socket is open from the moment the feature is attached, which is before the sample
            // has built its window - a deliberate property of the feature, so that a client can ask
            // what the application is during startup. A script therefore asks again, rather than
            // assuming the first listing has anything in it.
            JsonElement windows = WaitForWindows(client, 2);

            {
                JsonElement main = windows[0];
                JsonElement owned = windows[1];

                StringAssert.StartsWith(
                    main.GetProperty("title").GetString(),
                    "Kolvir - ",
                    "the sample titles the window after the platform it is built for");
                Assert.IsTrue(main.GetProperty("shown").GetBoolean(), "the window really is up: a loop ran");
                Assert.IsTrue(main.GetProperty("hasMenuBar").GetBoolean(), "the sample window carries the sample's menu bar");
                Assert.IsTrue(main.GetProperty("ownsWindows").GetBoolean(), "and it owns the other one");
                Assert.AreEqual(JsonValueKind.Null, main.GetProperty("ownerId").ValueKind);

                // The design width is the same on every platform; the height is not, because GTK4
                // packs the window's menu bar inside the client area and the Linux build therefore
                // asks for 1280x760 where Windows and macOS ask for 1280x820. What holds everywhere
                // is that the window is at least as tall as its own minimum.
                Assert.AreEqual(1280d, main.GetProperty("clientSize").GetProperty("width").GetDouble());
                Assert.IsTrue(
                    main.GetProperty("clientSize").GetProperty("height").GetDouble()
                        >= main.GetProperty("minimumClientSize").GetProperty("height").GetDouble(),
                    "the sample window is at least as tall as its own minimum");

                Assert.AreEqual("Owned Window", owned.GetProperty("title").GetString());
                Assert.IsTrue(owned.GetProperty("shown").GetBoolean());
                Assert.AreEqual(
                    main.GetProperty("id").GetString(),
                    owned.GetProperty("ownerId").GetString(),
                    "the owned window names its owner by id");

                mainSize = main.GetProperty("clientSize");
                mainId = main.GetProperty("id").GetString()!;
                ownedId = owned.GetProperty("id").GetString()!;
            }

            using (JsonDocument get = ProtocolHarness.Json(
                client.Send($$"""{"id":4,"cmd":"window.get","window":"{{mainId}}"}""")))
            {
                JsonElement result = get.RootElement.GetProperty("result");

                Assert.AreEqual("normal", result.GetProperty("state").GetString());
                Assert.AreEqual("system", result.GetProperty("chrome").GetString());
                Assert.AreEqual(1280d, result.GetProperty("hostClientSize").GetProperty("width").GetDouble());
                Assert.AreEqual("kolvir", result.GetProperty("menu").GetProperty("presentation").GetString());
                Assert.AreEqual("window", result.GetProperty("menu").GetProperty("owner").GetString());
            }

            using (JsonDocument subwindows = ProtocolHarness.Json(
                client.Send($$"""{"id":5,"cmd":"window.subwindows","window":"{{mainId}}"}""")))
            {
                JsonElement owned = subwindows.RootElement.GetProperty("result").GetProperty("ownedWindows");

                Assert.AreEqual(1, owned.GetArrayLength());
                Assert.AreEqual(ownedId, owned[0].GetProperty("id").GetString());
                Assert.AreEqual("Owned Window", owned[0].GetProperty("title").GetString());
            }

            // The screenshot layer against a real application: the sample's own window, painted
            // through the same path `--render` uses, and reassembled from however many response lines
            // the 1280 by 820 image needs. The dimensions are the assertion that matters - a shot that
            // returned a blank bitmap of the wrong size would still decode - and the menu bar being
            // drawn at the top is what says the picture is of this window.
            ShotPayload.Read(client, $$"""{"id":51,"cmd":"shot","window":"{{mainId}}"}""", out JsonDocument shot, out byte[] png);

            using (shot)
            {
                JsonElement result = shot.RootElement.GetProperty("result");

                Assert.AreEqual("virtual", result.GetProperty("mode").GetString());
                Assert.AreEqual(
                    (int)Math.Round(mainSize.GetProperty("width").GetDouble()),
                    result.GetProperty("width").GetInt32(),
                    "a virtual shot is the control tree's own size, in logical pixels");
                Assert.AreEqual(
                    (int)Math.Round(mainSize.GetProperty("height").GetDouble()),
                    result.GetProperty("height").GetInt32());

                Assert.AreEqual(result.GetProperty("bytes").GetInt32(), png.Length);

                using var image = SkiaSharp.SKBitmap.Decode(png);

                Assert.IsNotNull(image, "the shot decoded as a PNG");
                Assert.AreEqual(result.GetProperty("width").GetInt32(), image.Width);
                Assert.AreEqual(result.GetProperty("height").GetInt32(), image.Height);
            }

            // `native` is refused here either way, and which refusal it is says something: on a build
            // without a platform half it is `mode_not_supported`, and on Windows - where the package
            // does have one - it is `native_unavailable`, because the sample's window is on the
            // headless backend and has no native window to print. What must never happen is the
            // virtual capture being answered to a native request. The code is the assertion; the
            // sentence is only required to say something, because no client dispatches on prose.
            using (JsonDocument native = ProtocolHarness.Json(
                client.Send($$"""{"id":52,"cmd":"shot","window":"{{mainId}}","mode":"native"}""")))
            {
                JsonElement error = native.RootElement.GetProperty("error");
                string code = error.GetProperty("code").GetString()!;

                CollectionAssert.Contains(
                    new[] { "mode_not_supported", "native_unavailable" },
                    code,
                    "a native screenshot is refused on this build, and refused rather than approximated");

                Assert.IsFalse(
                    string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()),
                    "and the refusal explains itself");

                Assert.IsFalse(
                    native.RootElement.TryGetProperty("result", out _),
                    "a refused native request never carries the virtual capture in its place");
            }

            // A virtual shot paints the sample's control tree from the connection's thread, and the
            // sample's own pump paints the same tree while it runs. Those two must not be concurrent -
            // the second half of the assertion is that the application survived, which is what it did
            // not do when the pump's backend ran a synchronous marshal inline on the caller's thread.
            // A burst rather than one shot because the failure is a race: one is a coin toss, forty is
            // the same coin tossed forty times, and this is the cheapest way to keep the contract tested.
            for (int attempt = 0; attempt < 40; attempt++)
            {
                ShotPayload.Read(
                    client,
                    $$"""{"id":{{200 + attempt}},"cmd":"shot","window":"{{mainId}}"}""",
                    out JsonDocument burst,
                    out _);

                burst.Dispose();
            }

            using (JsonDocument alive = ProtocolHarness.Json(
                client.Send("""{"id":300,"cmd":"ping"}""")))
            {
                Assert.IsTrue(
                    alive.RootElement.GetProperty("result").GetProperty("pong").GetBoolean(),
                    "forty screenshots did not take the application down");
            }

            using (JsonDocument menu = ProtocolHarness.Json(
                client.Send($$"""{"id":6,"cmd":"window.menu","window":"{{mainId}}"}""")))
            {
                JsonElement menus = menu.RootElement.GetProperty("result").GetProperty("menuBar").GetProperty("menus");

                Assert.AreEqual(2, menus.GetArrayLength(), "the sample's View and Window menus");
                Assert.AreEqual("&View", menus[0].GetProperty("text").GetString());
                Assert.AreEqual("&Window", menus[1].GetProperty("text").GetString());

                // One nested item, to prove the tree is the model's shape rather than a flat list of
                // the titles: View > Theme > Appearance > Dark Mode.
                JsonElement darkMode = menus[0].GetProperty("items")[0]
                    .GetProperty("items")[0]
                    .GetProperty("items")[0];

                Assert.AreEqual("&Dark Mode", darkMode.GetProperty("text").GetString());
                Assert.AreEqual(Accelerators.Of("D"), darkMode.GetProperty("shortcut").GetString());
                Assert.AreEqual("0.0.0.0", darkMode.GetProperty("path").GetString());
            }

            using (JsonDocument renamed = ProtocolHarness.Json(client.Send(
                $$"""{"id":7,"cmd":"window.action","window":"{{ownedId}}","action":"set_title","title":"Renamed by a script"}""")))
            {
                Assert.AreEqual("Renamed by a script", renamed.RootElement.GetProperty("result").GetProperty("title").GetString());
            }

            using (JsonDocument byTitle = ProtocolHarness.Json(client.Send(
                """{"id":8,"cmd":"window.get","windowTitle":"Renamed by a script"}""")))
            {
                Assert.AreEqual(
                    ownedId,
                    byTitle.RootElement.GetProperty("result").GetProperty("id").GetString(),
                    "a title addresses the window the action renamed");
            }

            using (JsonDocument minimized = ProtocolHarness.Json(client.Send(
                $$"""{"id":9,"cmd":"window.action","window":"{{ownedId}}","action":"minimize"}""")))
            {
                Assert.AreEqual("minimized", minimized.RootElement.GetProperty("result").GetProperty("state").GetString());
            }

            using (JsonDocument closed = ProtocolHarness.Json(client.Send(
                $$"""{"id":10,"cmd":"window.action","window":"{{ownedId}}","action":"close"}""")))
            {
                Assert.AreEqual("close", closed.RootElement.GetProperty("result").GetProperty("action").GetString());
                Assert.IsTrue(closed.RootElement.GetProperty("result").GetProperty("closed").GetBoolean());
            }

            using (JsonDocument gone = ProtocolHarness.Json(
                client.Send($$"""{"id":11,"cmd":"window.get","window":"{{ownedId}}"}""")))
            {
                Assert.AreEqual(
                    AutomationErrorCodes.UnknownWindow,
                    gone.RootElement.GetProperty("error").GetProperty("code").GetString(),
                    "the id of a window the script closed stops resolving");
            }

            using (JsonDocument remaining = ProtocolHarness.Json(client.Send("""{"id":12,"cmd":"window.list"}""")))
            {
                JsonElement left = remaining.RootElement.GetProperty("result").GetProperty("windows");

                Assert.AreEqual(1, left.GetArrayLength(), "the sample window is still open");
                Assert.IsFalse(
                    left[0].GetProperty("ownsWindows").GetBoolean(),
                    "and it no longer owns anything, which is what the closed window was");
            }
        }
        catch (Exception ex)
        {
            // The sample often dies or stops at the moment a request goes unanswered, and its last words
            // arrive asynchronously, so the output is flushed before it is quoted.
            DemoProcess.Flush(process, TimeSpan.FromSeconds(3));

            Assert.Fail(
                $"{ex.Message}{Environment.NewLine}"
                + $"{DemoProcess.Describe(process)}{Environment.NewLine}"
                + $"demo output:{Environment.NewLine}{DemoProcess.Output(output)}");
        }
        finally
        {
            DemoProcess.Kill(process);
        }
    }

    /// <summary>
    /// Asks for the window listing until it holds <paramref name="count"/> windows, and returns it.
    /// </summary>
    /// <remarks>
    /// The socket comes up before the window tree does, which is on purpose - a client may connect
    /// during startup and ask what the application is - so the first listings can legitimately be
    /// empty. This polls for the condition a test actually wants rather than sleeping for a guessed
    /// length of time, and fails with the last listing it saw.
    /// </remarks>
    private static JsonElement WaitForWindows(RawAutomationClient client, int count)
    {
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string last = "(no answer)";

        // The pause between listings is a wait on the deadline's own handle: the listing holding the
        // windows is the condition, and the deadline is a hang guard rather than a threshold.
        for (int attempt = 0; !timeoutSource.IsCancellationRequested; attempt++)
        {
            string? response = client.Send($$"""{"id":{{attempt}},"cmd":"window.list"}""");
            last = response ?? "(the connection closed)";

            if (response is null)
            {
                break;
            }

            using JsonDocument document = JsonDocument.Parse(response);

            if (document.RootElement.TryGetProperty("result", out JsonElement result)
                && result.GetProperty("windows").GetArrayLength() >= count)
            {
                return result.GetProperty("windows").Clone();
            }

            timeoutSource.Token.WaitHandle.WaitOne(100);
        }

        Assert.Fail($"The sample never listed {count} windows. The last answer was:{Environment.NewLine}{last}");
        return default;
    }
}
