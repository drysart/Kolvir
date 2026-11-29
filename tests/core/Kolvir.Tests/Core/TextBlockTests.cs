using Kolvir;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The trimming arithmetic: what a block of text measures, where its first baseline sits and what it
/// paints, with and without a <see cref="TextBoxSpec"/>.
/// </summary>
/// <remarks>
/// <para>
/// The default is the test that matters most. If trimming's default were anything but "nothing", every
/// label in every application would resize, so the default is compared against the arithmetic that was
/// in the renderer before the feature - not against a second call to the new code - and compared bit
/// for bit rather than to a tolerance.
/// </para>
/// <para>
/// The absolute numbers come from the embedded face at 16 px, whose metrics are the same on every
/// platform because the bytes are the same bytes: ascent 16.4, descent 4.4, leading 0, cap height
/// 11.168 and x-height 8.256.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class TextBlockTests : HeadlessTestBase
{
    private const float Tolerance = 0.001f;

    /// <summary>The embedded face at 16 px, which is where every absolute number below comes from.</summary>
    private const float Size = 16f;

    [TestMethod]
    public void TheDefaultMeasuresExactlyWhatItDidBefore()
    {
        string[] texts =
        [
            "Hello",
            "one\ntwo",
            "one\r\ntwo\r\nthree",
            "the quick brown fox jumps over the lazy dog",
        ];

        foreach (var font in FontShapes())
        {
            foreach (string text in texts)
            {
                foreach ((float width, bool wrap) in new[] { (float.PositiveInfinity, false), (40f, true) })
                {
                    var measured = TextRenderer.Measure(text, font, width, wrap);

                    AssertSameBits(
                        OldHeight(text, font, width, wrap),
                        measured.Height,
                        $"{font.FamilyName} {font.Size} '{text}' wrap {wrap}: the untrimmed height");
                }
            }
        }

        Assert.AreEqual(SKSize.Empty, TextRenderer.Measure(string.Empty, new Font(16f), 100f, false));
    }

    [TestMethod]
    public void TheDefaultReportsTheBaselineItDidBefore()
    {
        var bounds = new SKRect(3f, 5f, 203f, 57f);

        foreach (var font in FontShapes())
        {
            foreach (var alignment in Enum.GetValues<ContentAlignment>())
            {
                for (int lines = 1; lines <= 3; lines++)
                {
                    float expected = OldBlockTop(bounds, font, lines, alignment) + font.BaselineOffset;

                    AssertSameBits(
                        expected,
                        TextRenderer.GetBlockBaseline(bounds, font, lines, alignment),
                        $"{font.FamilyName} {font.Size}, {alignment}, {lines} line(s)");
                }
            }
        }
    }

    [TestMethod]
    public void TheDefaultPaintsTheBitmapItDidBefore()
    {
        var font = new Font(TestFont.Family, 13f);
        var bounds = new SKRect(2f, 3f, 98f, 61f);

        foreach (var alignment in new[]
                 {
                     ContentAlignment.TopLeft,
                     ContentAlignment.MiddleCenter,
                     ContentAlignment.BottomRight,
                 })
        {
            using var painted = PaintWithRenderer("two\nlines and a longer one that wraps", font, bounds, alignment, wrap: true);
            using var byHand = PaintByHand("two\nlines and a longer one that wraps", font, bounds, alignment, wrap: true);

            CollectionAssert.AreEqual(byHand.Bytes, painted.Bytes, $"the default ink differs at {alignment}");
        }
    }

    [TestMethod]
    public void OneLineTrimsToTheWorkedNumbers()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, Size);
            var realized = font.Realize();

            // The metrics the worked example is about, pinned so a Skia change is caught here rather
            // than somewhere a number quietly moved.
            Assert.AreEqual(16.4f, realized.Ascent, 0.01f);
            Assert.AreEqual(4.4f, realized.Descent, 0.01f);
            Assert.AreEqual(0f, realized.Leading, 0.01f);
            Assert.AreEqual(20.8f, font.LineHeight, 0.01f);
            Assert.AreEqual(11.168f, realized.CapHeight, 0.01f);
            Assert.AreEqual(8.256f, realized.XHeight, 0.01f);

            const float Infinity = float.PositiveInfinity;

            Assert.AreEqual(20.8f, TextRenderer.Measure("Hello", font, Infinity, false).Height, 0.01f, "as normal");
            Assert.AreEqual(
                11.168f,
                TextRenderer.Measure("Hello", font, Infinity, false, TextBoxSpec.Parse("trim-both cap alphabetic")).Height,
                0.01f,
                "as trim-both cap alphabetic");
            Assert.AreEqual(
                8.256f,
                TextRenderer.Measure("Hello", font, Infinity, false, TextBoxSpec.Parse("trim-both ex alphabetic")).Height,
                0.01f,
                "as trim-both ex alphabetic");
        }
    }

    [TestMethod]
    public void EveryTrimAndEdgeIsTheNumberItSays()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, Size);
            var realized = font.Realize();
            const float Infinity = float.PositiveInfinity;

            (string Spec, float Expected)[] cases =
            [
                // Untrimmed outer edges: the ascent above and the descent plus leading below.
                ("normal", realized.Ascent + realized.Descent + realized.Leading),
                ("none cap alphabetic", realized.Ascent + realized.Descent + realized.Leading),

                // A trimmed start keeps the end's font metrics.
                ("trim-start", realized.Ascent + realized.Descent + realized.Leading),
                ("trim-start text", realized.Ascent + realized.Descent + realized.Leading),
                ("trim-start cap", realized.CapHeight + realized.Descent + realized.Leading),
                ("trim-start ex", realized.XHeight + realized.Descent + realized.Leading),

                // A trimmed end keeps the start's.
                ("trim-end", realized.Ascent + realized.Descent + realized.Leading),
                ("trim-end text alphabetic", realized.Ascent),
                ("trim-end text", realized.Ascent + realized.Descent),

                // Both, every pair the grammar allows.
                ("trim-both", realized.Ascent + realized.Descent + realized.Leading),
                ("text text", realized.Ascent + realized.Descent + realized.Leading),
                ("text alphabetic", realized.Ascent),
                ("cap text", realized.CapHeight + realized.Descent),
                ("cap alphabetic", realized.CapHeight),
                ("ex text", realized.XHeight + realized.Descent),
                ("ex alphabetic", realized.XHeight),
            ];

            foreach ((string spec, float expected) in cases)
            {
                float height = TextRenderer.Measure("Hello", font, Infinity, false, TextBoxSpec.Parse(spec)).Height;
                Assert.AreEqual(expected, height, Tolerance, $"'{spec}'");
            }
        }
    }

    [TestMethod]
    public void TrimmingMovesOnlyTheOuterEdges()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, Size);
            var realized = font.Realize();
            const float Infinity = float.PositiveInfinity;
            var trimmed = TextBoxSpec.Parse("cap alphabetic");

            float one = TextRenderer.Measure("one", font, Infinity, false, trimmed).Height;
            float two = TextRenderer.Measure("one\ntwo", font, Infinity, false, trimmed).Height;
            float three = TextRenderer.Measure("one\ntwo\nthree", font, Infinity, false, trimmed).Height;

            Assert.AreEqual(realized.CapHeight, one, Tolerance);
            Assert.AreEqual(font.LineHeight, two - one, Tolerance, "each further line adds exactly one step");
            Assert.AreEqual(font.LineHeight, three - two, Tolerance);

            float untrimmed = TextRenderer.Measure("one\ntwo\nthree", font, Infinity, false).Height;
            Assert.AreEqual(3f * font.LineHeight, untrimmed, Tolerance);
            Assert.AreEqual(
                (realized.Ascent + realized.Descent + realized.Leading) - realized.CapHeight,
                untrimmed - three,
                Tolerance,
                "three trimmed lines are shorter by exactly the ascender room the first line gives up");

            // The first baseline sits at the trimmed start edge, so the block's top edge and the
            // first line's ink still agree.
            var bounds = new SKRect(0f, 0f, 100f, three);
            Assert.AreEqual(realized.CapHeight, TextRenderer.GetBlockBaseline(bounds, font, 3, ContentAlignment.TopLeft, trimmed), Tolerance);
        }
    }

    [TestMethod]
    public void LineHeightSetsTheStepAndNotTheEdges()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, Size);
            var realized = font.Realize();
            const float Infinity = float.PositiveInfinity;
            const string ThreeLines = "one\ntwo\nthree";

            float untrimmed = TextRenderer.Measure(ThreeLines, font, Infinity, false, lineHeight: 30f).Height;
            Assert.AreEqual((2f * 30f) + realized.Ascent + realized.Descent + realized.Leading, untrimmed, Tolerance,
                "the step moves the lines and the font still owns the outer edges");

            float trimmed = TextRenderer.Measure(
                ThreeLines,
                font,
                Infinity,
                false,
                TextBoxSpec.Parse("cap alphabetic"),
                30f).Height;

            Assert.AreEqual((2f * 30f) + realized.CapHeight, trimmed, Tolerance);

            // The first baseline is a fixed distance below the top of the block whatever the step is.
            var bounds = new SKRect(0f, 0f, 100f, trimmed);
            Assert.AreEqual(
                realized.CapHeight,
                TextRenderer.GetBlockBaseline(bounds, font, 3, ContentAlignment.TopLeft, TextBoxSpec.Parse("cap alphabetic"), 30f),
                Tolerance);
        }
    }

    [TestMethod]
    public void AFaceThatReportsNoCapOrXHeightFallsBackToAProportionOfTheAscent()
    {
        float cap = RealizedFont.CapHeightOf(reported: 0f, ascent: 20f);
        float x = RealizedFont.XHeightOf(reported: 0f, capHeight: cap);

        Assert.AreEqual(14f, cap, Tolerance, "seven tenths of the ascent");
        Assert.AreEqual(9.8f, x, Tolerance, "seven tenths of the cap height, not of anything else");
    }

    [TestMethod]
    public void AReportedCapOrXHeightIsUsedAsItIs()
    {
        float cap = RealizedFont.CapHeightOf(reported: 11.5f, ascent: 20f);

        Assert.AreEqual(11.5f, cap, Tolerance, "a reported cap height is not adjusted");
        Assert.AreEqual(8.25f, RealizedFont.XHeightOf(reported: 8.25f, capHeight: cap), Tolerance);

        float guessed = RealizedFont.CapHeightOf(reported: 0f, ascent: 20f);
        Assert.AreEqual(
            8.25f,
            RealizedFont.XHeightOf(reported: 8.25f, capHeight: guessed),
            Tolerance,
            "a reported x-height wins even when the cap height had to be guessed");
    }

    [TestMethod]
    public void ANegativeCapOrXHeightFallsBackLikeAZero()
    {
        float cap = RealizedFont.CapHeightOf(reported: -1f, ascent: 20f);

        Assert.AreEqual(14f, cap, Tolerance, "a negative height is not a measurement either");
        Assert.AreEqual(9.8f, RealizedFont.XHeightOf(reported: -1f, capHeight: cap), Tolerance);
    }

    [TestMethod]
    public void ALabelMeasuresToTheTrimAndReportsTheTrimmedBaseline()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, Size);
            var cap = font.Realize().CapHeight;

            var trimmed = new Label("Hello")
            {
                Font = font,
                TextAlign = ContentAlignment.TopLeft,
                TextBoxSpec = "cap alphabetic",
            };

            var size = trimmed.Measure(new SKSize(200f, 200f));
            Assert.AreEqual(MathF.Ceiling(cap), size.Height, Tolerance, "the box is the cap height, rounded up for layout");

            Assert.IsTrue(trimmed.TryGetBaseline(size, out float baseline));
            Assert.AreEqual(cap, baseline, Tolerance, "the baseline is the trimmed top edge, not the ascent");

            var normal = new Label("Hello") { Font = font, TextAlign = ContentAlignment.TopLeft };
            var normalSize = normal.Measure(new SKSize(200f, 200f));

            Assert.AreEqual(MathF.Ceiling(font.LineHeight), normalSize.Height, Tolerance);
            Assert.IsTrue(normal.TryGetBaseline(normalSize, out float normalBaseline));
            Assert.AreEqual(font.BaselineOffset, normalBaseline, Tolerance);
        }
    }

    [TestMethod]
    public void AnEqualAssignmentInvalidatesNothingAndAChangedOneRemeasures()
    {
        using (TestFont.Pin())
        {
            var label = new CountingLabel("Hello") { Font = new Font(TestFont.Family, Size), AutoSize = false };
            var available = new SKSize(200f, 200f);

            label.Measure(available);
            int measured = label.Measures;
            Assert.AreEqual(1, measured);

            label.TextBoxSpec = TextBoxSpec.Normal;
            label.Measure(available);
            Assert.AreEqual(measured, label.Measures, "assigning the value it already has costs nothing");

            label.TextBoxSpec = "cap alphabetic";
            float trimmed = label.Measure(available).Height;
            Assert.AreEqual(measured + 1, label.Measures, "a different value drops the remembered measurement");

            var plain = new Label("Hello") { Font = new Font(TestFont.Family, Size) };
            Assert.IsTrue(trimmed < plain.Measure(available).Height, "and the label genuinely measures shorter");

            label.LineHeight = 40f;
            Assert.AreEqual(40f, label.LineHeight);
        }
    }

    [TestMethod]
    public void AButtonHasTheOldBoxAndBaselineAtNormal()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, 24f);
            var button = new Button("Go") { Font = font };
            var size = button.Measure(new SKSize(400f, 400f));

            Assert.AreEqual(
                MathF.Max(32f, MathF.Ceiling(font.LineHeight) + button.Padding.Vertical),
                size.Height,
                Tolerance,
                "the preferred height the button always had");

            var content = Geometry.Deflate(new SKRect(0f, 0f, size.Width, size.Height), button.Padding);
            float oldBaseline = content.Top + ((content.Height - font.LineHeight) / 2f) + font.BaselineOffset;

            AssertSameBits(oldBaseline, BaselineOf(button, size), "the default ink sits exactly where it did");
        }
    }

    [TestMethod]
    public void AButtonHonoursATrimmedBox()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, 24f);
            var realized = font.Realize();

            var normal = new Button("Go") { Font = font };
            var trimmed = new Button("Go") { Font = font, TextBoxSpec = "cap alphabetic" };

            float normalHeight = normal.Measure(new SKSize(400f, 400f)).Height;
            var size = trimmed.Measure(new SKSize(400f, 400f));

            Assert.AreEqual(
                MathF.Max(32f, MathF.Ceiling(realized.CapHeight) + trimmed.Padding.Vertical),
                size.Height,
                Tolerance,
                "the box is the cap height and the padding, with nothing above or below the capitals");

            Assert.IsTrue(size.Height < normalHeight, "a button is where the ascender slack hurts most");

            var content = Geometry.Deflate(new SKRect(0f, 0f, size.Width, size.Height), trimmed.Padding);
            float expected = content.Top + ((content.Height - realized.CapHeight) / 2f) + realized.CapHeight;

            Assert.AreEqual(expected, BaselineOf(trimmed, size), Tolerance,
                "the reported baseline is where the trimmed block puts the ink");
        }
    }

    [TestMethod]
    public void AToggleHasTheOldBoxAndBaselineAtNormal()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, 24f);
            var check = new CheckBox("Check") { Font = font };
            var size = check.Measure(new SKSize(500f, 400f));

            Assert.AreEqual(
                MathF.Max(24f, MathF.Ceiling(MathF.Max(check.GlyphSize, font.LineHeight)) + check.Padding.Vertical),
                size.Height,
                Tolerance,
                "the preferred height the toggle always had");

            var content = new SKRect(
                check.Padding.Left + check.GlyphSize + check.GlyphGap,
                0f,
                size.Width - check.Padding.Right,
                size.Height);

            float oldBaseline = content.Top + ((content.Height - font.LineHeight) / 2f) + font.BaselineOffset;

            AssertSameBits(oldBaseline, BaselineOf(check, size), "the default ink sits exactly where it did");
        }
    }

    [TestMethod]
    public void AToggleHonoursATrimmedBox()
    {
        using (TestFont.Pin())
        {
            var font = new Font(TestFont.Family, 24f);
            var realized = font.Realize();

            var normal = new CheckBox("Check") { Font = font };
            var trimmed = new CheckBox("Check") { Font = font, TextBoxSpec = "cap alphabetic" };

            float normalHeight = normal.Measure(new SKSize(500f, 400f)).Height;
            var size = trimmed.Measure(new SKSize(500f, 400f));

            Assert.AreEqual(
                MathF.Max(24f, MathF.Ceiling(MathF.Max(trimmed.GlyphSize, realized.CapHeight)) + trimmed.Padding.Vertical),
                size.Height,
                Tolerance,
                "the label's box is trimmed while the glyph still sets a floor");

            Assert.IsTrue(size.Height < normalHeight, "the toggle measures shorter than its full line box");

            var label = new SKRect(
                trimmed.Padding.Left + trimmed.GlyphSize + trimmed.GlyphGap,
                0f,
                size.Width - trimmed.Padding.Right,
                size.Height);

            float expected = label.Top + ((label.Height - realized.CapHeight) / 2f) + realized.CapHeight;

            Assert.AreEqual(expected, BaselineOf(trimmed, size), Tolerance,
                "the reported baseline is where the trimmed block puts the ink");
        }
    }

    /// <summary>Every font shape a caller can reach without installing anything: sizes, weights, slants.</summary>
    private static Font[] FontShapes() =>
    [
        new Font(TestFont.Family, 9f),
        new Font(TestFont.Family, 13f),
        new Font(TestFont.Family, Size),
        new Font(TestFont.Family, 21.5f),
        new Font(TestFont.Family, 13f, bold: true),
        new Font(TestFont.Family, 16f, italic: true),
        new Font(13f),
        new Font(20f, bold: true),
    ];

    /// <summary>The height the renderer reported before a trim existed: the line count times the line height.</summary>
    private static float OldHeight(string text, Font font, float maxWidth, bool wrap) =>
        TextRenderer.BuildTextLines(text, font, maxWidth, wrap).Count * font.LineHeight;

    /// <summary>The block top the renderer computed before a trim existed.</summary>
    private static float OldBlockTop(SKRect bounds, Font font, int lineCount, ContentAlignment alignment)
    {
        float blockHeight = lineCount * font.LineHeight;
        return alignment switch
        {
            ContentAlignment.MiddleLeft or ContentAlignment.MiddleCenter or ContentAlignment.MiddleRight
                => bounds.Top + ((bounds.Height - blockHeight) / 2f),
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight
                => bounds.Bottom - blockHeight,
            _ => bounds.Top,
        };
    }

    /// <summary>Paints through the renderer's current entry point, which takes the trimming parameters.</summary>
    private static SKBitmap PaintWithRenderer(string text, Font font, SKRect bounds, ContentAlignment alignment, bool wrap)
    {
        var bitmap = NewBitmap();
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            TextRenderer.Draw(canvas, text, font, SKColors.Black, bounds, alignment, wrap);
            canvas.Flush();
        }

        return bitmap;
    }

    /// <summary>Paints the way the renderer did before the trimming parameters existed.</summary>
    private static SKBitmap PaintByHand(string text, Font font, SKRect bounds, ContentAlignment alignment, bool wrap)
    {
        var lines = TextRenderer.BuildTextLines(text, font, bounds.Width, wrap);
        float lineHeight = font.LineHeight;
        float blockBaseline = OldBlockTop(bounds, font, lines.Count, alignment) + font.BaselineOffset;

        var bitmap = NewBitmap();
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);

            using var paint = new SKPaint
            {
                Color = SKColors.Black,
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
            };

            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                float x = TextRenderer.GetLineLeft(bounds, font, line.Text, alignment);
                font.Realize().DrawText(canvas, line.Text, x, blockBaseline + (i * lineHeight), paint);
            }

            canvas.Flush();
        }

        return bitmap;
    }

    private static SKBitmap NewBitmap() =>
        new(new SKImageInfo(120, 80, SKColorType.Bgra8888, SKAlphaType.Premul));

    /// <summary>The first-line baseline a control reports, in its own coordinates.</summary>
    private static float BaselineOf(Control control, SKSize size)
    {
        Assert.IsTrue(
            control.TryGetBaseline(size, out float baseline),
            $"{control.GetType().Name} did not report a baseline at {size}");

        return baseline;
    }

    private static void AssertSameBits(float expected, float actual, string message) =>
        Assert.AreEqual(
            BitConverter.SingleToInt32Bits(expected),
            BitConverter.SingleToInt32Bits(actual),
            $"{message}: expected {expected:R}, got {actual:R}");

    /// <summary>A label that counts how many times it was asked to measure its content.</summary>
    private sealed class CountingLabel : Label
    {
        public CountingLabel(string text)
            : base(text)
        {
        }

        public int Measures { get; private set; }

        protected override SKSize MeasureContent(SKSize availableSize)
        {
            Measures++;
            return base.MeasureContent(availableSize);
        }
    }
}
