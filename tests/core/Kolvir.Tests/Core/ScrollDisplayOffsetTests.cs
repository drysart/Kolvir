using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The two scroll positions a container keeps: the offset it was asked for, which the public
/// properties report, and the offset its content is painted and hit tested at.
/// </summary>
/// <remarks>
/// Nothing in this layer writes the displayed pair on its own, so every test drives it directly and
/// checks what it moves with it - the paint, the hit test, the bars and the list's row geometry -
/// and the one thing it must not move, which is the assigned pair that every before-and-after
/// comparison reads. An offset that nothing writes has to leave all of them exactly where they were,
/// which is what the rest of the scroll suites already pin.
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class ScrollDisplayOffsetTests : HeadlessTestBase
{
    private static readonly SKColor Red = new(0xF2, 0x2F, 0x6F);
    private static readonly SKColor Blue = new(0x2F, 0x6F, 0x8F);

    [TestMethod]
    public void ADisplayedOffsetMovesThePaintAndTheHitTestAndLeavesTheAssignedOneAlone()
    {
        var top = Solid(Red);
        top.Bounds = new SKRect(0f, 0f, 50f, 50f);
        var bottom = Solid(Blue);
        bottom.Bounds = new SKRect(0f, 250f, 50f, 300f);

        var panel = Scrolling();
        panel.Controls.Add(top);
        panel.Controls.Add(bottom);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        // Scrolled to the end, the bottom row is what the viewport shows.
        panel.ScrollTo(0f, 200f);
        Assert.AreEqual(Blue, scene.PixelAt(25, 75), "the row at the end is painted under the viewport");
        Assert.AreSame(bottom, panel.HitTest(new SKPoint(25f, 75f)), "and it is what the point hits");

        panel.SetDisplayOffset(0f, 0f);

        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f, "the assigned offset still reports what the caller asked for");
        Assert.AreEqual(0f, panel.DisplayVerticalOffset, 0.01f, "while the paint moved to the displayed one");
        Assert.AreEqual(Red, scene.PixelAt(25, 25), "the top row is painted where the displayed offset puts it");
        Assert.AreSame(top, panel.HitTest(new SKPoint(25f, 25f)), "and it is the row the point hits");
        Assert.AreNotEqual(Blue, scene.PixelAt(25, 75), "the row that was there is gone, not left behind");
    }

    [TestMethod]
    public void TheBarsFollowTheDisplayedOffsetAndProgrammaticWritesDoNotComeBack()
    {
        var content = Solid(Red);
        content.Bounds = new SKRect(0f, 0f, 50f, 300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 200f);
        var bar = panel.VerticalScrollBar;
        Assert.IsNotNull(bar, "the content overflows, so there is a bar");
        Assert.AreEqual(200f, bar!.Value, 0.5f, "at the assigned offset");

        panel.SetDisplayOffset(0f, 40f);

        Assert.AreEqual(40f, bar.Value, 0.5f, "the thumb follows the content it scrolls, not the target");
        Assert.AreEqual(200f, bar.Maximum, 0.5f, "the range is still the assigned one's");

        // OnBarScrolled turns a bar value into a ScrollTo, so a feedback loop would drag the assigned
        // offset down to what was painted. It must still say what the caller asked for.
        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f, "a displayed write does not come back through the bar");

        panel.SetDisplayOffset(0f, 60f);
        Assert.AreEqual(60f, bar.Value, 0.5f, "a second write moves the thumb again");
        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f, "and still leaves the target alone");
    }

    [TestMethod]
    public void ALayoutPassThatShrinksTheRangeClampsTheDisplayedPair()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 200f);
        panel.SetDisplayOffset(0f, 150f);
        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f);

        content.Bounds = new SKRect(0f, 0f, 100f, 150f);
        panel.PerformLayout();

        Assert.AreEqual(50f, panel.VerticalOffset, 0.01f, "the assigned pair is clamped into the new range");
        Assert.AreEqual(50f, panel.DisplayVerticalOffset, 0.01f, "and the displayed pair with it, in the same pass");
        Assert.AreEqual(
            50f,
            MathF.Max(0f, panel.ScrollExtent.Height - panel.ClientSize.Height),
            0.01f,
            "which is the whole range the shorter content has");
    }

    [TestMethod]
    public void TheDisplayedOffsetIsInContentSpaceOnAZoomedPanel()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.ScaleFactor = 2f;
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 200f);
        panel.SetDisplayOffset(0f, 50f);

        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(50f, panel.DisplayVerticalOffset, 0.01f, "a displayed offset is written and read in the children's space");
        Assert.AreEqual(
            -100f,
            content.GetPositionIn(panel).Y,
            0.01f,
            "and 50 content px is 100 px of the panel's own space, which is where the child paints");

        panel.SetDisplayOffset(0f, 10_000f);

        Assert.AreEqual(
            250f,
            panel.DisplayVerticalOffset,
            0.01f,
            "the range it is clamped against is the panel-space range divided by the scale");
    }

    [TestMethod]
    public void AListMidGlidePaintsAndHitTestsTheRowTheUserSees()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };
        using var scene = HeadlessScene.Create(list, 200f, 100f);

        var rows = list.RowsRect;

        // The target is five whole rows down; the paint is three and three quarter rows down.
        list.ScrollTo(0f, 100f);
        list.SetDisplayOffset(0f, 75f);

        Assert.AreEqual(100f, list.VerticalOffset, 0.01f, "the assigned offset still reports the target");

        var third = list.GetItemRect(3);
        Assert.AreEqual(rows.Top - 15f, third.Top, 0.01f, "row 3 starts above the viewport, which is the fractional first row");
        Assert.AreEqual(rows.Top + 5f, third.Bottom, 0.01f, "and its last five pixels are on screen");

        Assert.AreEqual(
            3,
            list.IndexFromPoint(new SKPoint(rows.Left + 10f, rows.Top + 1f)),
            "a point at the top of the viewport belongs to the row painted there");
        Assert.AreEqual(3, list.TopIndex, "and that row is the one reported at the top");

        int top = (int)MathF.Ceiling(rows.Top);
        Assert.AreEqual(BandedList.ColorOf(3), scene.PixelAt(10, top + 1), "the partially visible row is painted");
        Assert.AreEqual(BandedList.ColorOf(4), scene.PixelAt(10, top + 10), "with the next row below it");
    }

    /// <summary>A panel that scrolls vertically and brings no padding of its own.</summary>
    private static Panel Scrolling() => new()
    {
        Padding = new Thickness(0f),
        VerticalScroll = ScrollStyle.Automatic,
    };

    private static Control Solid(SKColor color) => new Control
    {
        BackColor = color,
    };

    /// <summary>A row as wide as the content area and as tall as it was built, which a test can replace.</summary>
    private sealed class Band : Control
    {
        public Band(float height) => Bounds = new SKRect(0f, 0f, 100f, height);
    }

    /// <summary>A list whose rows are flat bands of their own colour, so a raster says which row landed where.</summary>
    private sealed class BandedList : VirtualList
    {
        private readonly int _count;

        public BandedList(int count) => _count = count;

        public override int ItemCount => _count;

        public override string GetItemText(int index) => index.ToString();

        public override object? GetItem(int index) => index;

        /// <summary>Every row is the same width, so a column of solid colour is a row.</summary>
        public static SKColor ColorOf(int index) => new((byte)(32 + (index * 12)), 0, 0);

        protected override float MeasureItemWidth() => 100f;

        protected override void OnDrawItem(SKCanvas canvas, int index, SKRect bounds, DrawItemState state, SKColor textColor) =>
            Painter.Fill(canvas, bounds, ColorOf(index));
    }
}
