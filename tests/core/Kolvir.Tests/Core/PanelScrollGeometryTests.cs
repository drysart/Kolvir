using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The richer scroll-geometry notification and the content-space viewport helpers a scroll anchor
/// uses: a layout reports even when only content inside the viewport changed, and the viewport can be
/// queried at the assigned target without waiting for a displayed motion.
/// </summary>
[TestClass]
[TestCategory("Headless")]
public sealed class PanelScrollGeometryTests : HeadlessTestBase
{
    [TestMethod]
    public void ALayoutReportsGeometryEvenWhenNoOffsetChanged()
    {
        var panel = Scrolling();
        var content = new Row(50f);
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        panel.AddScrollGeometryChangedHandler(sender =>
        {
            Assert.AreSame(panel, sender);
            raised++;
        });

        panel.PerformLayout();

        Assert.AreEqual(1, raised, "a completed layout reports, because content size or order may have changed");
    }

    [TestMethod]
    public void AClampingLayoutReportsGeometryOnceAfterThePass()
    {
        var content = new Row(300f);
        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        panel.ScrollTo(0f, 200f);

        var raised = 0;
        float vertical = -1f;
        panel.AddScrollGeometryChangedHandler(_ =>
        {
            raised++;
            vertical = panel.VerticalOffset;
        });

        content.Height = 150f;
        panel.PerformLayout();

        Assert.AreEqual(1, raised);
        Assert.AreEqual(50f, vertical, 0.01f, "the handler sees the settled offset, after clamping");
        Assert.AreEqual(50f, panel.VerticalScrollRange, 0.01f);
    }

    [TestMethod]
    public void AScrollReportsGeometryAndAScrollThatChangesNothingDoesNot()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        panel.AddScrollGeometryChangedHandler(_ => raised++);

        panel.ScrollTo(0f, 120f);
        Assert.AreEqual(1, raised);
        Assert.AreEqual(500f, panel.VerticalScrollRange, 0.01f);

        panel.ScrollTo(0f, 120f);
        Assert.AreEqual(1, raised, "asking for the position already assigned reports nothing");
    }

    [TestMethod]
    public void ADisplayedMotionReportsGeometryForEachMovedFrame()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));
        panel.AddScrollRequestedHandler(_ => true);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        panel.AddScrollGeometryChangedHandler(_ => raised++);

        panel.ScrollTo(0f, 160f);
        Assert.AreEqual(1, raised, "the assigned target moved");

        panel.SetDisplayOffset(0f, 80f);
        Assert.AreEqual(2, raised, "the displayed position moved");

        panel.SetDisplayOffset(0f, 80f);
        Assert.AreEqual(2, raised, "a frame that moves nothing reports nothing");

        panel.ReleaseDisplay();
        Assert.AreEqual(3, raised, "settling the display back onto the target moved it");
    }

    [TestMethod]
    public void VisibleContentRectIsTheViewportInContentSpace()
    {
        var panel = Scrolling();
        panel.Padding = new Thickness(6f);
        panel.VerticalScroll = ScrollStyle.Always;
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        panel.ScrollTo(0f, 75f);

        var viewport = panel.ViewportRect;
        var expected = new SKRect(
            viewport.Left + panel.DisplayHorizontalOffset,
            viewport.Top + panel.DisplayVerticalOffset,
            viewport.Right + panel.DisplayHorizontalOffset,
            viewport.Bottom + panel.DisplayVerticalOffset);

        Assert.AreEqual(expected, panel.VisibleContentRect);
        Assert.AreEqual(expected, panel.GetVisibleContentRect(panel.HorizontalOffset, panel.VerticalOffset));
    }

    [TestMethod]
    public void VisibleContentRectDividesTheViewportByTheScaleFactor()
    {
        var panel = Scrolling();
        panel.ScaleFactor = 2f;
        panel.Controls.Add(new Row(1200f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);
        panel.ScrollTo(0f, 40f);

        var viewport = panel.ViewportRect;
        var expected = new SKRect(
            viewport.Left / 2f + panel.DisplayHorizontalOffset,
            viewport.Top / 2f + panel.DisplayVerticalOffset,
            viewport.Right / 2f + panel.DisplayHorizontalOffset,
            viewport.Bottom / 2f + panel.DisplayVerticalOffset);

        Assert.AreEqual(expected, panel.VisibleContentRect);
    }

    [TestMethod]
    public void RemovingOrDisposingTheGeometrySubscriptionStopsNotifications()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        Action<object> handler = _ => raised++;

        var subscription = panel.AddScrollGeometryChangedHandler(handler);
        panel.ScrollTo(0f, 50f);
        subscription.Dispose();
        panel.ScrollTo(0f, 100f);

        Assert.AreEqual(1, raised);

        panel.AddScrollGeometryChangedHandler(handler);
        panel.ScrollTo(0f, 150f);
        panel.RemoveScrollGeometryChangedHandler(handler);
        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(2, raised);
    }

    [TestMethod]
    public void AddingOrRemovingANullGeometryHandlerIsRefused()
    {
        using var panel = new Panel();

        Assert.ThrowsExactly<ArgumentNullException>(() => panel.AddScrollGeometryChangedHandler(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => panel.RemoveScrollGeometryChangedHandler(null!));
    }

    private static Panel Scrolling() => new()
    {
        Padding = Thickness.Empty,
        VerticalScroll = ScrollStyle.Automatic,
    };

    private sealed class Row : Control
    {
        public Row(float height)
        {
            AutoSize = true;
            Height = height;
        }

        protected override SKSize MeasureContent(SKSize availableSize) => new(100f, Height);
    }
}
