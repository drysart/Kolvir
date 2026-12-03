namespace Kolvir.Demo.Tests;

/// <summary>
/// The rich text page's copy actions: each flavour puts the selection on the clipboard, which is what
/// the page's menu advertises.
/// </summary>
/// <remarks>
/// The page used to offer these items as stubs that only wrote to the status line, and a non-empty
/// control menu shadows the host's working Copy fallback, so copying from the label silently did
/// nothing. These tests hold the actions to the clipboard rather than to a message, which is the
/// property that regressed.
/// </remarks>
[TestClass]
public sealed class RichTextCopyTests
{
    // The setter treats null as "restore the in-memory clipboard", which is what a fresh copy needs.
    [TestInitialize]
    public void ResetClipboard() => Clipboard.Current = null!;

    [TestMethod]
    public void TheRichFlavourPutsTheSelectionAndItsMarkupOnTheClipboard()
    {
        var label = Sample();

        Assert.IsTrue(RichTextCopy.Rich(label, start: 9, length: 4), "the selected slice should be copied");

        Assert.AreEqual("docs", Clipboard.GetText(), "the text flavour is the selected characters");
        Assert.AreEqual("<b>docs</b>", Clipboard.GetHtml(), "the HTML flavour keeps the span's formatting");
    }

    [TestMethod]
    public void ThePlainFlavourPutsOnlyTheSelectionOnTheClipboard()
    {
        var label = Sample();

        Assert.IsTrue(RichTextCopy.Plain(label, start: 9, length: 4), "the selected slice should be copied");

        Assert.AreEqual("docs", Clipboard.GetText());
        Assert.IsNull(Clipboard.GetHtml(), "a plain copy leaves no HTML flavour behind");
    }

    [TestMethod]
    public void AnEmptySelectionCopiesNothing()
    {
        var label = Sample();

        Assert.IsFalse(RichTextCopy.Rich(label, start: 0, length: 0), "there is nothing to copy");
        Assert.IsFalse(RichTextCopy.Plain(label, start: 0, length: 0), "there is nothing to copy");
        Assert.IsNull(Clipboard.GetText(), "an empty slice must not overwrite the clipboard");
        Assert.IsNull(Clipboard.GetHtml());
    }

    /// <summary>A label whose last word is bold, so the two flavours differ.</summary>
    private static RichLabel Sample()
    {
        var label = new RichLabel();
        label.AddText("Read the ");
        label.AddSpan(new TextSpan("docs") { Bold = true });
        return label;
    }
}
