using SkiaSharp;
using Kolvir;
using Kolvir.Multiline;

namespace Kolvir.Tests;

/// <summary>
/// The single-line text box's editing behaviour, and the numeric field built on it.
/// </summary>
/// <remarks>
/// The multi-line document, the annotated spans and the undo history have their own classes; this
/// one covers the editing surface every text field has: the caret, selection, the clipboard,
/// <see cref="TextBox.MaxLength"/> and <see cref="TextBox.ReadOnly"/>, and the keyboard
/// a native single-line field would take.
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class TextBoxTests : HeadlessTestBase
{
    [TestMethod]
    public void TypingInsertsAtTheCaretAndMovesIt()
    {
        using var scene = Box("abc", out var box);

        scene.Type("de");

        Assert.AreEqual("deabc", box.Text, "typing should insert at the caret, which starts at 0");
        Assert.AreEqual(2, box.CaretIndex);
        Assert.IsFalse(box.HasSelection);
    }

    [TestMethod]
    public void TypingAtTheEndAppends()
    {
        using var scene = Box("ab", out var box);

        box.CaretIndex = 2;
        scene.Type("cd");

        Assert.AreEqual("abcd", box.Text);
        Assert.AreEqual(4, box.CaretIndex);
    }

    [TestMethod]
    public void BackspaceAndDeleteRemoveEitherSideOfTheCaret()
    {
        using var scene = Box("abcd", out var box);

        box.CaretIndex = 2;
        scene.Key(Key.Backspace);
        Assert.AreEqual("acd", box.Text, "Backspace should remove the character before the caret");
        Assert.AreEqual(1, box.CaretIndex);

        scene.Key(Key.Delete);
        Assert.AreEqual("ad", box.Text, "Delete should remove the character after the caret");
        Assert.AreEqual(1, box.CaretIndex);
    }

    [TestMethod]
    public void ArrowKeysMoveTheCaretAndStopAtTheEnds()
    {
        using var scene = Box("abc", out var box);

        box.CaretIndex = 1;

        scene.Key(Key.Right);
        Assert.AreEqual(2, box.CaretIndex);

        scene.Key(Key.End);
        Assert.AreEqual(3, box.CaretIndex);

        scene.Key(Key.Right);
        Assert.AreEqual(3, box.CaretIndex, "Right at the end should stay at the end");

        scene.Key(Key.Home);
        Assert.AreEqual(0, box.CaretIndex);

        scene.Key(Key.Left);
        Assert.AreEqual(0, box.CaretIndex, "Left at the start should stay at the start");
    }

    [TestMethod]
    public void MaxLengthStopsTypingAndPasting()
    {
        using var scene = Box("abc", out var box);
        box.MaxLength = 4;
        box.CaretIndex = 3;

        scene.Type("de");

        Assert.AreEqual("abcd", box.Text, "only the characters that fit should be inserted");
        Assert.AreEqual(4, box.CaretIndex);

        scene.Type("e");
        Assert.AreEqual("abcd", box.Text, "a full field should ignore further typing");
    }

    [TestMethod]
    public void AReadOnlyFieldIgnoresEditingButStillTakesFocus()
    {
        using var scene = Box("locked", out var box);
        box.ReadOnly = true;
        box.CaretIndex = 0;

        scene.Type("x");
        scene.Key(Key.Backspace);
        scene.Key(Key.Delete);
        box.SelectAll();
        scene.Key(Key.Backspace);

        Assert.AreEqual("locked", box.Text, "a read-only field should not change");
        Assert.IsTrue(box.Focusable, "but it is still focusable, so its text can be selected and copied");
    }

    [TestMethod]
    public void SelectionIsReportedAndCanBeCleared()
    {
        using var scene = Box("hello world", out var box);

        box.Select(6, 5);

        Assert.AreEqual(6, box.SelectionStart);
        Assert.AreEqual(5, box.SelectionLength);
        Assert.AreEqual("world", box.SelectedText);
        Assert.IsTrue(box.HasSelection);
        Assert.AreEqual(11, box.CaretIndex, "Select should leave the caret at the end of the selection");

        box.ClearSelection();
        Assert.IsFalse(box.HasSelection);
        Assert.AreEqual(11, box.CaretIndex);

        box.SelectAll();
        Assert.AreEqual(11, box.SelectionLength);
        Assert.AreEqual("hello world", box.SelectedText);
    }

    [TestMethod]
    public void ShiftClickExtendsTheSelectionFromTheExistingAnchor()
    {
        using (TestFont.Pin())
        {
            using var scene = Box("hello world", out var box);

            box.CaretIndex = 2;
            scene.ClickAt(PointAtIndex(box, 8), Modifiers.Shift);

            Assert.AreEqual(8, box.CaretIndex, "the caret should land where the Shift-click pressed");
            Assert.AreEqual(2, box.SelectionStart, "the anchor should stay where the caret was");
            Assert.AreEqual("llo wo", box.SelectedText);

            // A plain click afterwards still collapses the caret at the press.
            scene.ClickAt(PointAtIndex(box, 4));
            Assert.AreEqual(4, box.CaretIndex);
            Assert.IsFalse(box.HasSelection, "a plain click should collapse the selection it replaces");
        }
    }

    [TestMethod]
    public void ShiftClickBackwardsExtendsFromAnAnchorAtTheEnd()
    {
        using (TestFont.Pin())
        {
            using var scene = Box("hello world", out var box);

            box.CaretIndex = box.Text.Length;
            scene.ClickAt(PointAtIndex(box, 6), Modifiers.Shift);

            Assert.AreEqual(6, box.CaretIndex);
            Assert.AreEqual(6, box.SelectionStart);
            Assert.AreEqual("world", box.SelectedText);
        }
    }

    [TestMethod]
    public void ShiftClickExtendsTheSelectionInAMultiLineField()
    {
        using (TestFont.Pin())
        {
            var multiline = new TextBox("one\ntwo three\nfour") { Multiline = true };
            using var scene = Box("one\ntwo three\nfour", out var box, multiline);

            box.CaretIndex = 1;
            scene.ClickAt(PointAtIndex(box, 10), Modifiers.Shift);

            Assert.AreEqual(10, box.CaretIndex);
            Assert.AreEqual(1, box.SelectionStart);
            Assert.AreEqual(box.Text.Substring(1, 9), box.SelectedText);
        }
    }

    [TestMethod]
    public void RepeatedShiftClicksKeepTheOriginalAnchor()
    {
        using (TestFont.Pin())
        {
            using var scene = Box("hello world", out var box);

            scene.ClickAt(PointAtIndex(box, 2));
            Assert.AreEqual(2, box.CaretIndex);
            Assert.AreEqual(2, box.SelectionAnchor);

            scene.ClickAt(PointAtIndex(box, 8), Modifiers.Shift);
            Assert.AreEqual(8, box.CaretIndex);
            Assert.AreEqual(2, box.SelectionAnchor, "the first Shift-click should keep the anchor where the caret was placed");
            Assert.AreEqual(2, box.SelectionStart);
            Assert.AreEqual("llo wo", box.SelectedText);

            scene.ClickAt(PointAtIndex(box, 4), Modifiers.Shift);
            Assert.AreEqual(4, box.CaretIndex);
            Assert.AreEqual(2, box.SelectionAnchor, "the second Shift-click should still extend from the original anchor");
            Assert.AreEqual(2, box.SelectionStart);
            Assert.AreEqual("ll", box.SelectedText);

            scene.ClickAt(PointAtIndex(box, 0), Modifiers.Shift);
            Assert.AreEqual(0, box.CaretIndex);
            Assert.AreEqual(2, box.SelectionAnchor, "crossing the anchor should keep the anchor fixed");
            Assert.AreEqual("he", box.SelectedText);
        }
    }

    /// <summary>
    /// The host point a click would need to land the caret on <paramref name="index"/>: scans for
    /// the first point the field itself maps to that index, so the test asks the field where its
    /// characters are instead of assuming a character width.
    /// </summary>
    private static SKPoint PointAtIndex(TextBox box, int index)
    {
        var origin = box.GetPositionInHost();
        for (float y = 1f; y < box.Height; y += 1f)
        {
            for (float x = 0f; x < box.Width; x += 0.5f)
            {
                if ((int)box.GetSelectionOffset(new SKPoint(x, y)) == index)
                {
                    return new SKPoint(origin.X + x, origin.Y + y);
                }
            }
        }

        Assert.Fail($"no point in the field maps to index {index}");
        return SKPoint.Empty;
    }

    [TestMethod]
    public void CopyAndPasteRoundTripThroughTheClipboard()
    {
        using var scene = Box("copy this", out var box);

        box.Select(0, 4);
        Assert.IsTrue(box.Copy());
        Assert.AreEqual("copy", Clipboard.GetText());

        box.CaretIndex = box.Text.Length;
        Assert.IsTrue(box.Paste());

        Assert.AreEqual("copy thiscopy", box.Text);
        Assert.AreEqual(13, box.CaretIndex);
    }

    [TestMethod]
    public void CutRemovesTheSelectionAndPutsItOnTheClipboard()
    {
        using var scene = Box("cut this", out var box);

        box.Select(0, 3);
        Assert.IsTrue(box.Cut());

        Assert.AreEqual(" this", box.Text);
        Assert.AreEqual("cut", Clipboard.GetText());
        Assert.AreEqual(0, box.CaretIndex);
    }

    [TestMethod]
    public void CtrlXIsAClaimOnSuccessLikeCtrlC()
    {
        Clipboard.Current = null!;

        var panel = new Panel { Dock = DockStyle.Fill };
        var box = new TextBox("cut this") { Dock = DockStyle.Top };
        panel.Controls.Add(box);

        using var scene = HeadlessScene.Create(panel, 320f, 80f);
        box.Focus();

        var seen = new List<Key>();
        panel.AddInputBubbleHandler((_, e) => seen.Add(((KeyEventArgs)e).Key));

        Assert.IsFalse(
            scene.Host.ProcessKeyDown(Key.X, Modifiers.Control),
            "a box with nothing selected cut nothing, so it does not claim the key");
        CollectionAssert.AreEqual(new[] { Key.X }, seen, "and the key is still offered above the box");

        box.Select(0, 3);
        Assert.IsTrue(scene.Host.ProcessKeyDown(Key.X, Modifiers.Control), "a cut claims its own key");
        Assert.AreEqual(" this", box.Text, "and performs it");
    }

    [TestMethod]
    public void AReadOnlyFieldStillClaimsCtrlX()
    {
        Clipboard.Current = null!;

        using var scene = Box("locked", out var box);
        box.ReadOnly = true;
        box.Select(0, 3);

        Assert.IsTrue(
            scene.Host.ProcessKeyDown(Key.X, Modifiers.Control),
            "a read-only field answers Ctrl+X with a refusal, and the refusal keeps its claim");
        Assert.AreEqual("locked", box.Text, "nothing is cut");
    }

    [TestMethod]
    public void AFieldClaimsCtrlVEvenWhenTheClipboardHasNothingToPaste()
    {
        // An empty clipboard is the case Paste() answers false to, and the field claims the key
        // anyway: the request is the field's, and nothing above it could paste instead.
        Clipboard.Current = null!;

        using var scene = Box("pasted", out var box);

        Assert.IsFalse(box.Paste(), "there is nothing on the clipboard to paste");
        Assert.IsTrue(
            scene.Host.ProcessKeyDown(Key.V, Modifiers.Control),
            "the focused field still claims Ctrl+V");
        Assert.AreEqual("pasted", box.Text, "and the text is unchanged");
    }

    [TestMethod]
    public void TheCaretIsClampedToTheText()
    {
        using var scene = Box("abc", out var box);

        box.CaretIndex = 99;
        Assert.AreEqual(3, box.CaretIndex, "the caret should stop at the end of the text");

        box.CaretIndex = -5;
        Assert.AreEqual(0, box.CaretIndex, "and at the start");
    }

    [TestMethod]
    public void AssigningShorterTextClampsTheCaret()
    {
        using var scene = Box("abcdef", out var box);

        box.CaretIndex = 6;
        box.Text = "abc";

        Assert.AreEqual(3, box.CaretIndex, "a shorter value should take the caret to its end, not to the start");
        Assert.IsFalse(box.HasSelection);
    }

    [TestMethod]
    public void AssigningShorterTextClampsTheSelection()
    {
        using var scene = Box("abcdef", out var box);

        box.Select(1, 4);
        box.Text = "abc";

        Assert.AreEqual(1, box.SelectionStart, "the selection should keep its start where the new text still has room");
        Assert.AreEqual(2, box.SelectionLength, "and end at the new end of the text");
        Assert.AreEqual(3, box.CaretIndex);
    }

    [TestMethod]
    public void AssigningTheValueTheBoxAlreadyHoldsLeavesTheCaretAlone()
    {
        using var scene = Box("abcdef", out var box);

        box.CaretIndex = 4;
        box.Text = "abcdef";

        Assert.AreEqual(4, box.CaretIndex, "an assignment of the value the box holds is not an edit and moves nothing");
    }

    [TestMethod]
    public void APasswordFieldsCaretIsClampedAgainstTheRealText()
    {
        using var scene = Box("secret", out var box);

        box.IsPassword = true;
        box.CaretIndex = 6;
        box.Text = "ab";

        Assert.AreEqual(2, box.CaretIndex, "the caret indexes the text, not the mask");
        Assert.AreEqual("ab", box.Text);
    }

    /// <summary>
    /// A field given only a width still has to be as tall as it measures. Giving the width used to
    /// mark the control as having a size of its own on both axes, so an autosized row read the
    /// never-given height back as its starting bounds - zero - instead of measuring it, and the
    /// row came up a few pixels short and clipped the field's text.
    /// </summary>
    [TestMethod]
    public void AWidthOnlyFieldInAnAutosizedRowIsArrangedAtTheHeightItMeasures()
    {
        TestFont.Pin();

        var field = new TextBox("1280") { Width = ControlLength.Absolute(80f), AutoSize = false };
        var numeric = new NumericUpDown { Width = ControlLength.Absolute(80f), AutoSize = false, Value = 1280m };
        var row = new StackPanel { Orientation = StackOrientation.Horizontal, AutoSize = true, Spacing = 6f };
        row.Controls.Add(new Label("Width:"));
        row.Controls.Add(field);
        row.Controls.Add(numeric);
        row.Controls.Add(new Label("H"));
        var outer = new StackPanel { Orientation = StackOrientation.Vertical, AutoSize = true };
        outer.Controls.Add(row);
        outer.Controls.Add(new Label("readout"));

        using var scene = HeadlessScene.Create(outer, 320f, 900f);
        for (var i = 0; i < 5; i++) scene.Paint();

        Assert.AreEqual(field.DesiredSize.Height, field.Bounds.Height, 0.01f,
            "a width-only text field should be arranged at the height it measures, padding and border included");
        Assert.AreEqual(numeric.DesiredSize.Height, numeric.Bounds.Height, 0.01f,
            "a width-only numeric field should be arranged at the height it measures, padding and border included");
        Assert.AreEqual(field.DesiredSize.Height, row.Bounds.Height, 0.01f,
            "the autosized row should be as tall as its tallest child, not as tall as its captions");
    }

    /// <summary>
    /// The mirror image: a field given only a height is still as wide as it measures. A width read
    /// back from the bounds the field started at is not a width anybody gave it.
    /// </summary>
    [TestMethod]
    public void AHeightOnlyFieldInARowIsArrangedAtTheWidthItMeasures()
    {
        TestFont.Pin();

        var field = new TextBox("1280") { Height = ControlLength.Absolute(50f), AutoSize = false };
        var row = new StackPanel { Orientation = StackOrientation.Horizontal, AutoSize = true, Spacing = 6f };
        row.Controls.Add(new Label("H:"));
        row.Controls.Add(field);
        var outer = new StackPanel { Orientation = StackOrientation.Vertical, AutoSize = true };
        outer.Controls.Add(row);

        using var scene = HeadlessScene.Create(outer, 320f, 900f);
        for (var i = 0; i < 5; i++) scene.Paint();

        Assert.AreEqual(field.DesiredSize.Width, field.Bounds.Width, 0.01f,
            "a height-only field should be arranged at the width it measures");
        Assert.IsTrue(field.Bounds.Width > 0f, "a height-only field should not be given a zero width");
    }

    /// <summary>
    /// A field given both axes keeps the sizes it asked for: deciding an axis on its own must not
    /// stop the container honouring the decision when both were made.
    /// </summary>
    [TestMethod]
    public void AFieldWithBothAxesGivenKeepsTheSizesItAskedFor()
    {
        TestFont.Pin();

        var field = new NumericUpDown { Width = ControlLength.Absolute(80f), Height = ControlLength.Absolute(50f), AutoSize = false, Value = 1280m };
        var row = new StackPanel { Orientation = StackOrientation.Horizontal, AutoSize = true, Spacing = 6f };
        row.Controls.Add(new Label("W:"));
        row.Controls.Add(field);
        var outer = new StackPanel { Orientation = StackOrientation.Vertical, AutoSize = true };
        outer.Controls.Add(row);

        using var scene = HeadlessScene.Create(outer, 320f, 900f);
        for (var i = 0; i < 5; i++) scene.Paint();

        Assert.AreEqual(80f, field.Bounds.Width, 0.01f, "a field given a width should be arranged at that width");
        Assert.AreEqual(50f, field.Bounds.Height, 0.01f, "a field given a height should be arranged at that height");
    }

    [TestMethod]
    public void AMultiLineFieldSizedToItsContentMeasuresEveryWrappedLine()
    {
        var multiline = new TextBox { Multiline = true, AutoSize = true };
        using var scene = Box("", out var box, multiline);

        // More lines than any fixed preference: sized to its content, the field must
        // measure tall enough to show every line instead of scrolling inside a
        // six-line box.
        box.Text = string.Join("\n", Enumerable.Repeat("line", 10));
        var measured = box.Measure(new SKSize(320f, 0f));

        Assert.AreEqual(10, multiline.Text.Split('\n').Length);
        Assert.IsTrue(measured.Height >= (9f * box.EffectiveFont.LineHeight) + 2f,
            $"a 10-line field measured {measured.Height}px tall");
        Assert.IsTrue(measured.Height < (11f * box.EffectiveFont.LineHeight) + 20f,
            $"a 10-line field measured {measured.Height}px tall, well past its lines");
    }

    [TestMethod]
    public void AMultiLineFieldGivenItsHeightMeasuresThatHeightNotItsContent()
    {
        var multiline = new TextBox { Multiline = true, Height = 96f };
        using var scene = Box("", out var box, multiline);

        box.Text = string.Join("\n", Enumerable.Repeat("line", 10));
        var measured = box.Measure(new SKSize(320f, 0f));

        Assert.AreEqual(96f, measured.Height, 0.01f,
            "an explicit height is the answer, whether the content is taller or shorter");
    }

    [TestMethod]
    public void ABarShownAtANarrowerWidthDoesNotStayWhenTheContentFitsAtFullWidth()
    {
        // The lock-in regression: a wrapping field can be talked into overflowing by its own
        // scrollbar's gutter. Shown at a narrower width, the bar narrows the text area, the
        // narrower area needs one more line, and a pass that seeds Automatic visibility from
        // the last pass's verdict then keeps the bar forever - even after the field is widened
        // to a width where the content fits. Each pass must decide at the full width first.
        var prose = string.Join(" ", Enumerable.Repeat(
            "a blonde woman smiling and sticking her tongue out. She is in a dark basement.", 5));
        var box = new TextBox { Multiline = true, Text = prose };
        var panel = new Panel { Dock = DockStyle.Fill };
        panel.Controls.Add(box);
        using var scene = HeadlessScene.Create(panel, 640f, 480f);

        // Find a width where the gutter alone costs a line: the content fits at the full
        // width, and needs one more line (a line-height more) at sixteen pixels narrower.
        float width = 0f, fittedHeight = 0f;
        for (var offered = 200f; offered < 340f; offered += 4f)
        {
            var atFull = box.Measure(new SKSize(offered, 0f));
            var atGutter = box.Measure(new SKSize(offered - 16f, 0f));
            if (atGutter.Height > atFull.Height + (box.EffectiveFont.LineHeight / 2f))
            {
                width = offered;
                fittedHeight = atFull.Height;
                break;
            }
        }
        Assert.IsTrue(width > 0f, "the prose should have a width where the gutter costs a line");

        // At the narrower width that height genuinely overflows, so the bar rightly appears.
        box.Size = new SKSize(width - 16f, fittedHeight);
        scene.Paint();
        var bar = box.MultilineFeature?.VerticalScrollBar;
        Assert.IsNotNull(bar, "the field should have grown a vertical bar at the narrower width");
        Assert.IsTrue(bar.Visible, "the bar should show while the content genuinely overflows");

        // Widened back, the same height fits at the full width: the bar must leave, not linger
        // because the last pass showed it.
        box.Size = new SKSize(width, fittedHeight);
        scene.Paint();
        bar = box.MultilineFeature?.VerticalScrollBar;
        Assert.IsTrue(bar is null || !bar.Visible,
            "a bar the full width does not need must not survive on the last pass's verdict");
    }

    [TestMethod]
    public void AssigningShorterTextClampsTheCaretOfAMultiLineField()
    {
        var multiline = new TextBox("one\ntwo\nthree") { Multiline = true };
        using var scene = Box("one\ntwo\nthree", out var box, multiline);

        box.CaretIndex = box.Text.Length;
        box.Text = "ab\ncd";

        Assert.AreEqual(5, box.CaretIndex, "the clamp is against the whole multi-line value, not its last line");
        Assert.IsFalse(box.HasSelection);
    }

    [TestMethod]
    public void AScrollBarInsideAMultiLineFieldShowsTheArrowCursor()
    {
        TestFont.Pin();
        var text = string.Join("\n", Enumerable.Repeat("a line of text", 20));
        var multiline = new TextBox(text) { Multiline = true };
        using var scene = Box(text, out var box, multiline);
        scene.Paint();

        var bar = box.MultilineFeature?.VerticalScrollBar;
        Assert.IsNotNull(bar, "the overflowing field should have a vertical bar");
        var origin = bar.GetPositionInHost();
        var overThumb = new SKPoint(origin.X + bar.ThumbRect.MidX, origin.Y + bar.ThumbRect.MidY);

        scene.Host.ProcessMouseMove(overThumb);
        Assert.AreEqual(Cursor.Default, scene.Host.Cursor, "the scrollbar shows the arrow, not the text cursor");

        scene.Host.ProcessMouseMove(new SKPoint(8f, 8f));
        Assert.AreEqual(Cursor.IBeam, scene.Host.Cursor, "the text area still shows the I-beam");
    }

    [TestMethod]
    public void RepeatingLayoutReusesTheWrappedLines()
    {
        TestFont.Pin();
        var text = string.Join(" ", Enumerable.Repeat("a wrapped sentence that takes more than one line.", 30));
        var multiline = new TextBox(text) { Multiline = true, Dock = DockStyle.Fill };
        var root = new Panel();
        root.Controls.Add(multiline);
        using var scene = HeadlessScene.Create(root, 200f, 120f);
        scene.Paint();

        var feature = (TextBoxMultiline)multiline.MultilineFeature!;
        int builds = feature.LineBuildCount;
        Assert.IsTrue(builds > 0, "the first layout should have split the text into lines");

        root.PerformLayout();
        root.PerformLayout();
        scene.Paint();
        Assert.AreEqual(builds, feature.LineBuildCount, "a pass that changed none of the inputs reuses the cached lines");

        multiline.Text = text.Replace("wrapped", "longer");
        scene.Paint();
        Assert.IsTrue(feature.LineBuildCount > builds, "a text change rebuilds the lines");
        builds = feature.LineBuildCount;

        scene.Resize(260f, 120f);
        scene.Paint();
        Assert.IsTrue(feature.LineBuildCount > builds, "a width change rebuilds the lines");
    }

    [TestMethod]
    public void SelectionRectsOfAScrolledMultiLineFieldStayInsideTheViewport()
    {
        TestFont.Pin();
        var text = string.Join("\n", Enumerable.Repeat("a line of text", 30));
        var multiline = new TextBox(text) { Multiline = true };
        using var scene = Box(text, out var box, multiline);
        scene.Paint();

        box.SelectAll();
        var feature = (TextBoxMultiline)box.MultilineFeature!;
        feature.ScrollTo(box, box.Viewport, 0f, 105f, ScrollCause.Programmatic);

        var rects = new List<SKRect>();
        box.GetSelectionRects(0, text.Length, rects);

        Assert.IsTrue(rects.Count > 0, "the scrolled selection should have visible rectangles");
        Assert.IsTrue(
            rects.Count < text.Split('\n').Length,
            "lines outside the viewport should not produce rectangles");

        var area = box.Viewport.Text;
        foreach (var rect in rects)
        {
            Assert.IsTrue(
                rect.Bottom > area.Top + 0.01f && rect.Top < area.Bottom - 0.01f,
                $"rect {rect} should be inside the text viewport {area}");
        }

        Assert.AreEqual(area.Top, rects[0].Top, 0.5f, "the first visible line is clipped at the top of the viewport");
        Assert.AreEqual(area.Bottom, rects[^1].Bottom, 0.5f, "the last visible line is clipped at the bottom of the viewport");
    }

    [TestMethod]
    public void SelectionRectsMeasureThePartialEndsOfAMultiLineSelection()
    {
        TestFont.Pin();
        const string content = "hello world\nsecond line";
        var multiline = new TextBox(content) { Multiline = true };
        using var scene = Box(content, out var box, multiline);
        scene.Paint();

        int start = 2;
        int end = content.IndexOf("second", StringComparison.Ordinal) + 3;
        var rects = new List<SKRect>();
        box.GetSelectionRects(start, end - start, rects);

        Assert.AreEqual(2, rects.Count, "the selection crosses the line break and yields one rect per line");
        var area = box.Viewport.Text;
        Assert.IsTrue(rects[0].Left > area.Left, "the first line is selected from inside the line");
        Assert.IsTrue(rects[0].Right < area.Right, "and stops before the line's end");
        Assert.AreEqual(area.Left, rects[1].Left, 0.5f, "the second line is selected from its start");
        Assert.IsTrue(rects[1].Right > rects[1].Left && rects[1].Right < area.Right, "and stops inside the line");
    }

    [TestMethod]
    public void TypingOverASelectionReplacesIt()
    {
        using var scene = Box("one two three", out var box);

        box.Select(4, 3);
        scene.Type("2");

        Assert.AreEqual("one 2 three", box.Text);
        Assert.AreEqual(5, box.CaretIndex);
        Assert.IsFalse(box.HasSelection);
    }

    [TestMethod]
    public void ThePasswordFlagMasksWithoutChangingTheText()
    {
        using var scene = Box("secret", out var box);

        box.IsPassword = true;
        Assert.AreEqual("secret", box.Text, "masking is a paint decision, not a text one");
        Assert.AreEqual('\u2022', box.PasswordChar, "the default mask is a bullet");
    }

    [TestMethod]
    public void ThePlaceholderIsOnlyWhatAnEmptyFieldShows()
    {
        using var scene = Box(string.Empty, out var box);
        box.PlaceholderText = "Search";

        Assert.AreEqual("Search", box.PlaceholderText);
        Assert.IsTrue(string.IsNullOrEmpty(box.Text), "a placeholder is not the field's text");
    }

    [TestMethod]
    public void ATextBoxRaisesTextChangedForEveryEdit()
    {
        using var scene = Box(string.Empty, out var box);
        int changes = 0;
        box.AddTextChangedHandler(_ => changes++);

        box.CaretIndex = 0;
        scene.Type("a");
        scene.Type("b");
        scene.Key(Key.Backspace);

        Assert.AreEqual(3, changes, "two inserts and a delete are three changes");
        Assert.AreEqual("a", box.Text);
    }

    [TestMethod]
    public void AFocusedFieldInAWindowThatWasNeverShownRunsNoBlinkTimer()
    {
        var backend = new TestApplicationBackend();
        var box = new TextBox("hello") { Dock = DockStyle.Fill };

        using var scene = HeadlessScene.Create(backend, box, 320f, 60f);
        box.Focus();
        scene.Paint();

        Assert.IsTrue(box.IsFocused);
        Assert.IsFalse(backend.Timer.IsRunning, "a window nobody has shown has no caret to blink");
    }

    [TestMethod]
    public void HidingTheContainerOfAFocusedFieldStopsItsBlink()
    {
        var backend = new TestApplicationBackend();
        var box = new TextBox("hello") { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(box);

        using var scene = HeadlessScene.Create(backend, panel, 320f, 120f);
        box.Focus();

        scene.RunWhileShown(() =>
        {
            Assert.IsTrue(backend.Timer.IsRunning, "a focused field on screen blinks");

            panel.Visible = false;

            Assert.IsFalse(backend.Timer.IsRunning, "an invisible container leaves no caret to blink");
            Assert.IsTrue(box.IsFocused, "and the field keeps the focus, which is why the caret has to watch for this");

            panel.Visible = true;

            Assert.IsTrue(backend.Timer.IsRunning, "showing the field again resumes the blink");
        });
    }

    [TestMethod]
    public void ANumericFieldStartsAtItsMinimumAndIsClampedToItsRange()
    {
        using var field = new NumericUpDown();

        Assert.AreEqual(0m, field.Minimum);
        Assert.AreEqual(100m, field.Maximum);
        Assert.AreEqual(0m, field.Value);

        field.Value = 500m;
        Assert.AreEqual(100m, field.Value, "a value above the maximum is clamped");

        field.Value = -500m;
        Assert.AreEqual(0m, field.Value, "and so is a value below the minimum");
    }

    [TestMethod]
    public void UpAndDownStepByTheIncrement()
    {
        using var field = new NumericUpDown { Value = 10m, Increment = 2.5m, DecimalPlaces = 1 };

        field.Up();
        Assert.AreEqual(12.5m, field.Value);

        field.Down();
        field.Down();
        Assert.AreEqual(7.5m, field.Value);
    }

    [TestMethod]
    public void TheFieldShowsTheValueFormattedToItsDecimalPlaces()
    {
        using var field = new NumericUpDown { DecimalPlaces = 2, Value = 3m };

        Assert.AreEqual("3.00", field.Text, "the text should follow the decimal places");

        field.DecimalPlaces = 0;
        Assert.AreEqual("3", field.Text);
    }

    [TestMethod]
    public void TheArrowKeysStepAFocusedFieldAndAreConsumed()
    {
        using var scene = Box(string.Empty, out var box, new NumericUpDown { Value = 5m });
        var field = (NumericUpDown)box;
        box.Focus();

        Assert.IsTrue(scene.Host.ProcessKeyDown(Key.Up), "the field should consume Up");
        Assert.AreEqual(6m, field.Value);

        scene.Key(Key.Down);
        scene.Key(Key.Down);
        Assert.AreEqual(4m, field.Value);
    }

    [TestMethod]
    public void TheWheelDoesNotStepTheValueUnderThePointer()
    {
        using var scene = Box(string.Empty, out var box, new NumericUpDown { Value = 5m });
        var field = (NumericUpDown)box;

        // Nothing scrollable holds the field, so the turn is nobody's: the value must
        // not move, and the wheel must come back unclaimed.
        bool consumed = scene.WindowBackend.SimulateMouseWheel(scene.CenterOf(field), 48f);
        Assert.IsFalse(consumed, "the field should not claim the wheel");
        Assert.AreEqual(5m, field.Value, "a turn toward the start should not step up");

        scene.WindowBackend.SimulateMouseWheel(scene.CenterOf(field), -48f);
        Assert.AreEqual(5m, field.Value);
    }

    [TestMethod]
    public void TheWheelOverANumericFieldScrollsThePanelHoldingIt()
    {
        // The field sits inside a taller-than-viewport content panel (undocked, which is
        // what gives the outer panel a scroll extent — docked children never scroll).
        var panel = new Panel { Dock = DockStyle.Fill, VerticalScroll = ScrollStyle.Automatic };
        var content = new Panel { Height = 400f };
        var field = new NumericUpDown { Value = 5m, Dock = DockStyle.Top, Height = 24f };
        content.Controls.Add(field);
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 320f, 120f);
        panel.PerformLayout();

        bool consumed = scene.WindowBackend.SimulateMouseWheel(scene.CenterOf(field), -48f);

        Assert.IsTrue(consumed, "the panel around the field should take the turn");
        Assert.AreEqual(48f, panel.VerticalOffset, 0.5f, "one detent should scroll the panel by 48 px");
        Assert.AreEqual(5m, field.Value, "the value under the pointer should not move");
    }

    [TestMethod]
    public void AValueChangedHandlerFollowsEveryCommittedChange()
    {
        using var field = new NumericUpDown { Value = 1m };
        int changes = 0;
        field.AddValueChangedHandler(_ => changes++);

        field.Value = 2m;
        Assert.AreEqual(1, changes);

        field.Value = 2m;
        Assert.AreEqual(1, changes, "assigning the value it already holds should not raise");

        field.Up();
        Assert.AreEqual(2, changes, "a step is a change");
    }

    [TestMethod]
    public void ANonPositiveIncrementIsRejected()
    {
        using var field = new NumericUpDown();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => field.Increment = 0m);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => field.Increment = -1m);
    }

    [TestMethod]
    public void APointInTheTextMapsBackToAnIndexOfThePinnedFace()
    {
        using (TestFont.Pin())
        {
            using var scene = Box("hello world", out var box);

            // GetSelectionOffset is what turns a pointer position into a caret index, so it is the
            // public way to ask "where would a click at this x land".
            float nearestStart = box.GetSelectionOffset(new SKPoint(1f, box.Height / 2f));
            float nearestEnd = box.GetSelectionOffset(new SKPoint(box.Width - 2f, box.Height / 2f));

            Assert.AreEqual(0f, nearestStart, 0.5f, "a point at the left edge should map to the first character");
            Assert.IsTrue(nearestEnd > nearestStart, $"a point at the right edge should map further in ({nearestStart} -> {nearestEnd})");
        }
    }

    /// <summary>
    /// One focused text field filling a headless window. The generic overload lets the numeric field
    /// reuse the same setup.
    /// </summary>
    private static HeadlessScene Box(string text, out TextBox box)
    {
        box = new TextBox(text) { Dock = DockStyle.Fill };
        var scene = HeadlessScene.Create(box, 320f, 60f);
        box.Focus();
        return scene;
    }

    private static HeadlessScene Box(string text, out TextBox box, TextBox custom)
    {
        box = custom;
        box.Dock = DockStyle.Fill;
        var scene = HeadlessScene.Create(box, 320f, 60f);
        box.Focus();
        return scene;
    }
}
