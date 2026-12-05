using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The <c>shot</c> command: a real PNG, in the unit each mode really paints in, and past the line cap
/// when the image is big enough.
/// </summary>
/// <remarks>
/// <para>
/// The assertions are about pixels rather than about the reply's arithmetic: a window shot has the
/// window's size <em>and</em> carries the colour a control paints, which is only true if the tree was
/// really painted; a control shot has the control's size rather than the window's, which is only true if
/// the canvas was really translated. A test that read <c>width</c> and <c>height</c> alone would pass
/// against a command that returned a blank bitmap of the right dimensions.
/// </para>
/// <para>
/// The large-payload case is driven over a real socket with a 1080p window of noise, because the thing
/// under test is the <em>transport</em>: a flat 1080p window encodes to a few tens of kilobytes and
/// never reaches a continuation at all, which would leave the chunking code untested while the suite
/// reported green.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class ShotCommandTests
{
    private static readonly SKColor Swatch = new(0xFF, 0x00, 0xCC);

    [TestMethod]
    public void AVirtualWindowShotIsTheClientAreaAndCarriesTheControlsColour()
    {
        using var harness = ProtocolHarness.Create();

        Panel panel = SwatchWindow();
        TestWindow.Open(harness, "Shot", panel);

        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"shot","window":"w1"}"""));

        JsonElement result = reply.RootElement.GetProperty("result");

        Assert.AreEqual(320, result.GetProperty("width").GetInt32(), "the window's client width, in logical pixels");
        Assert.AreEqual(240, result.GetProperty("height").GetInt32());
        Assert.AreEqual("png", result.GetProperty("format").GetString());
        Assert.AreEqual("virtual", result.GetProperty("mode").GetString());
        Assert.AreEqual(1d, result.GetProperty("scaleFactor").GetDouble(), "a virtual shot is logical pixels");
        Assert.IsFalse(result.GetProperty("chunked").GetBoolean(), "a flat 320 by 240 window fits on one line");

        using SKBitmap image = Decode(result);

        Assert.AreEqual(320, image.Width);
        Assert.AreEqual(240, image.Height);
        Assert.AreEqual(Swatch, image.GetPixel(90, 70), "the swatch's own colour is at the swatch's centre");
        Assert.AreNotEqual(Swatch, image.GetPixel(300, 230), "and somewhere else is not");
    }

    [TestMethod]
    public void AControlShotIsTheControlsSizeAndItsOwnCoordinates()
    {
        using var harness = ProtocolHarness.Create();

        Panel panel = SwatchWindow();
        TestWindow.Open(harness, "Control", panel);

        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"shot","window":"w1","controlName":"swatch"}"""));

        JsonElement result = reply.RootElement.GetProperty("result");

        Assert.AreEqual(100, result.GetProperty("width").GetInt32(), "the swatch is 100 wide, the window is 320");
        Assert.AreEqual(60, result.GetProperty("height").GetInt32(), "and 60 tall, where the window is 240");

        using SKBitmap image = Decode(result);

        Assert.AreEqual(100, image.Width);
        Assert.AreEqual(60, image.Height);
        Assert.AreEqual(
            Swatch,
            image.GetPixel(50, 30),
            "the control's centre is the middle of the image, because the shot is in its own coordinates");
    }

    [TestMethod]
    public void AShotBiggerThanTheLineCapArrivesAsContinuationsOverASocket()
    {
        using var harness = ServerHarness.Start();

        var noise = new NoiseControl { Dock = DockStyle.Fill };
        var window = new Window("Big", noise) { ClientSize = new SKSize(1920f, 1080f) };

        window.Show();
        TestWindow.Layout(window);

        using RawAutomationClient client = RawAutomationClient.Connect(harness.Port, TimeSpan.FromSeconds(60));

        client.Send("""{"id":0,"cmd":"window.list"}""");

        string header = client.Send("""{"id":1,"cmd":"shot","window":"w1"}""");

        using JsonDocument document = JsonDocument.Parse(header);
        JsonElement result = document.RootElement.GetProperty("result");

        Assert.AreEqual(1920, result.GetProperty("width").GetInt32(), "a real 1080p window");
        Assert.AreEqual(1080, result.GetProperty("height").GetInt32());
        Assert.IsTrue(
            result.GetProperty("chunked").GetBoolean(),
            "1080p of noise is past the 1,048,576-byte line cap, so the reply has to be a continuation");
        Assert.IsTrue(result.GetProperty("chunks").GetInt32() > 1, "more than one slice");

        Assert.IsTrue(
            header.Length < AutomationProtocol.MaxLineLength,
            $"the header line is {header.Length} bytes, which is under the cap");

        var base64 = new StringBuilder(result.GetProperty("data").GetString());
        bool last = result.GetProperty("last").GetBoolean();
        int received = 1;

        while (!last)
        {
            string line = client.Receive(TimeSpan.FromSeconds(60))
                ?? throw new IOException("the connection closed in the middle of a chunked reply");

            Assert.IsTrue(line.Length < AutomationProtocol.MaxLineLength, $"slice {received} is under the cap");

            using JsonDocument chunk = JsonDocument.Parse(line);
            JsonElement slice = chunk.RootElement.GetProperty("result");

            Assert.AreEqual(
                1,
                chunk.RootElement.GetProperty("id").GetInt32(),
                "every slice is a response to the same request, so the id is how a client finds it");

            Assert.AreEqual(received, slice.GetProperty("chunk").GetInt32(), "the slices arrive in order");
            base64.Append(slice.GetProperty("data").GetString());
            last = slice.GetProperty("last").GetBoolean();
            received++;
        }

        Assert.AreEqual(result.GetProperty("chunks").GetInt32(), received, "every slice announced arrived");

        byte[] png = Convert.FromBase64String(base64.ToString());

        Assert.AreEqual(result.GetProperty("bytes").GetInt32(), png.Length, "the reassembled payload is the size the header said");
        Assert.AreEqual(
            result.GetProperty("sha256").GetString(),
            Convert.ToHexStringLower(SHA256.HashData(png)),
            "and it is the bytes the header hashed, which is what proves the reassembly");

        using SKBitmap image = SKBitmap.Decode(png);

        Assert.AreEqual(1920, image.Width);
        Assert.AreEqual(1080, image.Height);
    }

    [TestMethod]
    public void ANativeShotIsRefusedOnThisBuildAndNamesThePlatform()
    {
        using var harness = ProtocolHarness.Create();
        TestWindow.Open(harness, "NativeShot", new Panel());

        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"shot","window":"w1","mode":"native"}"""));

        JsonElement error = reply.RootElement.GetProperty("error");

        Assert.AreEqual("mode_not_supported", error.GetProperty("code").GetString());
        StringAssert.Contains(error.GetProperty("message").GetString(), "native");
    }

    [TestMethod]
    public void AShotOfAClosedWindowIsUnknownWindow()
    {
        using var harness = ProtocolHarness.Create();
        Window window = TestWindow.Open(harness, "Closing", new Panel());

        harness.Send("""{"id":1,"cmd":"window.action","window":"w1","action":"close"}""");

        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"shot","window":"w1"}"""));

        Assert.AreEqual(
            "unknown_window",
            reply.RootElement.GetProperty("error").GetProperty("code").GetString(),
            $"the id stopped resolving, so there is nothing to paint (window closed: {window.IsClosed})");
    }

    /// <summary>A 320 by 240 window holding a solid 100 by 60 swatch at (40, 40).</summary>
    private static Panel SwatchWindow()
    {
        var swatch = new Panel
        {
            Name = "swatch",
            Bounds = new SKRect(40f, 40f, 140f, 100f),
            BackColor = Swatch,
        };

        return new Panel { Name = "board", Controls = { swatch } };
    }

    private static SKBitmap Decode(JsonElement result) =>
        SKBitmap.Decode(Convert.FromBase64String(result.GetProperty("data").GetString()!))
        ?? throw new InvalidOperationException("the shot did not decode as an image");
}
