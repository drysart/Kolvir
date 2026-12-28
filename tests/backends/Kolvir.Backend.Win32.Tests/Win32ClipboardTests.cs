using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The portable parts of the Win32 clipboard: the CF_HTML envelope, the DIB/PNG conversion and the
/// CF_HDROP payload. None of these need the real clipboard, so they run on every Windows test run.
/// </summary>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32ClipboardTests
{
    [TestMethod]
    public void HtmlPayloadOffsetsRoundTripTheFragment()
    {
        const string html = "<b>héllo</b> &amp; <i>world</i>";
        var payload = Encoding.UTF8.GetBytes(Win32Clipboard.BuildHtmlPayload(html));

        Assert.AreEqual(html, Win32Clipboard.ParseHtmlFragment(payload));
    }

    [TestMethod]
    public void HtmlPayloadWithoutAHeaderFallsBackToItsUtf8Bytes()
    {
        var raw = Encoding.UTF8.GetBytes("<p>plain html</p>");
        Assert.AreEqual("<p>plain html</p>", Win32Clipboard.ParseHtmlFragment(raw));
        Assert.IsNull(Win32Clipboard.ParseHtmlFragment([]));
    }

    [TestMethod]
    public void HtmlPayloadWithOnlyFragmentMarkersStillExtractsTheFragment()
    {
        var raw = Encoding.UTF8.GetBytes("junk<!--StartFragment--><i>ok</i><!--EndFragment-->tail");
        Assert.AreEqual("<i>ok</i>", Win32Clipboard.ParseHtmlFragment(raw));
    }

    [TestMethod]
    public void PngAndDibRoundTripPixels()
    {
        using var source = new SKBitmap(2, 2);
        source.SetPixel(0, 0, SKColors.Red);
        source.SetPixel(1, 0, SKColors.Green);
        source.SetPixel(0, 1, SKColors.Blue);
        source.SetPixel(1, 1, SKColors.White);

        using var image = SKImage.FromBitmap(source);
        using var pngData = image.Encode(SKEncodedImageFormat.Png, 100);
        var png = pngData.ToArray();

        var dib = Win32Clipboard.ConvertPngToDib(png);
        Assert.IsNotNull(dib);
        Assert.AreEqual(40, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4)));
        Assert.AreEqual(2, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4)));
        Assert.AreEqual(2, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4)));
        Assert.AreEqual((short)32, BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14, 2)));
        Assert.AreEqual(16, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(20, 4)));

        var roundTripped = Win32Clipboard.ConvertDibToPng(dib);
        Assert.IsNotNull(roundTripped);
        using var decoded = SKBitmap.Decode(roundTripped);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(SKColors.Red, decoded.GetPixel(0, 0));
        Assert.AreEqual(SKColors.Green, decoded.GetPixel(1, 0));
        Assert.AreEqual(SKColors.Blue, decoded.GetPixel(0, 1));
        Assert.AreEqual(SKColors.White, decoded.GetPixel(1, 1));
    }

    [TestMethod]
    public void ADibWithA24BitHeaderIsDecoded()
    {
        // Two pixels, bottom-up: blue on the left, red on the right, padded to four bytes.
        var dib = new byte[40 + 8];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20, 4), 8);

        dib[40] = 255;
        dib[41] = 0;
        dib[42] = 0;
        dib[43] = 0;
        dib[44] = 0;
        dib[45] = 255;
        dib[46] = 0;
        dib[47] = 0;

        var png = Win32Clipboard.ConvertDibToPng(dib);
        Assert.IsNotNull(png);
        using var decoded = SKBitmap.Decode(png);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(SKColors.Blue, decoded.GetPixel(0, 0));
        Assert.AreEqual(SKColors.Red, decoded.GetPixel(1, 0));
    }

    [TestMethod]
    public void DropFilesPayloadRoundTripsWidePaths()
    {
        var paths = new[] { @"C:\temp\one.txt", @"C:\temp\two files.txt" };
        var payload = Win32Clipboard.BuildDropFiles(paths);

        Assert.AreEqual(20u, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4)));
        Assert.AreEqual(1, BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(16, 4)));
        CollectionAssert.AreEqual(paths, Win32Clipboard.ParseDropFiles(payload).ToArray());
    }

    [TestMethod]
    public void DropFilesPayloadCanBeReadWhenItIsAnsi()
    {
        var text = Encoding.Latin1.GetBytes("C:\\first\\file.txt\0C:\\second\\file.txt\0\0");
        var payload = new byte[20 + text.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), 20);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16, 4), 0);
        Array.Copy(text, 0, payload, 20, text.Length);

        CollectionAssert.AreEqual(
            new[] { @"C:\first\file.txt", @"C:\second\file.txt" },
            Win32Clipboard.ParseDropFiles(payload).ToArray());
    }

    [TestMethod]
    public void MalformedDropFilesAndDibsAreIgnored()
    {
        Assert.AreEqual(0, Win32Clipboard.ParseDropFiles([1, 2, 3]).Count);
        Assert.IsNull(Win32Clipboard.ConvertDibToPng([1, 2, 3]));
        Assert.IsNull(Win32Clipboard.ConvertPngToDib([1, 2, 3]));
    }
}
