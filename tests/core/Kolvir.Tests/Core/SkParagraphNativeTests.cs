using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// Direct checks of the SkParagraph companion library's C ABI contract and thread ownership model.
/// The managed RichLabel tests exercise layout, painting and hit testing; these pin the native
/// boundary that makes the parallel pre-measure path safe.
/// </summary>
[TestClass]
[TestCategory("Headless")]
public sealed class SkParagraphNativeTests
{
    [TestMethod]
    public void ConcurrentParagraphsOnPerThreadCollectionsShapeAndPaint()
    {
        if (!SkParagraphNative.IsAvailable)
        {
            Assert.Inconclusive($"The SkParagraph companion native is not staged: {SkParagraphNative.Diagnostic}");
        }

        TestFont.Register();
        var failures = new ConcurrentBag<string>();

        Parallel.For(
            0,
            64,
            new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i =>
            {
                try
                {
                    IntPtr collection = SkParagraphNative.GetCollection();
                    Assert.AreNotEqual(IntPtr.Zero, collection, "each worker should get a collection");

                    IntPtr builder = SkParagraphNative.CreateBuilder(
                        collection,
                        TestFont.Family,
                        13f,
                        0,
                        0f);
                    Assert.AreNotEqual(IntPtr.Zero, builder);

                    string text = i % 2 == 0
                        ? "concurrent shaping " + i
                        : "parallel paragraph " + i + " with more words to wrap";
                    var style = new SkParagraphNative.KspTextStyle
                    {
                        StructSize = (uint)Marshal.SizeOf<SkParagraphNative.KspTextStyle>(),
                        FontSize = 13f + (i % 3),
                        Weight = i % 2 == 0 ? 700 : 400,
                        Italic = i % 3 == 0 ? 1 : 0,
                        Color = 0xFF112233u,
                    };

                    Assert.IsTrue(SkParagraphNative.AddText(builder, ToUtf16(text), style, TestFont.Family));

                    IntPtr paragraph = SkParagraphNative.ksp_builder_build(builder);
                    SkParagraphNative.ksp_builder_destroy(builder);
                    Assert.AreNotEqual(IntPtr.Zero, paragraph);

                    try
                    {
                        SkParagraphNative.ksp_paragraph_layout(paragraph, 95f + (i % 5) * 15f);
                        Assert.AreEqual(1, SkParagraphNative.ksp_paragraph_get_metrics(paragraph, out var metrics));
                        Assert.IsTrue(metrics.LineCount > 0, "the paragraph should have at least one line");
                        Assert.IsTrue(metrics.Height > 0f, "the paragraph should have a positive height");
                        Assert.AreEqual(1, SkParagraphNative.ksp_paragraph_record_paint(paragraph));
                        Assert.IsTrue(
                            SkParagraphNative.ksp_paragraph_get_paint_run_count(paragraph) > 0,
                            "the paragraph should record at least one glyph run");

                        // Relayout to a different width transfers no ownership; it must stay consistent.
                        SkParagraphNative.ksp_paragraph_layout(paragraph, 60f);
                        Assert.AreEqual(1, SkParagraphNative.ksp_paragraph_get_metrics(paragraph, out var narrow));
                        Assert.IsTrue(narrow.LineCount >= metrics.LineCount);
                    }
                    finally
                    {
                        SkParagraphNative.ksp_paragraph_destroy(paragraph);
                    }
                }
                catch (Exception exception)
                {
                    failures.Add(exception.ToString());
                }
            });

        Assert.IsTrue(failures.IsEmpty, string.Join(Environment.NewLine, failures));
    }

    [TestMethod]
    public void DestroyingAParagraphReleasesTheNativeHandle()
    {
        if (!SkParagraphNative.IsAvailable)
        {
            Assert.Inconclusive($"The SkParagraph companion native is not staged: {SkParagraphNative.Diagnostic}");
        }

        TestFont.Register();
        IntPtr collection = SkParagraphNative.GetCollection();
        Assert.AreNotEqual(IntPtr.Zero, collection);

        long before = SkParagraphNative.ksp_debug_live_paragraph_count();
        IntPtr builder = SkParagraphNative.CreateBuilder(collection, TestFont.Family, 13f, 0, 0f);
        Assert.AreNotEqual(IntPtr.Zero, builder);
        var style = new SkParagraphNative.KspTextStyle
        {
            StructSize = (uint)Marshal.SizeOf<SkParagraphNative.KspTextStyle>(),
            FontSize = 13f,
            Weight = 400,
            Color = 0xFF000000u,
        };
        Assert.IsTrue(SkParagraphNative.AddText(builder, ToUtf16("lifetime"), style, TestFont.Family));
        IntPtr paragraph = SkParagraphNative.ksp_builder_build(builder);
        SkParagraphNative.ksp_builder_destroy(builder);
        Assert.AreNotEqual(IntPtr.Zero, paragraph);
        Assert.AreEqual(before + 1, SkParagraphNative.ksp_debug_live_paragraph_count());

        SkParagraphNative.ksp_paragraph_destroy(paragraph);
        Assert.AreEqual(before, SkParagraphNative.ksp_debug_live_paragraph_count());
    }

    [TestMethod]
    public void ParallelRichLabelLayoutsAgreeWithSerialLayouts()
    {
        if (!RichLabel.SkParagraphActive)
        {
            Assert.Inconclusive($"The SkParagraph engine is off by default; set KOLVIR_RICHLABEL_SKPARAGRAPH=1 to exercise it: {RichLabel.SkParagraphDiagnostic}");
        }

        using var culture = CultureScope.English();
        using var pin = TestFont.Pin();

        const int count = 48;
        var labels = new RichLabel[count];
        for (int i = 0; i < count; i++)
        {
            var label = new RichLabel
            {
                Font = new Font(TestFont.Family, 13f),
                WrapText = true,
            };
            label.AddText("label " + i + " ");
            label.AddSpan(new TextSpan("styled words with more length ") { Bold = i % 2 == 0 });
            label.AddText("that wrap across several lines for concurrent measurement");
            labels[i] = label;
        }

        var serial = new SKSize[count];
        for (int i = 0; i < count; i++)
        {
            serial[i] = labels[i].Measure(new SKSize(180f + (i % 4) * 30f, float.PositiveInfinity));
            labels[i].Bounds = new SKRect(0f, 0f, serial[i].Width, serial[i].Height);
        }

        try
        {
            Parallel.For(
                0,
                count,
                new ParallelOptions { MaxDegreeOfParallelism = 8 },
                i =>
                {
                    // Measure and selection both build/read a layout; each label owns its paragraphs.
                    var size = labels[i].Measure(new SKSize(180f + (i % 4) * 30f, float.PositiveInfinity));
                    Assert.AreEqual(serial[i].Width, size.Width, 0.01f);
                    Assert.AreEqual(serial[i].Height, size.Height, 0.01f);
                    var rects = new List<SKRect>();
                    labels[i].GetSelectionRects(0, 12, rects);
                    Assert.IsTrue(rects.Count > 0, "a non-empty selection should produce highlight rects");
                });
        }
        finally
        {
            foreach (var label in labels)
            {
                label.Dispose();
            }
        }
    }

    [TestMethod]
    public void ManyStyleSpanPreMeasureAgreesWithSynchronousLayout()
    {
        if (!RichLabel.SkParagraphActive)
        {
            Assert.Inconclusive($"The SkParagraph engine is off by default; set KOLVIR_RICHLABEL_SKPARAGRAPH=1 to exercise it: {RichLabel.SkParagraphDiagnostic}");
        }

        using var culture = CultureScope.English();
        using (TestFont.Pin())
        {
            var panel = new Panel { Dock = DockStyle.Fill };
            var label = new RichLabel
            {
                Dock = DockStyle.Top,
                Font = new Font(TestFont.Family, 13f),
                WrapText = true,
            };

            AddManyStyledSpans(label);

            panel.SuspendLayout();
            panel.Controls.Add(label);
            Assert.IsTrue(label.HasPendingPreMeasure, "attaching a span-heavy label should start background shaping");
            panel.ResumeLayout();

            var measured = label.Measure(new SKSize(360f, float.PositiveInfinity));

            var synchronous = new RichLabel
            {
                Font = new Font(TestFont.Family, 13f),
                WrapText = true,
            };
            AddManyStyledSpans(synchronous);
            var expected = synchronous.Measure(new SKSize(360f, float.PositiveInfinity));

            Assert.AreEqual(expected.Width, measured.Width, 0.01f, "span-heavy pre-measure should match synchronous width");
            Assert.AreEqual(expected.Height, measured.Height, 0.01f, "span-heavy pre-measure should match synchronous height");

            synchronous.Dispose();
            panel.Dispose();
            label.Dispose();
        }
    }

    [TestMethod]
    public void RelayoutAtANewWidthReusesTheParagraphAndMatchesAFreshLayout()
    {
        if (!RichLabel.SkParagraphActive)
        {
            Assert.Inconclusive($"The SkParagraph engine is off by default; set KOLVIR_RICHLABEL_SKPARAGRAPH=1 to exercise it: {RichLabel.SkParagraphDiagnostic}");
        }

        using var culture = CultureScope.English();
        using var pin = TestFont.Pin();
        long paragraphsBefore = SkParagraphNative.ksp_debug_live_paragraph_count();

        var label = new RichLabel
        {
            Font = new Font(TestFont.Family, 13f),
            WrapText = true,
        };
        label.AddSpan(new TextSpan("styled words that wrap across lines ") { Bold = true });
        label.AddText("followed by more plain words and a final piece of the sentence");
        var first = label.Measure(new SKSize(320f, float.PositiveInfinity));
        long paragraphsAfterFirst = SkParagraphNative.ksp_debug_live_paragraph_count();
        Assert.AreEqual(paragraphsBefore + 1, paragraphsAfterFirst, "the first measure should build one paragraph");

        var relaid = label.Measure(new SKSize(190f, float.PositiveInfinity));
        Assert.AreEqual(paragraphsAfterFirst, SkParagraphNative.ksp_debug_live_paragraph_count(),
            "measuring at a new width should relayout the existing paragraph instead of allocating another");
        Assert.IsTrue(relaid.Height > first.Height, "the narrower width should wrap to more lines");

        var fresh = new RichLabel
        {
            Font = new Font(TestFont.Family, 13f),
            WrapText = true,
        };
        fresh.AddSpan(new TextSpan("styled words that wrap across lines ") { Bold = true });
        fresh.AddText("followed by more plain words and a final piece of the sentence");
        var expected = fresh.Measure(new SKSize(190f, float.PositiveInfinity));
        Assert.AreEqual(expected.Width, relaid.Width, 0.01f);
        Assert.AreEqual(expected.Height, relaid.Height, 0.01f);

        label.Bounds = new SKRect(0f, 0f, relaid.Width, relaid.Height);
        var rects = new List<SKRect>();
        label.GetSelectionRects(0, 12, rects);
        Assert.IsTrue(rects.Count > 0, "selection rects should be recomputed for the relaid layout");

        label.Dispose();
        fresh.Dispose();
        Assert.AreEqual(paragraphsBefore, SkParagraphNative.ksp_debug_live_paragraph_count(),
            "disposing the layouts should release every paragraph");
    }

    private static void AddManyStyledSpans(RichLabel label)
    {
        for (int i = 0; i < 40; i++)
        {
            label.AddSpan(new TextSpan($"span{i} words wrap here ")
            {
                Bold = i % 2 == 0,
                Italic = i % 3 == 0,
                ForeColor = i % 2 == 0 ? new SKColor(0x11, 0x22, 0x33) : new SKColor(0x88, 0x22, 0x11),
            });
        }
    }

    private static ushort[] ToUtf16(string text)
    {
        var result = new ushort[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            result[i] = text[i];
        }

        return result;
    }
}
