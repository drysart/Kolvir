using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The run's layout slots as public geometry: a culled child still has a current slot even though
/// band arrangement deliberately leaves its own Bounds stale.
/// </summary>
[TestClass]
[TestCategory("Headless")]
public sealed class StackPanelSlotTests : HeadlessTestBase
{
    [TestMethod]
    public void ACulledChildStillHasACurrentRunSlot()
    {
        var stack = Stack();
        var rows = new List<Row>();

        for (int i = 0; i < 40; i++)
        {
            var row = new Row(50f);
            rows.Add(row);
            stack.Controls.Add(row);
        }

        using var scene = HeadlessScene.Create(stack, 200f, 100f);

        Assert.IsTrue(stack.TryGetChildBounds(rows[30], out var bounds));
        Assert.AreEqual(new SKRect(0f, 1500f, stack.ClientSize.Width, 1550f), bounds, "the slot comes from the run, not from the culled child");
        Assert.AreNotEqual(bounds, rows[30].Bounds, "the child itself was left unarranged by culling");
    }

    [TestMethod]
    public void ChildBoundsTrackInsertionsAndHeightChanges()
    {
        var stack = Stack();
        var first = new Row(50f);
        var second = new FixedRow(50f);
        stack.Controls.Add(first);
        stack.Controls.Add(second);

        using var scene = HeadlessScene.Create(stack, 200f, 100f);

        Assert.IsTrue(stack.TryGetChildBounds(second, out var before));
        Assert.AreEqual(50f, before.Top, 0.01f);

        var inserted = new Row(30f);
        stack.Controls.Insert(0, inserted);
        stack.PerformLayout();

        Assert.IsTrue(stack.TryGetChildBounds(second, out var afterInsert));
        Assert.AreEqual(80f, afterInsert.Top, 0.01f);

        second.Height = 70f;
        stack.PerformLayout();

        Assert.IsTrue(stack.TryGetChildBounds(second, out var afterResize));
        Assert.AreEqual(70f, afterResize.Height, 0.01f);
    }

    [TestMethod]
    public void QuerySelectsTheItemAtOrBeforeTheLineAndPreservesSpacing()
    {
        var stack = Stack();
        stack.Spacing = 10f;
        var first = new FixedRow(50f);
        var second = new FixedRow(50f);
        stack.Controls.Add(first);
        stack.Controls.Add(second);

        using var scene = HeadlessScene.Create(stack, 200f, 100f);

        Assert.IsFalse(stack.TryGetChildAtOrBefore(0f, out _, out _), "strictly before the first child selects nothing");
        Assert.IsTrue(stack.TryGetChildAtOrBefore(25f, out var middle, out var middleBounds));
        Assert.AreSame(first, middle);
        Assert.AreEqual(new SKRect(0f, 0f, stack.ClientSize.Width, 50f), middleBounds);

        Assert.IsTrue(stack.TryGetChildAtOrBefore(55f, out var gap, out var gapBounds));
        Assert.AreSame(first, gap, "a line in the spacing belongs to the preceding item");
        Assert.AreEqual(50f, gapBounds.Bottom, 0.01f);

        Assert.IsTrue(stack.TryGetChildAtOrBefore(60f, out var boundary, out _));
        Assert.AreSame(first, boundary, "an item starting exactly at the line is not selected");

        Assert.IsTrue(stack.TryGetChildAtOrBefore(61f, out var next, out _));
        Assert.AreSame(second, next);
    }

    [TestMethod]
    public void QueryReturnsFalseBeforeLayoutAndForHorizontalStacks()
    {
        using var vertical = Stack();
        var row = new FixedRow(50f);
        vertical.Controls.Add(row);
        Assert.IsFalse(vertical.TryGetChildBounds(row, out _));
        Assert.IsFalse(vertical.TryGetChildAtOrBefore(10f, out _, out _));

        using var horizontal = new StackPanel
        {
            Padding = Thickness.Empty,
            Orientation = StackOrientation.Horizontal,
            VerticalScroll = ScrollStyle.Automatic,
        };
        horizontal.Controls.Add(new FixedRow(50f));

        using var scene = HeadlessScene.Create(horizontal, 200f, 100f);

        Assert.IsFalse(horizontal.TryGetChildAtOrBefore(10f, out _, out _));
    }

    private static StackPanel Stack() => new()
    {
        Padding = Thickness.Empty,
        VerticalScroll = ScrollStyle.Automatic,
    };

    private sealed class Row : Control
    {
        public Row(float height)
        {
            Bounds = new SKRect(0f, 0f, 100f, height);
        }
    }

    /// <summary>A row whose measured height follows its Height request, so a change asks the stack to re-run.</summary>
    private sealed class FixedRow : Control
    {
        private float _height;

        public FixedRow(float height)
        {
            AutoSize = true;
            _height = height;
        }

        public new float Height
        {
            get => _height;
            set
            {
                _height = value;
                Invalidate();
                RequestLayout();
            }
        }

        protected override SKSize MeasureContent(SKSize availableSize) => new(100f, _height);
    }
}
