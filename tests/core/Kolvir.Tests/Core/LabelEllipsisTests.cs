using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A label's auto-ellipsis: text that does not fit the width it was arranged at is shortened,
/// by default at the end, or however a custom handler decides.
/// </summary>
/// <remarks>
/// Fonts are pinned, because every assertion is about where a piece of text landed.
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class LabelEllipsisTests : HeadlessTestBase
{
    private const string LongText = "abcdefghijklmnopqrstuvwxyz0123456789";

    [TestMethod]
    public void TextThatFitsIsShownWhole()
    {
        TestFont.Pin();

        var label = new Label(LongText) { AutoEllipsis = true };
        var shown = label.DisplayedTextAt(new SKSize(400f, 40f));

        Assert.AreEqual(LongText, shown, "text with room to spare is not shortened");
    }

    [TestMethod]
    public void OverlongTextIsCutAtTheEndWithAnEllipsis()
    {
        TestFont.Pin();

        var label = new Label(LongText) { AutoEllipsis = true };
        var shown = label.DisplayedTextAt(new SKSize(80f, 40f));

        Assert.IsTrue(shown.EndsWith('…'), $"the built-in shortening ellipsizes at the end, got '{shown}'");
        Assert.IsTrue(LongText.StartsWith(shown[..^1], StringComparison.Ordinal),
            "what survives is a prefix of the text");
        Assert.IsTrue(label.EffectiveFont.MeasureWidth(shown) <= 80f,
            "the shortened text fits the width it was arranged at");
        Assert.IsTrue(
            label.EffectiveFont.MeasureWidth(shown[..^1] + LongText[shown.Length - 1] + "…") > 80f,
            "the cut is the longest one that fits, not an early one");
        Assert.AreEqual(LongText, label.Text, "shortening for display does not touch the text itself");
    }

    [TestMethod]
    public void WithoutAutoEllipsisOverlongTextIsNotShortened()
    {
        TestFont.Pin();

        var label = new Label(LongText);
        Assert.AreEqual(LongText, label.DisplayedTextAt(new SKSize(80f, 40f)),
            "auto-ellipsis off means the full text is drawn and clipped by the bounds, as before");
    }

    [TestMethod]
    public void AWidthTooNarrowForTheEllipsisShowsNothing()
    {
        TestFont.Pin();

        var label = new Label(LongText) { AutoEllipsis = true };
        var shown = label.DisplayedTextAt(new SKSize(1f, 40f));

        Assert.AreEqual(string.Empty, shown, "even the ellipsis is wider than the room, so nothing is shown");
    }

    [TestMethod]
    public void AHandlerDecidesTheShorteningAndSeesWhatItNeeds()
    {
        TestFont.Pin();

        // The WiroGen shape: keep the head and the tail, elide the middle, so a file name keeps
        // its extension. Written against the args the way an application would write it: binary
        // search a head that fits beside the tail, rather than counting characters.
        string? seenText = null;
        float seenAvailable = 0f;
        EllipsisHandler middle = args =>
        {
            seenText = args.Text;
            seenAvailable = args.AvailableWidth;
            Assert.IsTrue(args.TextWidth > args.AvailableWidth, "the handler only runs when the text does not fit");
            Assert.IsTrue(args.ExcessWidth > 0f, "the overshoot is reported");
            Assert.IsTrue(args.EllipsisWidth > 0f, "the ellipsis's own width is reported");
            Assert.IsFalse(args.Fits(args.Text), "the full text does not fit, which is why we are here");

            var tail = ".png";
            int lo = 0;
            int hi = args.Text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                var candidate = args.Text[..mid] + "…" + tail;
                if (args.Fits(candidate))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return args.Text[..lo] + "…" + tail;
        };

        var fileName = "a-very-long-reference-image-name.png";
        var label = new Label(fileName) { AutoEllipsis = true, EllipsisHandler = middle };
        var shown = label.DisplayedTextAt(new SKSize(80f, 40f));

        Assert.AreEqual(fileName, seenText, "the handler is handed the full text");
        Assert.AreEqual(80f, seenAvailable, "and the width it has to fit");
        Assert.IsTrue(shown.EndsWith(".png", StringComparison.Ordinal), $"the tail survives, got '{shown}'");
        Assert.IsTrue(shown.Contains('…'), "the middle is elided");
        Assert.IsTrue(label.EffectiveFont.MeasureWidth(shown) <= 80f, "and the result fits");
    }

    [TestMethod]
    public void AHandlerThatThrowsFallsBackToTheBuiltInCut()
    {
        TestFont.Pin();

        var label = new Label(LongText)
        {
            AutoEllipsis = true,
            EllipsisHandler = _ => throw new InvalidOperationException("boom"),
        };
        var shown = label.DisplayedTextAt(new SKSize(80f, 40f));

        Assert.IsTrue(shown.EndsWith('…'), "a faulting handler does not take painting down with it");
        Assert.AreEqual(new Label(LongText) { AutoEllipsis = true }.DisplayedTextAt(new SKSize(80f, 40f)), shown,
            "and the fallback is exactly the built-in shortening");
    }

    [TestMethod]
    public void AHandlerIsNotCalledWhenTheTextFitsOrEllipsisIsOff()
    {
        TestFont.Pin();

        int calls = 0;
        EllipsisHandler counting = _ =>
        {
            calls++;
            return "…";
        };

        var wide = new Label(LongText) { AutoEllipsis = true, EllipsisHandler = counting };
        wide.DisplayedTextAt(new SKSize(400f, 40f));
        Assert.AreEqual(0, calls, "fitting text is never shortened, so the handler never runs");

        var off = new Label(LongText) { EllipsisHandler = counting };
        off.DisplayedTextAt(new SKSize(80f, 40f));
        Assert.AreEqual(0, calls, "with auto-ellipsis off the handler is inert");
    }

    [TestMethod]
    public void WrappingLabelsReflowInsteadOfEllipsizing()
    {
        TestFont.Pin();

        int calls = 0;
        var label = new Label(LongText)
        {
            AutoEllipsis = true,
            WrapText = true,
            EllipsisHandler = _ =>
            {
                calls++;
                return "x";
            },
        };

        Assert.AreEqual(LongText, label.DisplayedTextAt(new SKSize(80f, 400f)),
            "a wrapping label keeps its text and wraps it");
        Assert.AreEqual(0, calls, "so the handler never runs");
    }

    [TestMethod]
    public void AnEllipsizedLabelStillPaintsAndSelectsConsistently()
    {
        TestFont.Pin();

        var label = new Label(LongText) { AutoEllipsis = true };
        using var scene = HeadlessScene.Create(label, 80f, 40f);
        scene.Paint();
        scene.Paint();

        var shown = label.DisplayedTextAt(label.Bounds.Size);
        Assert.IsTrue(shown.EndsWith('…') && shown.Length < LongText.Length,
            "arranged at 80 wide, the label at that size is ellipsized");

        var rects = new List<SKRect>();
        label.GetSelectionRects(0, LongText.Length, rects);
        Assert.IsTrue(rects.Count == 1 && rects[0].Width <= label.Bounds.Width + 0.01f,
            "the selection covers only the text actually drawn");
    }
}
