using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// The scrolled notification on <see cref="Panel"/>: raised whenever any of the assigned or
/// displayed offsets changes, once per change that moves several of them together.
/// </summary>
[TestClass]
[TestCategory("Headless")]
public sealed class PanelScrolledTests : HeadlessTestBase
{
    [TestMethod]
    public void ScrollingRaisesScrolledOnceWithTheNewOffsets()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        float vertical = -1f;
        float displayVertical = -1f;
        panel.AddScrolledHandler(sender =>
        {
            Assert.AreSame(panel, sender);
            raised++;
            vertical = panel.VerticalOffset;
            displayVertical = panel.DisplayVerticalOffset;
        });

        panel.ScrollTo(0f, 120f);

        Assert.AreEqual(1, raised, "a snap moves the assigned and displayed pair together, so it reports once");
        Assert.AreEqual(120f, vertical, 0.01f);
        Assert.AreEqual(120f, displayVertical, 0.01f);
    }

    [TestMethod]
    public void AScrollThatChangesNothingRaisesNothing()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 120f, ScrollCause.Programmatic);

        var raised = 0;
        panel.AddScrolledHandler(_ => raised++);

        panel.ScrollTo(0f, 120f);

        Assert.AreEqual(0, raised);
    }

    [TestMethod]
    public void AHorizontalAndVerticalScrollBothRaiseScrolled()
    {
        var panel = new Panel
        {
            Padding = new Thickness(0f),
            HorizontalScroll = ScrollStyle.Automatic,
            VerticalScroll = ScrollStyle.Automatic,
        };
        panel.Controls.Add(new Row(600f, 600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var offsets = new List<(float Horizontal, float Vertical)>();
        panel.AddScrolledHandler(_ => offsets.Add((panel.HorizontalOffset, panel.VerticalOffset)));

        panel.ScrollTo(40f, 0f);
        panel.ScrollTo(40f, 60f);

        Assert.AreEqual(2, offsets.Count);
        Assert.AreEqual(40f, offsets[0].Horizontal, 0.01f);
        Assert.AreEqual(0f, offsets[0].Vertical, 0.01f);
        Assert.AreEqual(40f, offsets[1].Horizontal, 0.01f);
        Assert.AreEqual(60f, offsets[1].Vertical, 0.01f);
    }

    [TestMethod]
    public void MovingOnlyTheDisplayedOffsetRaisesScrolledWithTheDisplayedValues()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));
        panel.AddScrollRequestedHandler(_ => true);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        float vertical = -1f;
        float displayVertical = -1f;
        panel.AddScrolledHandler(_ =>
        {
            raised++;
            vertical = panel.VerticalOffset;
            displayVertical = panel.DisplayVerticalOffset;
        });

        panel.ScrollTo(0f, 160f);

        Assert.AreEqual(1, raised, "the assigned offset changed even though the paint did not");
        Assert.AreEqual(160f, vertical, 0.01f);
        Assert.AreEqual(0f, displayVertical, 0.01f);

        panel.SetDisplayOffset(0f, 80f);

        Assert.AreEqual(2, raised);
        Assert.AreEqual(160f, vertical, 0.01f, "the assigned offset stays where it was");
        Assert.AreEqual(80f, displayVertical, 0.01f);

        panel.SetDisplayOffset(0f, 80f);

        Assert.AreEqual(2, raised, "a displayed write that moved nothing reports nothing");
    }

    [TestMethod]
    public void ReleasingTheDisplayRaisesScrolledWhenItSnapsThePaint()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));
        panel.AddScrollRequestedHandler(_ => true);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 160f);
        panel.SetDisplayOffset(0f, 80f);

        var raised = 0;
        panel.AddScrolledHandler(_ => raised++);

        panel.ReleaseDisplay();

        Assert.AreEqual(1, raised);
        Assert.AreEqual(160f, panel.DisplayVerticalOffset, 0.01f);

        panel.ReleaseDisplay();

        Assert.AreEqual(1, raised, "a release that snaps nothing reports nothing");
    }

    [TestMethod]
    public void LayoutClampingAnOffsetRaisesScrolledOnceAfterThePass()
    {
        var content = new Row(300f);
        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 200f);
        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f);

        var raised = 0;
        float vertical = -1f;
        float displayVertical = -1f;
        panel.AddScrolledHandler(_ =>
        {
            raised++;
            vertical = panel.VerticalOffset;
            displayVertical = panel.DisplayVerticalOffset;
        });

        content.Bounds = new SKRect(0f, 0f, 100f, 150f);
        panel.PerformLayout();

        Assert.AreEqual(1, raised, "the clamps of the assigned and displayed pairs report together");
        Assert.AreEqual(50f, vertical, 0.01f);
        Assert.AreEqual(50f, displayVertical, 0.01f);
    }

    [TestMethod]
    public void ChangingTheScaleFactorThatMovesTheContentSpaceOffsetsRaisesScrolled()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, 200f);

        var raised = 0;
        panel.AddScrolledHandler(_ => raised++);

        panel.ScaleFactor = 2f;

        Assert.AreEqual(1, raised, "the offsets are reported in content space, so doubling the zoom moved them");
        Assert.AreEqual(100f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(100f, panel.DisplayVerticalOffset, 0.01f);
    }

    [TestMethod]
    public void RemovingOrDisposingTheSubscriptionStopsScrolledNotifications()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Row(600f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var raised = 0;
        Action<object> handler = _ => raised++;

        var subscription = panel.AddScrolledHandler(handler);
        panel.ScrollTo(0f, 50f);
        subscription.Dispose();
        panel.ScrollTo(0f, 100f);

        Assert.AreEqual(1, raised, "disposing the token removes the handler");

        panel.AddScrolledHandler(handler);
        panel.ScrollTo(0f, 150f);
        panel.RemoveScrolledHandler(handler);
        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(2, raised, "explicit removal removes it too");
    }

    [TestMethod]
    public void AddingOrRemovingANullScrolledHandlerIsRefused()
    {
        using var panel = new Panel();

        Assert.ThrowsExactly<ArgumentNullException>(() => panel.AddScrolledHandler(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => panel.RemoveScrolledHandler(null!));
    }

    private static Panel Scrolling() => new()
    {
        Padding = new Thickness(0f),
        VerticalScroll = ScrollStyle.Automatic,
    };

    private sealed class Row : Control
    {
        public Row(float height, float width = 100f) => Bounds = new SKRect(0f, 0f, width, height);
    }
}
