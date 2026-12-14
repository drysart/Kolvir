using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A stack that scrolls arranges only the band of its run that can be seen, plus one viewport either
/// side of it. Everything else keeps whatever the last pass that could see it left, which is nothing
/// until a scroll brings it into the band.
/// </summary>
/// <remarks>
/// The arrangement is not what makes a child findable: the run keeps the slot it worked out for every
/// child, so hit testing and painting still put a child where this pass would have put it. What the
/// band saves is the child's own pass - the cascade every arranged child runs - over content that
/// could not have been painted.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class StackPanelCullingTests
{
    private const float RowHeight = 16f;
    private const float ViewportHeight = 100f;

    [TestMethod]
    public void AScrollingStackArrangesTheVisibleBandAndNothingElse()
    {
        using var scene = HeadlessScene.Create(Stack(200, ScrollStyle.Automatic, out StackPanel rows), 200f, ViewportHeight);

        // One viewport either side of a 100 px viewport is 300 px of arranged content, which is the
        // first twenty rows of sixteen. An arranged row has a width; a row the run has never reached
        // has none, even though its explicit Height gave it a height at construction.
        int arranged = rows.Controls.Count(row => row.Bounds.Width > 0f);
        Assert.IsTrue(arranged > 6, "the visible band and its overscan are arranged");
        Assert.IsTrue(arranged < 40, $"the rest of the run is not ({arranged} rows arranged)");

        Assert.AreEqual(
            200 * RowHeight,
            rows.ScrollExtent.Height,
            0.5f,
            "the extent is the whole run, not the part that happens to be arranged");

        Assert.AreEqual(
            0f,
            rows.Controls[199].Bounds.Width,
            0.5f,
            "the last row has never been placed");
    }

    [TestMethod]
    public void AStackThatDoesNotScrollArrangesEveryRow()
    {
        using var scene = HeadlessScene.Create(Stack(20, ScrollStyle.None, out StackPanel rows), 200f, ViewportHeight);

        foreach (var row in rows.Controls)
        {
            Assert.AreEqual(RowHeight, row.Bounds.Height, 0.5f, "nothing is held back without a viewport");
        }
    }

    [TestMethod]
    public void ScrollingArrangesTheRowsItBringsIn()
    {
        using var scene = HeadlessScene.Create(Stack(200, ScrollStyle.Automatic, out StackPanel rows), 200f, ViewportHeight);

        rows.ScrollTo(0f, 200 * RowHeight);
        scene.Paint();

        var last = rows.Controls[199];
        Assert.AreEqual(RowHeight, last.Bounds.Height, 0.5f, "the row the scroll brought in is arranged");
        Assert.AreEqual(
            199 * RowHeight,
            last.Bounds.Top,
            0.5f,
            "and it sits where the run put it");
        Assert.IsTrue(last.Bounds.Width > 0f, "with the width the run has once the bar is there");
    }

    [TestMethod]
    public void AScrollInsideTheArrangedBandDoesNotLayOutAgain()
    {
        var rows = new CountingStack
        {
            Dock = DockStyle.Fill,
            VerticalScroll = ScrollStyle.Automatic,
        };

        for (int i = 0; i < 200; i++)
        {
            rows.Controls.Add(new Panel { Height = RowHeight, Padding = Thickness.Empty });
        }

        using var scene = HeadlessScene.Create(rows, 200f, ViewportHeight);

        int passes = rows.Passes;

        // A few pixels down is inside the overscan the last pass arranged, so it is paint only.
        rows.ScrollTo(0f, 8f);

        Assert.AreEqual(passes, rows.Passes, "a scroll the band already covers arranges nothing");
    }

    [TestMethod]
    public void HitTestingAfterAScrollFindsTheRowThatIsThere()
    {
        using var scene = HeadlessScene.Create(Stack(200, ScrollStyle.Automatic, out StackPanel rows), 200f, ViewportHeight);

        rows.ScrollTo(0f, 100 * RowHeight);
        scene.Paint();

        // The point is in the middle of the viewport, which is that far down the run once the scroll
        // is added. The row it lands in is the one the run says is there, arranged or not.
        int row = (int)((100 * RowHeight + (ViewportHeight / 2f)) / RowHeight);
        var hit = rows.HitTest(new SKPoint(100f, ViewportHeight / 2f));
        Assert.AreSame(rows.Controls[row], hit, "the run's own slots answer for the row under the point");
    }

    [TestMethod]
    public void ARunNestedInsideAScrollerCullsItsOwnRows()
    {
        var section = new StackPanel
        {
            AutoSize = true,
            Spacing = 0f,
        };

        for (int i = 0; i < 200; i++)
        {
            section.Controls.Add(new Panel
            {
                Height = RowHeight,
                Padding = Thickness.Empty,
                Margin = Thickness.Empty,
            });
        }

        var scroller = new StackPanel
        {
            Dock = DockStyle.Fill,
            VerticalScroll = ScrollStyle.Automatic,
            Spacing = 0f,
        };

        scroller.Controls.Add(section);

        using var scene = HeadlessScene.Create(scroller, 200f, ViewportHeight);

        // The section is in the band, so it is arranged; the band it is handed says which part of it
        // can be seen, and its own run culls the rows below that.
        int arranged = section.Controls.Count(row => row.Bounds.Width > 0f);
        Assert.IsTrue(arranged > 6, "the rows under the viewport are arranged");
        Assert.IsTrue(arranged < 60, $"the rows below it are not ({arranged} arranged)");

        Assert.AreEqual(
            200 * RowHeight,
            section.Bounds.Height,
            0.5f,
            "the section still measures as tall as all of its rows");
        Assert.AreEqual(
            200 * RowHeight,
            scroller.ScrollExtent.Height,
            0.5f,
            "and the scroller ranges over all of them");
    }

    [TestMethod]
    public void AStackPinnedToItsEndArrangesTheRowsTheFrameWillPaint()
    {
        var rows = new StackPanel
        {
            Dock = DockStyle.Fill,
            VerticalScroll = ScrollStyle.Automatic,
            Spacing = 0f,
            ScrollAnchor = new BottomScrollAnchor(),
        };

        void AddRows(int count)
        {
            for (int i = 0; i < count; i++)
            {
                rows.Controls.Add(new Panel
                {
                    Height = RowHeight,
                    Padding = Thickness.Empty,
                    Margin = Thickness.Empty,
                });
            }
        }

        AddRows(200);

        using var scene = HeadlessScene.Create(rows, 200f, ViewportHeight);
        scene.Paint();

        // Content arrives while the panel is pinned to its end: the pass arranges at the offset it had,
        // the anchor then moves the view to the new end, and the rows the frame paints have to be the
        // ones that pass arranged - otherwise the stream is scrolled to its end showing nothing.
        AddRows(50);
        scene.Paint();

        Assert.IsTrue(
            rows.VerticalOffset >= 250 * RowHeight - ViewportHeight - 1f,
            "the panel is at its end");
        Assert.IsTrue(
            rows.Controls[249].Bounds.Width > 0f,
            "the last row was arranged by the pass that moved the view to it");
    }

    /// <summary>A vertical stack of fixed-height rows, in a scroll style the case asks for.</summary>
    private static StackPanel Stack(int count, ScrollStyle scroll, out StackPanel rows)
    {
        var panel = new StackPanel
        {
            Dock = DockStyle.Fill,
            VerticalScroll = scroll,
            Spacing = 0f,
        };

        for (int i = 0; i < count; i++)
        {
            panel.Controls.Add(new Panel
            {
                Height = RowHeight,
                Padding = Thickness.Empty,
                Margin = Thickness.Empty,
            });
        }

        rows = panel;
        return panel;
    }

    /// <summary>A stack that counts the layout passes it runs.</summary>
    private class CountingStack : StackPanel
    {
        internal int Passes { get; private set; }

        protected override void OnLayout()
        {
            Passes++;
            base.OnLayout();
        }
    }
}
