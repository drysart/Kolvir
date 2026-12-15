using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The rich label: runs of styled text that can be clicked, and inline controls in the middle of a
/// sentence.
/// </summary>
/// <remarks>
/// Fonts are pinned, because every assertion here is about where a piece of text landed and what a
/// point over it means.
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class RichLabelTests : HeadlessTestBase
{
    /// <summary>The size of the label's own font, which no run in these tests is drawn at.</summary>
    private const float LabelFontSize = 10f;

    /// <summary>The size of the runs a shift is supposed to resolve against.</summary>
    private const float RunFontSize = 40f;
    [TestMethod]
    public void ATextRunAndALinkBothContributeToTheText()
    {
        using var label = new RichLabel();
        var lead = label.AddText("Read the ");
        var link = label.AddLink("documentation", _ => { });
        label.AddText(" first.");

        Assert.AreEqual("Read the documentation first.", label.Text);
        Assert.AreEqual(3, label.Spans.Count);
        Assert.IsTrue(link.IsInteractive, "the middle run is a link, so it reacts to the pointer");
        Assert.IsFalse(lead.IsInteractive, "the prose around it is not");
    }

    [TestMethod]
    public void SpanAtNamesTheRunUnderAPoint()
    {
        using var culture = CultureScope.English();

        var label = new RichLabel { Dock = DockStyle.Fill };
        using (TestFont.Pin())
        {
            label.Font = new Font(TestFont.Family, 13f);
            var lead = label.AddText("ab");
            var link = label.AddLink("cd", _ => { });

            using var scene = HeadlessScene.Create(label, 200f, 40f);

            Assert.AreSame(link, label.SpanAt(PointOver(label, link)), "a point over the link's glyphs names the link");
            Assert.AreSame(lead, label.SpanAt(PointOver(label, lead)), "and a point over the prose names the prose");
        }
    }

    [TestMethod]
    public void ClickingALinkRunsItsAction()
    {
        using var culture = CultureScope.English();

        var clicked = 0;
        var label = new RichLabel { Dock = DockStyle.Fill };
        using (TestFont.Pin())
        {
            label.Font = new Font(TestFont.Family, 13f);
            var link = label.AddLink("open", _ => clicked++);

            using var scene = HeadlessScene.Create(label, 200f, 40f);

            SpanEventArgs? seen = null;
            label.AddSpanClickHandler((_, e) => seen = e);

            var point = PointOver(label, link);
            scene.Host.ProcessMouseMove(point);
            scene.ClickAt(point);

            Assert.AreEqual(1, clicked, "the span's own action should run");
            Assert.IsNotNull(seen, "and the label's span-click handler should see it");
            Assert.AreSame(link, seen!.Span);
        }
    }

    [TestMethod]
    public void AnInlineControlIsPartOfTheRun()
    {
        var button = new Button("Inline") { Width = 60f, Height = 24f };
        using var label = new RichLabel { Dock = DockStyle.Fill, Font = new Font(TestFont.Family, 13f) };
        label.AddText("before ");
        label.AddInlineControl(button);
        label.AddText(" after");

        using var scene = HeadlessScene.Create(label, 300f, 60f);

        Assert.AreSame(label, button.Parent, "an inline control is a child of the label");
        Assert.AreEqual(3, label.Spans.Count);
        Assert.IsTrue(button.Width > 0f, "and it is laid out inside the text");
        Assert.IsTrue(label.Measure(new SKSize(300f, 200f)).Width > button.Width, "the text and the control share a line");
    }

    [TestMethod]
    public void LosingAnInlineControlsSpanRemovesItFromTheRun()
    {
        var button = new Button("Inline");
        using var label = new RichLabel { Font = new Font(TestFont.Family, 13f) };
        label.AddText("a ");
        label.AddInlineControl(button);

        Assert.AreSame(label, button.Parent);

        label.ClearSpans();

        Assert.AreEqual(0, label.Spans.Count);
        Assert.IsNull(button.Parent, "clearing the runs should take the inline control back out");
    }

    [TestMethod]
    public void ARichLabelWrapsAtTheWidthItIsGiven()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel { WrapText = true, Font = new Font(TestFont.Family, 13f) };
            label.AddText("a sentence long enough to need more than one line at this width");

            float wide = label.Measure(new SKSize(600f, float.PositiveInfinity)).Height;
            float narrow = label.Measure(new SKSize(80f, float.PositiveInfinity)).Height;

            Assert.IsTrue(narrow > wide, $"wrapping at 80 px should need more lines ({wide} -> {narrow})");
        }
    }

    [TestMethod]
    public void AWrappingChildInATableIsDrawnAtTheWidthItWasMeasuredAt()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel
            {
                Text = "a sentence long enough to need more than one line at this width",
                WrapText = true,
                TableColumn = 0,
                TableRow = 0,
            };

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = Thickness.Empty,
                CellPadding = Thickness.Empty,
                ColumnStyles = { ColumnStyle.Percent(100f) },
                RowStyles = { RowStyle.AutoSize() },
                Controls = { label },
            };

            using var scene = HeadlessScene.Create(table, 300f, 400f);

            Assert.AreEqual(
                300f,
                label.Bounds.Width,
                0.5f,
                "a wrapping child draws in the cell width it was measured against, not the width of its longest line");

            Assert.AreEqual(
                label.Measure(new SKSize(label.Bounds.Width, 10_000f)).Height,
                label.Bounds.Height,
                0.5f,
                "and the height it takes is the height its own text needs at that width, so no line is cut off");
        }
    }

    [TestMethod]
    public void AChildThatDoesNotWrapStillHugsItsContentInsideATableCell()
    {
        using (TestFont.Pin())
        {
            var label = new Label { Text = "abc", TableColumn = 0, TableRow = 0, AutoSize = true };

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = Thickness.Empty,
                CellPadding = Thickness.Empty,
                ColumnStyles = { ColumnStyle.Percent(100f) },
                RowStyles = { RowStyle.AutoSize() },
                Controls = { label },
            };

            using var scene = HeadlessScene.Create(table, 300f, 400f);

            Assert.IsTrue(
                label.Bounds.Width < 100f,
                $"a label that does not wrap keeps its own size rather than the cell's, got {label.Bounds.Width}");
        }
    }

    [TestMethod]
    public void AWrappingChildInAStackIsDrawnAtTheWidthItWasMeasuredAt()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel
            {
                Text = "a sentence long enough to need more than one line at this width",
                WrapText = true,
                HorizontalAlignment = Alignment.Near,
            };

            var stack = new StackPanel
            {
                Dock = DockStyle.Fill,
                Padding = Thickness.Empty,
                Orientation = StackOrientation.Vertical,
                Controls = { label },
            };

            using var scene = HeadlessScene.Create(stack, 300f, 400f);

            Assert.AreEqual(300f, label.Bounds.Width, 0.5f, "the stack width is what it wrapped against and what it is drawn at");
            Assert.AreEqual(
                label.Measure(new SKSize(label.Bounds.Width, 10_000f)).Height,
                label.Bounds.Height,
                0.5f,
                "and its height comes from that same width");
        }
    }

    [TestMethod]
    public void WrappingAtANarrowerWidthAndBackGivesTheHeightItHad()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel
            {
                Text = "a sentence long enough to need several lines once the box it is in is narrow",
                WrapText = true,
                HorizontalAlignment = Alignment.Near,
            };

            using var scene = HeadlessScene.Create(InStack(label), 320f, 600f);

            float wide = label.Bounds.Height;

            scene.Resize(160f, 600f);
            float narrow = label.Bounds.Height;

            scene.Resize(320f, 600f);

            Assert.IsTrue(narrow > wide, $"a narrower box needs more lines ({wide} -> {narrow})");
            Assert.AreEqual(wide, label.Bounds.Height, 0.5f, "and going back to the wide box gives back the height it had");
        }
    }

    [TestMethod]
    public void ChangingTheTextLaysTheLabelOutAgain()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel { Text = "short", WrapText = true };

            using var scene = HeadlessScene.Create(InStack(label), 240f, 400f);

            float before = label.Bounds.Height;

            label.Text = LongText;
            scene.Host.PerformLayout();

            Assert.IsTrue(
                label.Bounds.Height > before,
                $"the longer text needs more room, stayed at {label.Bounds.Height} from {before}");
        }
    }

    [TestMethod]
    public void ChangingTheFontLaysTheLabelOutAgain()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel
            {
                Text = LongText,
                WrapText = true,
                Font = new Font(TestFont.Family, 13f),
            };

            using var scene = HeadlessScene.Create(InStack(label), 300f, 600f);

            float before = label.Bounds.Height;

            label.Font = new Font(TestFont.Family, 40f);
            scene.Host.PerformLayout();

            Assert.IsTrue(
                label.Bounds.Height > before,
                $"a bigger face takes more room, stayed at {label.Bounds.Height} from {before}");
        }
    }

    [TestMethod]
    public void AnInlineControlIsMeasuredAgainWhenItChangesSize()
    {
        using (TestFont.Pin())
        {
            var inline = new Panel { Padding = Thickness.Empty, AutoSize = false };
            inline.Bounds = new SKRect(0f, 0f, 40f, 20f);

            var label = new RichLabel { WrapText = true };
            label.AddText("before ");
            label.AddInlineControl(inline);
            label.AddText(" after");

            using var scene = HeadlessScene.Create(InStack(label), 300f, 400f);

            float before = label.Bounds.Height;

            inline.Height = 80f;
            scene.Host.PerformLayout();

            Assert.IsTrue(
                label.Bounds.Height > before,
                $"the taller control makes the line taller, stayed at {label.Bounds.Height} from {before}");
        }
    }

    /// <summary>A vertical stack holding one control across its width, so its height is its own.</summary>
    private static StackPanel InStack(Control child) => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        Orientation = StackOrientation.Vertical,
        Controls = { child },
    };

    /// <summary>Text that needs more than one line in any of the boxes these tests use.</summary>
    private const string LongText =
        "a sentence long enough to need more than one line at this width, with more words after it " +
        "to be sure of that, and still more words so that a wider face needs more lines again";

    [TestMethod]
    public void ARichLabelPaintsItsGlyphs()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel
            {
                Font = new Font(TestFont.Family, 13f),
                BackColor = SKColors.White,
                ForeColor = SKColors.Black,
                WrapText = false,
            };
            label.AddText("Hello");

            using var scene = HeadlessScene.Create(label, 120f, 40f);
            using var bitmap = scene.Render();

            int ink = 0;
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    if (IsInk(bitmap.GetPixel(x, y)))
                    {
                        ink++;
                    }
                }
            }

            Assert.IsTrue(ink > 20, $"the glyphs should paint ink, found {ink} dark pixels");
        }
    }

    [TestMethod]
    public void TheSkParagraphBackendLoadsWhenItsNativeIsStaged()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "kolvir_skparagraph.dll")) &&
            !File.Exists(Path.Combine(AppContext.BaseDirectory, "libkolvir_skparagraph.so")) &&
            !File.Exists(Path.Combine(AppContext.BaseDirectory, "libkolvir_skparagraph.dylib")))
        {
            Assert.Inconclusive("The SkParagraph companion native is not staged for this test run; the legacy engine is in use.");
        }

        Assert.IsTrue(SkParagraphNative.IsAvailable, $"the native companion should load: {SkParagraphNative.Diagnostic}");
        if (RichLabel.SkParagraphRequested)
        {
            Assert.IsTrue(RichLabel.SkParagraphActive, $"the opted-in SkParagraph engine should be active: {RichLabel.SkParagraphDiagnostic}");
        }
        else
        {
            Assert.IsFalse(RichLabel.SkParagraphActive, "the fragment engine should remain the default");
        }
    }

    [TestMethod]
    public void TheTextPropertyIsTheConcatenationOfItsRuns()
    {
        using var label = new RichLabel { Text = "plain text" };

        Assert.AreEqual("plain text", label.Text);
        Assert.AreEqual(1, label.Spans.Count, "assigning Text builds one run");

        label.Text = "other";
        Assert.AreEqual("other", label.Text);
        Assert.AreEqual(1, label.Spans.Count, "and assigning it again replaces the run rather than appending");
    }

    [TestMethod]
    public void AnUnassignedSpanTakesTheLabelsForeColor()
    {
        using var label = new RichLabel();
        var color = new SKColor(0x11, 0x22, 0x33);
        label.ForeColor = color;
        var span = label.AddText("inherited");

        Assert.IsTrue(span.ForeColor.TryGetValue<InheritedValue>(out _), "a span with no colour reads back as inherit");
        Assert.AreEqual(color, span.EffectiveForeColor, "it resolves to the label's effective colour");

        span.ForeColor = PropertyValue.Inherited;
        Assert.AreEqual(color, span.EffectiveForeColor, "and assigning inherit back restores the same answer");
    }

    [TestMethod]
    public void ASpanColorCanBeALiteralOrARole()
    {
        using var label = new RichLabel();
        var span = label.AddText("styled");

        var literal = new SKColor(1, 2, 3);
        span.ForeColor = literal;
        Assert.AreEqual(literal, span.EffectiveForeColor, "a literal is used as it is");

        span.ForeColor = ThemeColor.Accent;
        Assert.IsTrue(span.ForeColor.TryGetValue<ThemeColor>(out var role), "the property reports the role it was given");
        Assert.AreEqual(ThemeColor.Accent, role);
        Assert.AreEqual(Theme.ColorOf(ThemeColor.Accent), span.EffectiveForeColor, "a role is resolved when it is read");
    }

    [TestMethod]
    public void ASpanRoleIsResolvedWhenItIsReadSoAPaletteSwapRecolours()
    {
        using var label = new RichLabel();
        var span = label.AddText("themed");
        span.ForeColor = ThemeColor.MutedForeground;

        var light = span.EffectiveForeColor;
        Assert.AreEqual(Theme.MutedForeground, light, "the role is read from the current palette");

        Theme.Palette = Palette.Dark;

        Assert.AreEqual(Theme.MutedForeground, span.EffectiveForeColor, "the same span follows the new palette");
        Assert.AreNotEqual(light, span.EffectiveForeColor, "the two palettes should differ");
    }

    [TestMethod]
    public void ASpanHoverRoleIsResolvedWhenItIsReadSoAPaletteSwapRecolours()
    {
        using var label = new RichLabel();
        var span = label.AddText("themed");
        span.HoverBackColor = ThemeColor.MutedForeground;

        var light = span.EffectiveHoverBackColor;
        var lightMuted = Theme.ColorOf(ThemeColor.MutedForeground);
        Assert.AreEqual(lightMuted.Red, light.Red, "the role is read from the current palette");
        Assert.AreEqual(lightMuted.Green, light.Green);
        Assert.AreEqual(lightMuted.Blue, light.Blue);
        Assert.AreEqual(0x1A, light.Alpha, "and tinted while it is read");

        Theme.Palette = Palette.Dark;

        var dark = span.EffectiveHoverBackColor;
        var darkMuted = Theme.ColorOf(ThemeColor.MutedForeground);
        Assert.AreEqual(darkMuted.Red, dark.Red, "the same span follows the new palette");
        Assert.AreEqual(darkMuted.Green, dark.Green);
        Assert.AreEqual(darkMuted.Blue, dark.Blue);
        Assert.AreEqual(0x1A, dark.Alpha, "the tint follows the new palette too");
        Assert.AreNotEqual(light, dark, "the two palettes should differ");
    }

    [TestMethod]
    public void AnUnownedSpanTakesTheBaseForeground()
    {
        var span = new TextSpan("loose");

        Assert.IsNull(span.Owner);
        Assert.AreEqual(Theme.ColorOf(ThemeColor.Foreground), span.EffectiveForeColor);
    }

    [TestMethod]
    public void AnUnspecifiedSpanColorIsRefused()
    {
        var span = new TextSpan("bad");
#pragma warning disable KOLVIR0002 // This test is about the value the rule exists to refuse.
        span.ForeColor = default;
#pragma warning restore KOLVIR0002

        Assert.ThrowsExactly<InvalidOperationException>(
            () => _ = span.EffectiveForeColor,
            "a default-initialised union holds no case and must not be read as inherit");

#pragma warning disable KOLVIR0002 // This test is about the value the rule exists to refuse.
        span.HoverBackColor = default;
#pragma warning restore KOLVIR0002

        Assert.ThrowsExactly<InvalidOperationException>(
            () => _ = span.EffectiveHoverBackColor,
            "the hover fill refuses an unspecified union the same way");
    }

    [TestMethod]
    public void ALinkNamesTheAccentRoleForTextAndHoverBack()
    {
        using var label = new RichLabel();
        var link = label.AddLink("documentation");

        Assert.IsTrue(link.ForeColor.TryGetValue<ThemeColor>(out var textRole), "a link's colour is a role");
        Assert.AreEqual(ThemeColor.Accent, textRole);
        Assert.IsTrue(link.HoverBackColor.TryGetValue<ThemeColor>(out var hoverRole), "so is its hover fill");
        Assert.AreEqual(ThemeColor.Accent, hoverRole);
    }

    [TestMethod]
    public void ASpansHoverFillIsTransparentUntilOneIsGiven()
    {
        using var label = new RichLabel();
        var span = label.AddText("hover");

        Assert.AreEqual(SKColors.Transparent, span.EffectiveHoverBackColor, "nothing assigned is no fill");

        var literal = new SKColor(10, 20, 30);
        span.HoverBackColor = literal;
        Assert.AreEqual(literal, span.EffectiveHoverBackColor, "a literal keeps its own alpha");

        var accent = Theme.ColorOf(ThemeColor.Accent);
        span.HoverBackColor = ThemeColor.Accent;
        var tinted = span.EffectiveHoverBackColor;
        Assert.AreEqual(accent.Red, tinted.Red);
        Assert.AreEqual(accent.Green, tinted.Green);
        Assert.AreEqual(accent.Blue, tinted.Blue);
        Assert.AreEqual(0x1A, tinted.Alpha, "a role is tinted so the text stays legible");
    }

    [TestMethod]
    public void MovingASpanKeepsOwnershipAndItsInlineControlParented()
    {
        using var label = new RichLabel();
        var control = new Button();
        var text = new TextSpan("text");
        var inline = TextSpan.ForControl(control);

        label.Spans.Add(text);
        label.Spans.Add(inline);

        label.Spans.Move(1, 0);

        Assert.AreSame(inline, label.Spans[0], "the span moved");
        Assert.AreSame(text, label.Spans[1]);
        Assert.AreSame(label, inline.Owner, "a move does not unlink the span");
        Assert.AreSame(label, control.Parent, "and does not unparent its control");
        Assert.AreEqual(0, label.Controls.IndexOf(control), "the control follows the span's order");
    }

    [TestMethod]
    public void MovingASpanForwardKeepsItsInlineControlParented()
    {
        using var label = new RichLabel();
        var first = TextSpan.ForControl(new Button());
        var second = TextSpan.ForControl(new Button());
        var third = TextSpan.ForControl(new Button());

        label.Spans.AddRange(first, second, third);

        label.Spans.Move(0, 2);

        Assert.AreSame(second, label.Spans[0]);
        Assert.AreSame(third, label.Spans[1]);
        Assert.AreSame(first, label.Spans[2]);
        Assert.AreSame(label, first.Control!.Parent, "the moved control is still parented");
        Assert.AreEqual(2, label.Controls.IndexOf(first.Control!), "and moved to the end of Controls");
    }

    [TestMethod]
    public void AnExShiftResolvesAgainstTheRunsOwnFont()
    {
        using (TestFont.Pin())
        {
            var runFont = new Font(TestFont.Family, RunFontSize);

            float plain = MeasureShiftedLine(null, out _).Height;
            float raised = MeasureShiftedLine(VerticalShift.Ex(1f), out _).Height;

            AssertResolved(runFont.Realize().XHeight, raised - plain, new Font(TestFont.Family, LabelFontSize).Realize().XHeight);
        }
    }

    [TestMethod]
    public void ACapHeightShiftResolvesAgainstTheRunsOwnFont()
    {
        using (TestFont.Pin())
        {
            var runFont = new Font(TestFont.Family, RunFontSize);

            float plain = MeasureShiftedLine(null, out _).Height;
            float raised = MeasureShiftedLine(VerticalShift.CapHeight(1f), out _).Height;

            AssertResolved(runFont.Realize().CapHeight, raised - plain, new Font(TestFont.Family, LabelFontSize).Realize().CapHeight);
        }
    }

    [TestMethod]
    public void AnEmShiftResolvesAgainstTheRunsOwnFont()
    {
        using (TestFont.Pin())
        {
            float plain = MeasureShiftedLine(null, out _).Height;
            float raised = MeasureShiftedLine(VerticalShift.Em(0.5f), out _).Height;

            AssertResolved(RunFontSize * 0.5f, raised - plain, LabelFontSize * 0.5f);
        }
    }

    [TestMethod]
    public void APixelShiftIsTheSameDistanceWhateverTheFont()
    {
        using (TestFont.Pin())
        {
            float plain = MeasureShiftedLine(null, out _).Height;
            float raised = MeasureShiftedLine(VerticalShift.Pixels(7f), out _).Height;

            Assert.AreEqual(7f, raised - plain, 1.01f, "a pixel shift is not scaled by the font");
        }
    }

    [TestMethod]
    public void ARiseGrowsTheLineAboveAndADropGrowsItBelow()
    {
        using (TestFont.Pin())
        {
            var runFont = new Font(TestFont.Family, RunFontSize);
            float rise = runFont.Realize().XHeight;

            var plain = MeasureShiftedLine(null, out float plainBaseline);
            var raised = MeasureShiftedLine(VerticalShift.Ex(1f), out float raisedBaseline);

            // Positive is up: the box grows above the baseline, so the natural baseline itself sits
            // lower by the rise - and the raised glyph still starts at or below the line's top edge,
            // which is what keeps it inside the label's clip.
            Assert.AreEqual(plain.Height + rise, raised.Height, 1.01f, "a rise grows the line by the rise");
            Assert.AreEqual(plainBaseline + rise, raisedBaseline, 1.01f, "and pushes the natural baseline down with it");
            Assert.IsTrue(
                raisedBaseline - rise - runFont.BaselineOffset >= -0.01f,
                "the raised run does not paint above the top of its line");
        }
    }

    [TestMethod]
    public void ALoweredRunGrowsTheLineBelow()
    {
        using (TestFont.Pin())
        {
            float drop = new Font(TestFont.Family, RunFontSize).Realize().XHeight;

            var plain = MeasureShiftedLine(null, out float plainBaseline);
            var lowered = MeasureShiftedLine(VerticalShift.Ex(-1f), out float loweredBaseline);

            // Negative is down: the descent grows by the drop and the natural baseline stays put.
            Assert.AreEqual(plain.Height + drop, lowered.Height, 1.01f, "a drop grows the line by the drop");
            Assert.AreEqual(plainBaseline, loweredBaseline, 0.01f, "and leaves the natural baseline where it was");
        }
    }

    [TestMethod]
    public void ChangingASpansShiftLaysTheLabelOutAgain()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel { WrapText = false, Font = new Font(TestFont.Family, LabelFontSize) };
            label.AddSpan(new TextSpan("H") { FontSize = RunFontSize });
            var moved = label.AddSpan(new TextSpan("H") { FontSize = RunFontSize });

            float before = label.Measure(new SKSize(1000f, float.PositiveInfinity)).Height;

            moved.VerticalShift = VerticalShift.Ex(1f);

            float after = label.Measure(new SKSize(1000f, float.PositiveInfinity)).Height;

            Assert.IsTrue(after > before, $"the moved run needs a taller line, stayed at {after} from {before}");
        }
    }

    [TestMethod]
    public void ALoweredRunIsHitWhereItIsPainted()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel { Font = new Font(TestFont.Family, LabelFontSize), WrapText = false };
            label.AddSpan(new TextSpan("HH") { FontSize = RunFontSize });

            int clicks = 0;
            var lowered = label.AddSpan(new TextSpan("HH")
            {
                FontSize = RunFontSize,
                VerticalShift = VerticalShift.Ex(-1f),
            });
            lowered.AddClickHandler((_, _) => clicks++);

            using var scene = HeadlessScene.Create(InStack(label), 400f, 200f);

            float plainHeight = MeasureShiftedLine(null, out _).Height;
            float width = new Font(TestFont.Family, RunFontSize).MeasureWidth("HH");
            var content = label.ContentRect;
            var point = new SKPoint(content.Left + (width * 1.5f), content.Top + plainHeight + 2f);

            Assert.IsTrue(
                label.Height > plainHeight + 2f,
                "the lowered run should have grown the line past where a plain line would end");
            Assert.AreSame(lowered, label.SpanAt(point), "the grown line box covers the lowered run");
            scene.ClickAt(point);
            Assert.AreEqual(1, clicks, "and a click there reaches it");
        }
    }

    [TestMethod]
    public void ASelectionRectForALoweredRunReachesIntoTheGrownLine()
    {
        using (TestFont.Pin())
        {
            var label = new RichLabel { Font = new Font(TestFont.Family, LabelFontSize), WrapText = false };
            label.AddSpan(new TextSpan("HH") { FontSize = RunFontSize });
            label.AddSpan(new TextSpan("HH")
            {
                FontSize = RunFontSize,
                VerticalShift = VerticalShift.Ex(-1f),
            });

            using var scene = HeadlessScene.Create(InStack(label), 400f, 200f);

            float plainHeight = MeasureShiftedLine(null, out _).Height;
            var rects = new List<SKRect>();
            label.GetSelectionRects(label.Text.Length - 2, 2, rects);

            Assert.AreEqual(1, rects.Count, "the two characters form one highlight");
            Assert.IsTrue(
                rects[0].Bottom > plainHeight + 1f,
                $"the highlight should follow the lowered run down; it ended at {rects[0].Bottom} with a plain line at {plainHeight}");
        }
    }

    [TestMethod]
    public void AZeroShiftMeasuresAndPaintsExactlyLikeNoShift()
    {
        using (TestFont.Pin())
        {
            var plain = MeasureShiftedLine(null, out _);
            var zero = MeasureShiftedLine(VerticalShift.Ex(0f), out _);
            Assert.AreEqual(plain.Height, zero.Height, 0f, "a zero shift is exactly zero");
            Assert.AreEqual(plain.Width, zero.Width, 0f);

            using var without = RenderShiftedLabel(null);
            using var withZero = RenderShiftedLabel(VerticalShift.Pixels(0f));

            Assert.IsTrue(without.Pixels.AsSpan().SequenceEqual(withZero.Pixels), "and it paints the same pixels");
        }
    }

    [TestMethod]
    public void AShiftedRunsUnderlineIsDrawnAtTheShiftedBaseline()
    {
        using (TestFont.Pin())
        {
            var (plain, moved) = DecorationRows(span => span.Underline = true);

            Assert.AreEqual(
                12f,
                plain - moved,
                1.5f,
                $"the moved run's underline should be 12 pixels above the plain one; rows were {plain} and {moved}");
        }
    }

    [TestMethod]
    public void AShiftedRunsStrikethroughIsDrawnAtTheShiftedBaseline()
    {
        using (TestFont.Pin())
        {
            var (plain, moved) = DecorationRows(span => span.Strikethrough = true);

            Assert.AreEqual(
                12f,
                plain - moved,
                1.5f,
                $"the moved run's strike-through should be 12 pixels above the plain one; rows were {plain} and {moved}");
        }
    }

    /// <summary>
    /// Renders a plain run and an identical one raised 12 pixels, both carrying the decoration
    /// <paramref name="decorate"/> sets, and returns the row each run's rule sits on.
    /// </summary>
    private static (int Plain, int Moved) DecorationRows(Action<TextSpan> decorate)
    {
        var label = new RichLabel
        {
            Font = new Font(TestFont.Family, LabelFontSize),
            WrapText = false,
            BackColor = SKColors.White,
            ForeColor = SKColors.Black,
        };

        var plain = new TextSpan("HH") { FontSize = RunFontSize };
        decorate(plain);
        label.AddSpan(plain);

        var moved = new TextSpan("HH") { FontSize = RunFontSize, VerticalShift = VerticalShift.Pixels(12f) };
        decorate(moved);
        label.AddSpan(moved);

        using var scene = HeadlessScene.Create(InStack(label), 400f, 200f);
        using var bitmap = scene.Render();

        var content = label.ContentRect;
        float width = new Font(TestFont.Family, RunFontSize).MeasureWidth("HH");

        return (
            InkRow(bitmap, (int)content.Left + 2, (int)(content.Left + width) - 2),
            InkRow(bitmap, (int)(content.Left + width) + 2, (int)(content.Left + (width * 2f)) - 2));
    }

    /// <summary>
    /// The row in the horizontal band [<paramref name="x0"/>, <paramref name="x1"/>) that holds the
    /// most ink. On a run of text that is the rule a decoration paints, not the glyphs: the rule
    /// spans the run, while a row of glyphs is mostly gaps.
    /// </summary>
    private static int InkRow(SKBitmap bitmap, int x0, int x1)
    {
        int bestRow = -1;
        int bestCount = 0;

        for (int y = 0; y < bitmap.Height; y++)
        {
            int count = 0;
            for (int x = x0; x < x1; x++)
            {
                if (IsInk(bitmap.GetPixel(x, y)))
                {
                    count++;
                }
            }

            if (count > bestCount)
            {
                bestCount = count;
                bestRow = y;
            }
        }

        Assert.IsTrue(bestRow >= 0, "the band should contain the rule it is looking for");
        return bestRow;
    }

    private static bool IsInk(SKColor color) => color.Red < 128 && color.Green < 128 && color.Blue < 128;

    [TestMethod]
    public void TheHostCopyCarriesASelectedRichLabelsTextAndMarkup()
    {
        using (TestFont.Pin())
        {
            // Null restores the in-memory clipboard, so an earlier test's contents cannot answer here.
            Clipboard.Current = null!;

            var label = new RichLabel
            {
                Dock = DockStyle.Fill,
                Font = new Font(TestFont.Family, 13f),
                Selectable = true,
            };
            label.AddText("Read the ");
            label.AddSpan(new TextSpan("docs") { Bold = true });

            using var scene = HeadlessScene.Create(label, 300f, 100f);

            label.Host!.Selection.Begin(new SelectionPosition(label, 9f), new SelectionPosition(label, 13f));

            Assert.IsTrue(label.Host.CopySelection(), "the host's copy should find the selected slice");
            Assert.AreEqual("docs", Clipboard.GetText(), "the host copies the characters");
            Assert.AreEqual("<b>docs</b>", Clipboard.GetHtml(), "and the label supplies their markup");
        }
    }

    [TestMethod]
    public void TheCopyShortcutsPutTheSameThingOnTheClipboardAsTheirMenuRows()
    {
        using (TestFont.Pin())
        {
            // Null restores the in-memory clipboard, so an earlier test's contents cannot answer here.
            Clipboard.Current = null!;

            var label = new RichLabel
            {
                Dock = DockStyle.Fill,
                Font = new Font(TestFont.Family, 13f),
                Selectable = true,
            };
            label.AddText("Read the ");
            label.AddSpan(new TextSpan("docs") { Bold = true });

            using var scene = HeadlessScene.Create(label, 300f, 100f);

            label.Host!.Selection.Begin(new SelectionPosition(label, 9f), new SelectionPosition(label, 13f));

            var menu = ContextMenu.CreateCopyMenu(label.Host);
            Assert.AreEqual(2, menu.Items.Count, "the host offers both copy flavours");
            Assert.AreEqual(
                UiHost.CopySelectionShortcut.DisplayText,
                menu.Items[0].ShortcutDisplayText,
                "the Copy row's hint should be the shortcut the host dispatches");
            Assert.AreEqual(
                UiHost.CopySelectionAsPlainTextShortcut.DisplayText,
                menu.Items[1].ShortcutDisplayText,
                "and the plain row's hint should be the other one");

            Assert.IsTrue(menu.Items[0].Invoke(), "the Copy row copies");
            string? rowText = Clipboard.GetText();
            string? rowHtml = Clipboard.GetHtml();

            Clipboard.Current = null!;
            Assert.IsTrue(
                scene.Host.ProcessKeyDown(Key.C, Modifiers.Control),
                "Ctrl+C should copy what the Copy row copies");
            Assert.AreEqual(rowText, Clipboard.GetText(), "the key and the row copy the same characters");
            Assert.AreEqual(rowHtml, Clipboard.GetHtml(), "and the same markup");

            Clipboard.Current = null!;
            Assert.IsTrue(menu.Items[1].Invoke(), "the plain row copies");
            rowText = Clipboard.GetText();
            rowHtml = Clipboard.GetHtml();
            Assert.IsNull(rowHtml, "the plain flavour carries no markup");

            Clipboard.Current = null!;
            Assert.IsTrue(
                scene.Host.ProcessKeyDown(Key.C, Modifiers.Control | Modifiers.Shift),
                "Ctrl+Shift+C should copy what the plain row copies");
            Assert.AreEqual(rowText, Clipboard.GetText(), "the plain key and the plain row agree");
            Assert.AreEqual(rowHtml, Clipboard.GetHtml(), "and the plain key carries no markup either");
        }
    }

    [TestMethod]
    public void TheCopyShortcutsLeaveTheKeyAloneWhenNothingIsSelected()
    {
        using (TestFont.Pin())
        {
            Clipboard.Current = null!;

            var label = new RichLabel
            {
                Dock = DockStyle.Fill,
                Font = new Font(TestFont.Family, 13f),
                Selectable = true,
            };
            label.AddText("Read the docs");

            using var scene = HeadlessScene.Create(label, 300f, 100f);

            Assert.IsTrue(scene.Host.Selection.IsEmpty, "nothing should be selected yet");
            Assert.IsFalse(
                scene.Host.ProcessKeyDown(Key.C, Modifiers.Control),
                "with no selection the key is declined rather than swallowed");
            Assert.IsFalse(
                scene.Host.ProcessKeyDown(Key.C, Modifiers.Control | Modifiers.Shift),
                "and so is the plain shortcut");
            Assert.IsNull(Clipboard.GetText(), "nothing should reach the clipboard");
        }
    }

    [TestMethod]
    public void AFocusedTextBoxKeepsItsOwnCtrlCRatherThanCopyingTheHostSelection()
    {
        using (TestFont.Pin())
        {
            Clipboard.Current = null!;

            var panel = new Panel { Dock = DockStyle.Fill };
            var box = new TextBox { Text = "box text", Dock = DockStyle.Top };
            var label = new RichLabel
            {
                Dock = DockStyle.Top,
                Height = 40f,
                Font = new Font(TestFont.Family, 13f),
                Selectable = true,
            };
            label.AddText("Read the docs");

            panel.Controls.Add(box);
            panel.Controls.Add(label);

            using var scene = HeadlessScene.Create(panel, 300f, 200f);

            // The box's own selection is made first: starting one clears the host's control-level
            // selection, so the host selection has to be taken afterwards to exist at the same time.
            box.Select(0, 3);
            box.Focus();
            label.Host!.Selection.Begin(new SelectionPosition(label, 0f), new SelectionPosition(label, 4f));
            Assert.AreEqual("Read", label.Host.Selection.GetText(), "the host selection should be the label's");

            Assert.IsTrue(scene.Host.ProcessKeyDown(Key.C, Modifiers.Control), "the box consumes its own Ctrl+C");
            Assert.AreEqual("box", Clipboard.GetText(), "the focused box copies its own selection, not the host's");
            Assert.IsNull(Clipboard.GetHtml(), "a plain box copy carries no markup");
        }
    }

    [TestMethod]
    public void ACtrlCOnASelectionSpanningThreeControlsReachesTheHostsBubbleSide()
    {
        Clipboard.Current = null!;

        var panel = new Panel { Dock = DockStyle.Fill };
        var one = new Label { Text = "One", Dock = DockStyle.Top, Selectable = true };
        var two = new Label { Text = "Two", Dock = DockStyle.Top, Selectable = true };
        var three = new Label { Text = "Three", Dock = DockStyle.Top, Selectable = true };

        panel.Controls.Add(one);
        panel.Controls.Add(two);
        panel.Controls.Add(three);

        using var scene = HeadlessScene.Create(panel, 300f, 200f);

        // The panel has the focus and claims nothing, so the key travels the whole path and is
        // declined by every node on it - which is the only way the host's tier is reached.
        panel.Focus();

        var host = scene.Host;
        host.Selection.Begin(
            new SelectionPosition(one, 0f),
            new SelectionPosition(three, three.Text.Length));
        Assert.AreEqual(3, host.Selection.Ranges.Count, "the selection should span all three labels");
        Assert.AreEqual("One\nTwo\nThree", host.Selection.GetText(), "and cover each of them whole");

        Assert.IsTrue(
            host.ProcessKeyDown(Key.C, Modifiers.Control),
            "Ctrl+C is the host's to copy once the tree has declined it");
        Assert.AreEqual(
            "One\nTwo\nThree",
            Clipboard.GetText(),
            "the keyboard copies the aggregate the way the selection's Copy row does");
    }

    [TestMethod]
    public void AFocusedTextBoxOwnsCtrlCOverASelectionSpanningThreeOtherControls()
    {
        using (TestFont.Pin())
        {
            Clipboard.Current = null!;

            var panel = new Panel { Dock = DockStyle.Fill };
            var one = new Label { Text = "One", Dock = DockStyle.Top, Selectable = true };
            var two = new Label { Text = "Two", Dock = DockStyle.Top, Selectable = true };
            var three = new Label { Text = "Three", Dock = DockStyle.Top, Selectable = true };
            var box = new TextBox { Text = "box text", Dock = DockStyle.Top };

            panel.Controls.Add(one);
            panel.Controls.Add(two);
            panel.Controls.Add(three);
            panel.Controls.Add(box);

            using var scene = HeadlessScene.Create(panel, 300f, 240f);

            // The box's own selection is made first: starting one clears the host's control-level
            // selection, so the aggregate has to be taken afterwards to exist at the same time.
            box.Select(0, 3);
            box.Focus();

            var host = scene.Host;
            host.Selection.Begin(
                new SelectionPosition(one, 0f),
                new SelectionPosition(three, three.Text.Length));
            Assert.AreEqual(3, host.Selection.Ranges.Count, "the aggregate should span the three labels");
            Assert.AreEqual("One\nTwo\nThree", host.Selection.GetText(), "and leave the box's own text out");

            Assert.IsTrue(host.ProcessKeyDown(Key.C, Modifiers.Control), "the box consumes its own Ctrl+C");
            Assert.AreEqual(
                "box",
                Clipboard.GetText(),
                "a focused box owns Copy for its own caret, so the aggregate is never reached (D18)");
        }
    }

    [TestMethod]
    public void AFocusedTextBoxThatCopiedNothingLetsCtrlCReachTheAggregate()
    {
        Clipboard.Current = null!;

        var panel = new Panel { Dock = DockStyle.Fill };
        var one = new Label { Text = "One", Dock = DockStyle.Top, Selectable = true };
        var two = new Label { Text = "Two", Dock = DockStyle.Top, Selectable = true };
        var three = new Label { Text = "Three", Dock = DockStyle.Top, Selectable = true };
        var box = new TextBox { Text = "box text", Dock = DockStyle.Top };

        panel.Controls.Add(one);
        panel.Controls.Add(two);
        panel.Controls.Add(three);
        panel.Controls.Add(box);

        using var scene = HeadlessScene.Create(panel, 300f, 240f);

        // The box has the focus but no selection of its own - the caret alone, which is the case
        // where the box has nothing to consume and must not claim the key for that reason.
        box.Focus();
        Assert.IsFalse(box.HasSelection, "the box should have a caret and no selection");

        var host = scene.Host;
        host.Selection.Begin(
            new SelectionPosition(one, 0f),
            new SelectionPosition(three, three.Text.Length));

        Assert.IsTrue(
            host.ProcessKeyDown(Key.C, Modifiers.Control),
            "the box declined, so the host's bubble side copies the aggregate");
        Assert.AreEqual(
            "One\nTwo\nThree",
            Clipboard.GetText(),
            "a control claims a consuming command only when it performed it (D18)");
    }

    /// <summary>A shift resolved against a font the test measured itself, not the label's.</summary>
    private static void AssertResolved(float expected, float actual, float ifTheLabelFontWasUsed)
    {
        Assert.AreEqual(expected, actual, 1.01f, "the shift should resolve against the run's font");
        Assert.IsTrue(
            MathF.Abs(actual - ifTheLabelFontWasUsed) > 1.5f,
            $"the run's font resolves this to {expected} and the label's to {ifTheLabelFontWasUsed}, so {actual} cannot be both");
    }

    /// <summary>
    /// Measures one line holding two identical runs - a plain one and one moved by
    /// <paramref name="shift"/> - at a size the label itself does not use.
    /// </summary>
    private static SKSize MeasureShiftedLine(VerticalShift? shift, out float baseline)
    {
        var label = new RichLabel { WrapText = false, Font = new Font(TestFont.Family, LabelFontSize) };
        label.AddSpan(new TextSpan("H") { FontSize = RunFontSize });
        label.AddSpan(new TextSpan("H") { FontSize = RunFontSize, VerticalShift = shift });

        var size = label.Measure(new SKSize(1000f, float.PositiveInfinity));
        Assert.IsTrue(label.TryGetBaseline(size, out baseline), "the line has text, so it has a baseline");
        return size;
    }

    /// <summary>Renders one line of two runs, the second moved by <paramref name="shift"/>.</summary>
    private static SKBitmap RenderShiftedLabel(VerticalShift? shift)
    {
        var label = new RichLabel { Dock = DockStyle.Fill, Font = new Font(TestFont.Family, 13f) };
        label.AddText("H");
        label.AddSpan(new TextSpan("H") { VerticalShift = shift });

        using var scene = HeadlessScene.Create(label, 200f, 80f);
        return scene.Render();
    }

    /// <summary>
    /// The first point inside the label whose glyphs belong to <paramref name="span"/>. Searching
    /// for it keeps the assertion about hit-testing rather than about where a font put a glyph.
    /// </summary>
    [TestMethod]
    public void ALongLabelAttachingToATreePreMeasuresAndLaysOutLikeTheSynchronousPath()
    {
        using var culture = CultureScope.English();
        using (TestFont.Pin())
        {
            var panel = new Panel { Dock = DockStyle.Fill };
            var label = new RichLabel { Dock = DockStyle.Top, Font = new Font(TestFont.Family, 13f) };
            var lead = label.AddText(string.Join(" ", Enumerable.Repeat("premeasure", 60)));
            label.AddText(" and more words to make the run long enough to schedule ");

            // Suspended, so adding the label schedules the tokenize without a layout pass reaching
            // in and adopting (and so clearing) it before it can be observed.
            panel.SuspendLayout();
            panel.Controls.Add(label);
            Assert.IsTrue(label.HasPendingPreMeasure, "attaching a long label should start background tokenizing");
            panel.ResumeLayout();

            using var scene = HeadlessScene.Create(panel, 400f, 600f);

            var measured = label.Measure(new SKSize(400f, float.PositiveInfinity));
            var point = PointOver(label, lead);
            Assert.AreSame(lead, label.SpanAt(point), "the adopted fragments lay the lead run out where it belongs");

            // The same text measured synchronously - no background tokenize - must agree exactly:
            // the fragments are the same fragments either way, so every line breaks in the same place.
            var synchronous = new RichLabel { Font = new Font(TestFont.Family, 13f) };
            synchronous.AddText(string.Join(" ", Enumerable.Repeat("premeasure", 60)));
            synchronous.AddText(" and more words to make the run long enough to schedule ");
            var syncMeasured = synchronous.Measure(new SKSize(400f, float.PositiveInfinity));

            Assert.AreEqual(syncMeasured.Width, measured.Width, 0.01f, "same words, same widest line");
            Assert.AreEqual(syncMeasured.Height, measured.Height, 0.01f, "and the same number of lines");
        }
    }

    [TestMethod]
    public void ChangingTextAfterSchedulingDiscardsTheBackgroundTokenize()
    {
        using var culture = CultureScope.English();
        using (TestFont.Pin())
        {
            var panel = new Panel { Font = new Font(TestFont.Family, 13f) };
            var label = new RichLabel { Font = new Font(TestFont.Family, 13f) };
            label.AddText(string.Join(" ", Enumerable.Repeat("background measure", 18)));

            panel.SuspendLayout();
            panel.Controls.Add(label);
            Assert.IsTrue(label.HasPendingPreMeasure);
            panel.ResumeLayout();

            label.Text = "short";

            using var scene = HeadlessScene.Create(panel, 400f, 200f);

            var afterChange = label.Measure(new SKSize(400f, float.PositiveInfinity));
            Assert.AreEqual("short", label.Text);
            Assert.IsTrue(afterChange.Width < 100f, $"the layout uses the new text, not the scheduled one ({afterChange.Width}px wide)");
        }
    }

    [TestMethod]
    public void NewlinesInsideASpanKeepTheirWordsOnTheirOwnLines()
    {
        using var culture = CultureScope.English();
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, 13f);
            float widest = MathF.Max(font.MeasureWidth("alpha"), font.MeasureWidth("beta"));

            foreach (var text in new[] { "alpha\nbeta", "alpha\r\nbeta" })
            {
                var label = new RichLabel { Font = font, WrapText = true };
                label.AddText(text);

                var measured = label.Measure(new SKSize(480f, float.PositiveInfinity));
                Assert.AreEqual(widest, measured.Width, 1f, "the word before the break keeps its own line");
                Assert.IsTrue(measured.Height > 2f * font.LineHeight * 0.9f, "and the text after the break is on a second line");
            }

            // A long label schedules background tokenizing, whose fragments come from the same
            // builder: breaks inside a span must order the same way there.
            var panel = new Panel { Font = font };
            var background = new RichLabel { Font = font, WrapText = true };
            var leadSpan = background.AddText("alpha\n" + string.Join(" ", Enumerable.Repeat("word", 80)));

            panel.SuspendLayout();
            panel.Controls.Add(background);
            Assert.IsTrue(background.HasPendingPreMeasure, "the long multi-line label schedules");
            panel.ResumeLayout();

            using var scene = HeadlessScene.Create(panel, 480f, 600f);
            var backgroundMeasured = background.Measure(new SKSize(480f, float.PositiveInfinity));
            Assert.AreSame(leadSpan, background.SpanAt(PointOver(background, leadSpan)), "the pre-measured run still hit-tests in reading order");
            Assert.IsTrue(backgroundMeasured.Height > 2f * font.LineHeight, "and its break still starts a new line");
        }
    }

    [TestMethod]
    public void ALabelWithAnInlineControlNeverPreMeasures()
    {
        using var culture = CultureScope.English();
        using (TestFont.Pin())
        {
            var panel = new Panel { Font = new Font(TestFont.Family, 13f) };
            var label = new RichLabel { Font = new Font(TestFont.Family, 13f) };
            label.AddText(string.Join(" ", Enumerable.Repeat("control", 60)));
            label.AddInlineControl(new Button("Inline"));

            panel.Controls.Add(label);

            Assert.IsFalse(label.HasPendingPreMeasure, "measuring an inline control is UI-thread work, so nothing is scheduled");

            using var scene = HeadlessScene.Create(panel, 400f, 300f);
            Assert.IsTrue(label.Measure(new SKSize(400f, float.PositiveInfinity)).Height > 0f, "and the label still lays out");
        }
    }

    private static SKPoint PointOver(RichLabel label, TextSpan span)
    {
        var rect = label.ContentRect;

        for (float y = rect.Top + 1f; y < MathF.Min(rect.Bottom, rect.Top + 60f); y += 1f)
        {
            for (float x = rect.Left + 1f; x < rect.Right; x += 1f)
            {
                var point = new SKPoint(x, y);
                if (ReferenceEquals(label.SpanAt(point), span))
                {
                    return point;
                }
            }
        }

        Assert.Fail("the label has no point over the requested run");
        return default;
    }
}
