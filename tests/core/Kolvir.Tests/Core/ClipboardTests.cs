using System.Text;
using Kolvir;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The clipboard content model, the in-memory fallback and the default implementations that keep a
/// text-only adapter working with the rich API.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class ClipboardTests : HeadlessTestBase
{
    [TestMethod]
    public void LegacyTextAndHtmlRoundTripAndClear()
    {
        Clipboard.Current = null!;

        Clipboard.SetText("hello");
        Assert.AreEqual("hello", Clipboard.GetText());
        Assert.IsTrue(Clipboard.Contains(ClipboardFormats.Text));
        Assert.IsFalse(Clipboard.Contains(ClipboardFormats.Html));
        Assert.IsNull(Clipboard.GetHtml());

        Clipboard.SetHtml("hi", "<b>hi</b>");
        Assert.AreEqual("hi", Clipboard.GetText());
        Assert.AreEqual("<b>hi</b>", Clipboard.GetHtml());
        CollectionAssert.AreEquivalent(
            new[] { ClipboardFormats.Text, ClipboardFormats.Html },
            Clipboard.GetFormats().ToArray());

        Clipboard.SetText(null);
        Assert.IsTrue(Clipboard.Read().IsEmpty, "SetText(null) clears every flavour");
        Assert.IsNull(Clipboard.GetText());
        Assert.IsNull(Clipboard.GetHtml());

        Clipboard.SetHtml("only text", null);
        Assert.AreEqual("only text", Clipboard.GetText());
        Assert.IsNull(Clipboard.GetHtml());

        Clipboard.SetHtml(null, null);
        Assert.IsTrue(Clipboard.Read().IsEmpty);
    }

    [TestMethod]
    public void RichContentRoundTripsThroughTheFallbackClipboard()
    {
        Clipboard.Current = null!;

        var first = Path.GetFullPath("clipboard-first.txt");
        var second = Path.GetFullPath("clipboard second/binary.bin");
        var custom = new byte[] { 1, 2, 3, 4, 5 };

        using var bitmap = new SKBitmap(2, 2);
        bitmap.SetPixel(0, 0, SKColors.Red);
        bitmap.SetPixel(1, 0, SKColors.Green);
        bitmap.SetPixel(0, 1, SKColors.Blue);
        bitmap.SetPixel(1, 1, SKColors.White);

        var content = ClipboardContent.Empty
            .WithText("plain")
            .WithHtml("<b>plain</b>")
            .WithRtf(@"{\rtf1\ansi plain}")
            .WithImage(bitmap)
            .WithFiles([first, second])
            .WithData("application/x-kolvir-test", custom);

        Clipboard.Write(content);

        var read = Clipboard.Read();
        Assert.AreEqual("plain", read.GetText());
        Assert.AreEqual("<b>plain</b>", read.GetHtml());
        Assert.AreEqual(@"{\rtf1\ansi plain}", read.GetRtf());
        CollectionAssert.AreEqual(custom, read.GetData("application/x-kolvir-test"));
        CollectionAssert.AreEqual(new[] { first, second }, read.GetFiles()!.ToArray());
        Assert.IsTrue(read.Contains(ClipboardFormats.ImagePng));

        using var decoded = read.GetImage();
        Assert.IsNotNull(decoded);
        Assert.AreEqual(2, decoded.Width);
        Assert.AreEqual(2, decoded.Height);
        Assert.AreEqual(SKColors.Red, decoded.GetPixel(0, 0));
        Assert.AreEqual(SKColors.Green, decoded.GetPixel(1, 0));
        Assert.AreEqual(SKColors.Blue, decoded.GetPixel(0, 1));
        Assert.AreEqual(SKColors.White, decoded.GetPixel(1, 1));

        Assert.IsTrue(read.Contains("TEXT/PLAIN;charset=utf-8"));
        Assert.IsTrue(read.Contains("application/X-KOLVIR-TEST"), "format lookup is case-insensitive");
    }

    [TestMethod]
    public void WithDataAndGetDataCopyTheirBuffers()
    {
        var source = new byte[] { 10, 20, 30 };
        var content = ClipboardContent.Empty.WithData("application/x-copy", source);
        source[0] = 99;

        CollectionAssert.AreEqual(new byte[] { 10, 20, 30 }, content.GetData("application/x-copy"));

        var copy = content.GetData("application/x-copy")!;
        copy[1] = 88;
        CollectionAssert.AreEqual(new byte[] { 10, 20, 30 }, content.GetData("application/x-copy"));
    }

    [TestMethod]
    public void WithMethodsRemoveFormatsWhenGivenEmptyValues()
    {
        var content = ClipboardContent.Empty
            .WithText("text")
            .WithHtml("html")
            .WithRtf("rtf")
            .WithImagePng([1, 2, 3])
            .WithFiles(["C:/temp/file.txt"]);

        var stripped = content
            .WithText(null)
            .WithHtml(string.Empty)
            .WithRtf(null)
            .WithImagePng([])
            .WithFiles([]);

        Assert.IsTrue(stripped.IsEmpty);

        var withEmptyData = ClipboardContent.Empty.WithData("application/x-empty", []);
        Assert.IsTrue(withEmptyData.Contains("application/x-empty"));
        CollectionAssert.AreEqual(Array.Empty<byte>(), withEmptyData.GetData("application/x-empty"));

        Assert.IsTrue(withEmptyData.Without("application/x-empty").IsEmpty);
        Assert.IsFalse(content.Without("application/x-missing").IsEmpty);
    }

    [TestMethod]
    public void StandardAliasesNormalizeToTheCanonicalIdentifiers()
    {
        Assert.AreEqual(ClipboardFormats.Text, ClipboardFormats.Normalize("text/plain;charset=utf-8"));
        Assert.AreEqual(ClipboardFormats.Text, ClipboardFormats.Normalize("public.utf8-plain-text"));
        Assert.AreEqual(ClipboardFormats.Html, ClipboardFormats.Normalize("public.html"));
        Assert.AreEqual(ClipboardFormats.Rtf, ClipboardFormats.Normalize("public.rtf"));
        Assert.AreEqual(ClipboardFormats.ImagePng, ClipboardFormats.Normalize("PNG"));
        Assert.AreEqual(ClipboardFormats.FileList, ClipboardFormats.Normalize("public.file-url"));
        Assert.AreEqual("application/x-mixed-case", ClipboardFormats.Normalize("APPLICATION/X-Mixed-Case"));

        var content = ClipboardContent.Empty
            .WithData("public.html", Encoding.UTF8.GetBytes("<p>hi</p>"))
            .WithData("public.file-url", Encoding.UTF8.GetBytes("file:///tmp/one"));

        Assert.AreEqual("<p>hi</p>", content.GetHtml());
        Assert.AreEqual("file:///tmp/one", content.GetString(ClipboardFormats.FileList));
        Assert.IsTrue(content.Contains(ClipboardFormats.Html));
        Assert.IsTrue(content.Contains(ClipboardFormats.FileList));
    }

    [TestMethod]
    public void FileListsUseFileUrisAndParsesUriListAndGnomeForms()
    {
        var path = Path.GetFullPath(Path.Combine("a folder", "file with space.txt"));
        var content = ClipboardContent.Empty.WithFiles([path]);

        var uriList = content.GetString(ClipboardFormats.FileList);
        Assert.IsNotNull(uriList);
        Assert.IsTrue(uriList.Contains("file:", StringComparison.OrdinalIgnoreCase));
        CollectionAssert.AreEqual(new[] { path }, content.GetFiles()!.ToArray());

        var custom = ClipboardContent.Empty.WithData(
            ClipboardFormats.FileList,
            Encoding.UTF8.GetBytes($"# a comment\r\ncopy\r\n{new Uri(path).AbsoluteUri}\r\n"));

        CollectionAssert.AreEqual(new[] { path }, custom.GetFiles()!.ToArray());
    }

    [TestMethod]
    public void ImageConvenienceMethodsRoundTrip()
    {
        using var bitmap = new SKBitmap(3, 2);
        bitmap.SetPixel(1, 1, SKColors.Orange);

        Clipboard.SetImage(bitmap);
        Assert.IsTrue(Clipboard.Contains(ClipboardFormats.ImagePng));
        Assert.IsNotNull(Clipboard.GetImagePng());

        using var decoded = Clipboard.GetImage();
        Assert.IsNotNull(decoded);
        Assert.AreEqual(3, decoded.Width);
        Assert.AreEqual(2, decoded.Height);
        Assert.AreEqual(SKColors.Orange, decoded.GetPixel(1, 1));

        Clipboard.SetImagePng(null);
        Assert.IsTrue(Clipboard.Read().IsEmpty);
        Assert.IsNull(Clipboard.GetImage());
    }

    [TestMethod]
    public void TheFallbackRaisesChangedAndTheStaticHandlersFollowCurrent()
    {
        Clipboard.Current = null!;
        var raised = 0;
        Action<object> handler = sender =>
        {
            Assert.IsNull(sender, "static handlers have no instance to name as the sender");
            raised++;
        };
        var subscription = Clipboard.AddChangedHandler(handler);

        try
        {
            Clipboard.SetText("one");
            Clipboard.SetHtml("two", "<b>two</b>");
            Clipboard.Write(ClipboardContent.FromFiles(["C:/temp/file.txt"]));
            Clipboard.Clear();
            Assert.AreEqual(4, raised);

            var recording = new RecordingClipboard();
            Clipboard.Current = recording;

            Clipboard.SetText("through current");
            Assert.AreEqual(1, recording.SetTextCalls);

            recording.RaiseChanged();
            Assert.AreEqual(5, raised, "the static handler follows the newly installed implementation");

            Clipboard.Current = null!;
            recording.RaiseChanged();
            Assert.AreEqual(5, raised, "the replaced implementation is no longer forwarded");
        }
        finally
        {
            subscription.Dispose();
        }

        Clipboard.SetText("after dispose");
        Assert.AreEqual(5, raised, "disposing the subscription removes the handler");

        Action<object> explicitHandler = _ => raised++;
        Clipboard.AddChangedHandler(explicitHandler);
        Clipboard.RemoveChangedHandler(explicitHandler);
        Clipboard.SetText("after remove");
        Assert.AreEqual(5, raised, "removing the handler by delegate stops notifications");
    }

    [TestMethod]
    public void LegacyAdaptersGetContentDefaultsInTermsOfTextAndHtml()
    {
        var legacy = new LegacyClipboard();
        Clipboard.Current = legacy;

        legacy.SetHtml("text", "<i>text</i>");
        var content = Clipboard.Read();
        Assert.AreEqual("text", content.GetText());
        Assert.AreEqual("<i>text</i>", content.GetHtml());
        CollectionAssert.AreEquivalent(
            new[] { ClipboardFormats.Text, ClipboardFormats.Html },
            Clipboard.GetFormats().ToArray());
        Assert.IsTrue(Clipboard.Contains(ClipboardFormats.Html));

        Clipboard.Write(ClipboardContent.FromHtml("other", "<i>other</i>"));
        Assert.AreEqual("other", legacy.GetText());
        Assert.AreEqual("<i>other</i>", legacy.GetHtml());

        Clipboard.Write(ClipboardContent.Empty);
        Assert.IsNull(legacy.GetText());
        Assert.IsNull(legacy.GetHtml());

        legacy.SetHtml("text", "<i>text</i>");
        Clipboard.Clear();
        Assert.IsNull(legacy.GetText());
    }

    private sealed class RecordingClipboard : IClipboard
    {
        private string? _text;
        private Action<object>? _changed;

        public int SetTextCalls { get; private set; }

        public IDisposable AddChangedHandler(Action<object> handler)
        {
            _changed += handler;
            return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
        }

        public void RemoveChangedHandler(Action<object> handler) => _changed -= handler;

        public string? GetText() => _text;

        public void SetText(string? text)
        {
            SetTextCalls++;
            _text = text;
        }

        public void RaiseChanged() => _changed?.Invoke(this);
    }

    private sealed class LegacyClipboard : IClipboard
    {
        private string? _text;
        private string? _html;

        public string? GetText() => _text;

        public void SetText(string? text)
        {
            _text = string.IsNullOrEmpty(text) ? null : text;
            _html = null;
        }

        public string? GetHtml() => _html;

        public void SetHtml(string? text, string? html)
        {
            SetText(text);
            _html = string.IsNullOrEmpty(html) ? null : html;
        }
    }
}
