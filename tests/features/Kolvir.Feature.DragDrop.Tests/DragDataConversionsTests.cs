using System.Text;
using SkiaSharp;
using Kolvir.Feature.DragDrop;

namespace Kolvir.Feature.DragDrop.Tests;

/// <summary>
/// The canonical conversions shared by the platform adapters: HTML envelopes, URI lists, file lists
/// and image normalization.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("DragDrop")]
public sealed class DragDataConversionsTests
{
    [TestMethod]
    public void HtmlMarkersAreStrippedToAFragment()
    {
        var payload = Encoding.UTF8.GetBytes(
            "<html><body><!--StartFragment--><img src=\"https://cdn.example.com/a.png\"><!--EndFragment--></body></html>");

        Assert.AreEqual(
            "<img src=\"https://cdn.example.com/a.png\">",
            DragDataConversions.HtmlFragment(payload));
    }

    [TestMethod]
    public void CfHtmlEnvelopeIsStrippedUsingItsOffsets()
    {
        var fragment = "<a href=\"https://example.com/page\"><img src=\"https://cdn.example.com/ref.png\"></a>";
        var prefix = "<html><body><!--StartFragment-->";
        var suffix = "<!--EndFragment--></body></html>";
        const string headerFormat =
            "Version:0.9\r\n" +
            "StartHTML:{0:0000000000}\r\n" +
            "EndHTML:{1:0000000000}\r\n" +
            "StartFragment:{2:0000000000}\r\n" +
            "EndFragment:{3:0000000000}\r\n" +
            "SourceURL:https://example.com/page\r\n";

        var headerLength = Encoding.UTF8.GetByteCount(string.Format(headerFormat, 0, 0, 0, 0));
        var startFragment = headerLength + Encoding.UTF8.GetByteCount(prefix);
        var endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        var endHtml = endFragment + Encoding.UTF8.GetByteCount(suffix);
        var payload = string.Format(headerFormat, headerLength, endHtml, startFragment, endFragment) + prefix + fragment + suffix;
        var bytes = Encoding.UTF8.GetBytes(payload);

        Assert.AreEqual(fragment, DragDataConversions.HtmlFragment(bytes));
        Assert.AreEqual("https://example.com/page", DragDataConversions.HtmlSourceUrl(bytes));
    }

    [TestMethod]
    public void PlainHtmlPassesThrough()
    {
        Assert.AreEqual("<img src=\"x.png\">", DragDataConversions.HtmlFragment("<img src=\"x.png\">"));
        Assert.IsNull(DragDataConversions.HtmlFragment((string?)null));
        Assert.IsNull(DragDataConversions.HtmlFragment(""));
    }

    [TestMethod]
    public void UriListParsesCommentsHeadersAndAbsoluteUris()
    {
        var text = """
            # comment
            copy
            https://cdn.example.com/a.png
            file:///C:/images/b.png

            https://cdn.example.com/a.png
            """;

        var uris = DragDataConversions.ParseUriList(text);

        CollectionAssert.AreEqual(
            new[] { "https://cdn.example.com/a.png", "file:///C:/images/b.png" },
            uris);
    }

    [TestMethod]
    public void FileListKeepsOnlyLocalFiles()
    {
        var local = Path.GetFullPath("one.png");
        var text = $"https://example.com/page\r\n{new Uri(local).AbsoluteUri}\r\n";

        var files = DragDataConversions.ParseFileList(text);

        CollectionAssert.AreEqual(new[] { local }, files);
    }

    [TestMethod]
    public void ImageBytesAreNormalizedToPng()
    {
        using var bitmap = new SKBitmap(3, 2);
        using var image = SKImage.FromBitmap(bitmap);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        var jpegBytes = jpeg!.ToArray();

        var png = DragDataConversions.NormalizeImagePng(jpegBytes);

        Assert.IsNotNull(png);
        Assert.IsTrue(DragDataConversions.IsPng(png));
        using var decoded = SKBitmap.Decode(png);
        Assert.AreEqual(3, decoded.Width);
        Assert.AreEqual(2, decoded.Height);
    }

    [TestMethod]
    public void AlreadyPngBytesAreReturnedUnchanged()
    {
        using var bitmap = new SKBitmap(1, 1);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = png!.ToArray();

        Assert.AreSame(bytes, DragDataConversions.NormalizeImagePng(bytes));
    }

    [TestMethod]
    public void InvalidImageBytesReadAsAbsent()
    {
        Assert.IsNull(DragDataConversions.NormalizeImagePng([1, 2, 3, 4]));
        Assert.IsNull(DragDataConversions.NormalizeImagePng(null));
    }

    [TestMethod]
    public void FilePathsRoundTripToFileUris()
    {
        var paths = new[] { Path.GetFullPath("one.png") };
        var uris = DragDataConversions.FileUrisFromPaths(paths);

        Assert.AreEqual(1, uris.Length);
        Assert.IsTrue(uris[0].StartsWith("file:", StringComparison.OrdinalIgnoreCase));
        CollectionAssert.AreEqual(paths, DragDataConversions.LocalFilesFromUris(uris));
    }
}
