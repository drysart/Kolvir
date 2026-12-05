using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// <c>native</c> input and screenshots on macOS, end to end against the real windowed sample.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the macOS half's only real evidence, and it is not CI's.</b> Posting a <c>CGEvent</c> needs a
/// logged-in desktop session and the Accessibility grant, and capturing a window needs the Screen
/// Recording grant; a hosted runner has neither the session nor the grants and cannot be given them. So
/// the test carries <c>Platform.AppKit</c>, which the matrix filters out exactly as it filters
/// <c>Platform.Win32</c> for the Windows counterpart - and on a machine that cannot run it, it is
/// <b>inconclusive with the reason in the output</b>, never green by doing nothing.
/// </para>
/// <para>
/// It asserts the application's own behaviour rather than the platform's return values: the capture is
/// decoded and checked for the client area's size and for a picture rather than an empty frame, and the
/// pointer is proved by the arithmetic between two replies - the distance between two screen points is
/// the distance between the two client points at the display's scale - which is true wherever the window
/// happens to be, so the test does not pin the window's position.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
[TestCategory("Platform.AppKit")]
public sealed class MacNativeSessionTests
{
    [TestMethod]
    public void ANativeCaptureAndPointerAgainstTheRealWindow()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive(
                "This test drives a real AppKit window, so it runs only on macOS. It carries "
                + "Platform.AppKit, which the CI matrix filters out on every leg, and it is the check to "
                + "run on a Mac after touching the macOS half, with that filter removed.");
            return;
        }

        string? project = DemoProcess.FindProject();

        if (project is null)
        {
            Assert.Inconclusive("The repository root was not found above the test binaries.");
            return;
        }

        var output = new StringBuilder();
        int port = DemoProcess.FreePort();
        Process? process = null;

        try
        {
            if (!DemoProcess.Build(project, output))
            {
                Assert.Fail(
                    "The sample would not build, so there is nothing to drive."
                    + $"{Environment.NewLine}{DemoProcess.Output(output)}");
                return;
            }

            // The launch profile, because a plain `dotnet run` on macOS exits having drawn nothing:
            // dev-docs/MACOS-TESTRUN.md has the trap.
            process = DemoProcess.StartWithProfile(project, output, "mac", "--automation", port.ToString());

            using RawAutomationClient client = DemoProcess.ConnectAnswering(process, port, output);

            ModeReplies.Modes modes = ModeReplies.Read(client.Send("""{"id":"hello","cmd":"hello"}"""));

            Assert.AreEqual("macos", modes.Platform, "the platform half reports the platform it is on");

            if (!modes.Native)
            {
                Assert.Inconclusive(
                    "Native is not available on this Mac, so nothing can be posted or captured. A person "
                    + $"has to grant the permission and relaunch. hello says: {modes.Reason}");
                return;
            }

            // The listener binds during startup, before the sample has shown its window, so the first
            // listing can legitimately be empty; a script asks again.
            string window = WaitForAWindow(client);

            using JsonDocument detail = ProtocolHarness.Json(
                client.Send($$"""{"id":2,"cmd":"window.get","window":"{{window}}"}"""));

            JsonElement result = detail.RootElement.GetProperty("result");
            float scale = result.GetProperty("scaleFactor").GetSingle();
            int clientWidth = result.GetProperty("clientSize").GetProperty("width").GetInt32();
            int clientHeight = result.GetProperty("clientSize").GetProperty("height").GetInt32();

            Assert.IsTrue(scale > 0f, "a window on a display has a scale");

            // The capture: the client area at the display's own scale, and a picture rather than an empty
            // one. A blank PNG of the right dimensions is exactly what a screenshot exists to rule out.
            ShotPayload.Read(
                client,
                $$"""{"id":3,"cmd":"shot","window":"{{window}}","mode":"native"}""",
                out JsonDocument shot,
                out byte[] png);

            using (shot)
            {
                JsonElement image = shot.RootElement.GetProperty("result");

                Assert.AreEqual("native", image.GetProperty("mode").GetString());
                Assert.AreEqual(
                    (int)MathF.Round(clientWidth * scale),
                    image.GetProperty("width").GetInt32(),
                    "a native shot is the client area in physical pixels");
                Assert.AreEqual((int)MathF.Round(clientHeight * scale), image.GetProperty("height").GetInt32());
                Assert.AreEqual(scale, image.GetProperty("scaleFactor").GetSingle(), 0.001f);
            }

            using SKBitmap bitmap = SKBitmap.Decode(png)
                ?? throw new InvalidOperationException("the capture did not decode as an image");

            Assert.IsTrue(AnyNonZero(bitmap), "the capture is a picture of the window, not an empty frame");

            // The pointer: two native moves, and the arithmetic between them. The offset from a client
            // point to a screen point is where the window is, which this test does not know and does not
            // need; the difference is the two client points at the display's scale, everywhere.
            JsonElement first = Pointer(client, window, 40f, 60f);
            JsonElement second = Pointer(client, window, 140f, 160f);

            Assert.AreEqual(
                100f * scale,
                second.GetProperty("screen").GetProperty("x").GetSingle()
                    - first.GetProperty("screen").GetProperty("x").GetSingle(),
                1f,
                "100 client points across, in the display's pixels");

            Assert.AreEqual(
                100f * scale,
                second.GetProperty("screen").GetProperty("y").GetSingle()
                    - first.GetProperty("screen").GetProperty("y").GetSingle(),
                1f,
                "100 client points down, in the display's pixels");

            // A click is a move, a press and a release, and it lands where the move did.
            using JsonDocument click = ProtocolHarness.Json(
                client.Send(
                    $$"""{"id":6,"cmd":"input","action":"click","window":"{{window}}","x":40,"y":60,"mode":"native"}"""));

            JsonElement clicked = click.RootElement.GetProperty("result");

            Assert.AreEqual("native", clicked.GetProperty("mode").GetString());
            Assert.AreEqual(
                first.GetProperty("screen").GetProperty("x").GetSingle(),
                clicked.GetProperty("screen").GetProperty("x").GetSingle(),
                0.5f,
                "the click landed where the move before it put the pointer");
        }
        catch (Exception ex)
        {
            Assert.Fail($"{ex.Message}{Environment.NewLine}demo output:{Environment.NewLine}{DemoProcess.Output(output)}");
        }
        finally
        {
            if (process is not null)
            {
                DemoProcess.Kill(process);
            }
        }
    }

    /// <summary>The id of the first window the sample eventually shows, waiting for it to exist.</summary>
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

    /// <summary>A native move to a client point, as its reply's <c>result</c>.</summary>
    private static JsonElement Pointer(RawAutomationClient client, string window, float x, float y)
    {
        using JsonDocument reply = ProtocolHarness.Json(
            client.Send(
                $$"""{"id":4,"cmd":"input","action":"move","window":"{{window}}","x":{{x}},"y":{{y}},"mode":"native"}"""));

        return reply.RootElement.GetProperty("result").Clone();
    }

    /// <summary>True when any sampled pixel is opaque, which an empty capture never is.</summary>
    private static bool AnyNonZero(SKBitmap bitmap)
    {
        int stepX = Math.Max(1, bitmap.Width / 16);
        int stepY = Math.Max(1, bitmap.Height / 16);

        for (int y = 0; y < bitmap.Height; y += stepY)
        {
            for (int x = 0; x < bitmap.Width; x += stepX)
            {
                if (bitmap.GetPixel(x, y).Alpha != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
