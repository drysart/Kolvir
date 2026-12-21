using SkiaSharp;

namespace Kolvir.Feature.InView.Tests;

/// <summary>
/// The lazy layout wrapper: a child stays unmeasured, unarranged and unpainted until the wrapper is
/// first genuinely on screen, and stays live after that even when it scrolls back out.
/// </summary>
[TestClass]
[TestCategory("Feature")]
[TestCategory("EffectiveInView")]
public sealed class LazyLayoutTests : InViewTestBase
{
    [TestMethod]
    public void AnOutOfViewWrapperDoesNotMeasureLayoutOrPaintItsChild()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsFalse(wrapper.EffectiveInView, "the wrapper is below the viewport");
        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(0, child.MeasureCount, "a deferred child is never measured");
        Assert.AreEqual(0, child.LayoutCount, "nor laid out");
        Assert.AreEqual(new SKSize(100f, 40f), wrapper.Size, "the wrapper measures as its speculative size");

        scene.Paint();

        Assert.AreEqual(0, child.PaintCount, "and the frame paints none of it");
    }

    [TestMethod]
    public void AWrapperThatComesIntoViewMakesItsChildLiveAndSizesToIt()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(0, child.MeasureCount);

        panel.ScrollTo(0f, 190f);

        Assert.IsTrue(wrapper.IsLive, "scrolling the wrapper into the viewport makes it live");
        Assert.AreEqual(1, child.MeasureCount, "the child is measured once when it goes live");
        Assert.AreEqual(1, child.LayoutCount, "and laid out once");
        Assert.AreEqual(new SKSize(80f, 30f), wrapper.DesiredSize, "the wrapper now uses the child's measure");
        Assert.AreEqual(new SKSize(80f, 30f), wrapper.Size);
        Assert.AreEqual(new SKRect(0f, 0f, 80f, 30f), child.Bounds, "the child fills the wrapper's content area");

        scene.Paint();

        Assert.AreEqual(1, child.PaintCount, "and the frame paints the live child");

        panel.ScrollTo(0f, 0f);
        scene.Layout();

        Assert.IsTrue(wrapper.IsLive, "once live the wrapper never returns to the lazy state");
        Assert.IsTrue(child.MeasureCount > 1, "and its child keeps taking part in later passes");
    }

    [TestMethod]
    public void AWrapperFullyCoveredByAnOpaqueSiblingStaysLazyUntilUncovered()
    {
        var root = Root();
        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(20f, 20f, 120f, 60f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        var cover = Cover(new SKRect(20f, 20f, 120f, 60f));

        root.Controls.Add(wrapper);
        root.Controls.Add(cover);

        using var scene = new InViewScene(root, 200f, 100f);

        Assert.IsFalse(wrapper.EffectiveInView, "an opaque control above covers the wrapper");
        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(0, child.MeasureCount, "so the child stays deferred");

        scene.Paint();
        Assert.AreEqual(0, child.PaintCount, "and nothing inside the wrapper is painted");

        cover.Bounds = new SKRect(300f, 300f, 340f, 340f);
        scene.Layout();

        Assert.IsTrue(wrapper.IsLive, "uncovering the wrapper makes it live");
        Assert.AreEqual(1, child.MeasureCount);
        Assert.AreEqual(1, child.LayoutCount);
        Assert.AreEqual(new SKSize(80f, 30f), wrapper.DesiredSize);
    }

    [TestMethod]
    public void APercentSizedStackOnlyLivesInTheRowsItsBandArranges()
    {
        var host = new Panel { Dock = DockStyle.Fill, Padding = new Thickness(0f) };
        var stack = new StackPanel
        {
            Width = "100%",
            Height = "100%",
            Padding = new Thickness(0f),
            VerticalScroll = ScrollStyle.Automatic,
            Orientation = StackOrientation.Vertical,
            ScrollAnchor = new BottomScrollAnchor(),
            BackColor = SKColors.White,
        };

        const int rows = 100;
        var children = new List<SpyControl>(rows);

        for (int index = 0; index < rows; index++)
        {
            var child = new SpyControl { PreferredSize = new SKSize(80f, 60f) };
            children.Add(child);
            stack.Controls.Add(new LazyLayout
            {
                Child = child,
                SpeculativeSize = new SKSize(100f, 60f),
            });
        }

        host.Controls.Add(stack);

        using var scene = new InViewScene(host, 800f, 600f);
        scene.Layout();

        Assert.IsTrue(children[^1].MeasureCount > 0, "the row at the visible bottom is live");
        Assert.AreEqual(0, children[50].MeasureCount, "a row in the middle of the stack stays deferred");
        Assert.IsTrue(
            children.Count(child => child.MeasureCount > 0) < rows,
            "a percent-sized container must not make every lazy child appear in view");
    }

    [TestMethod]
    public void AWrapperScrolledIntoAStackPanelsBandGoesLive()
    {
        var stack = new StackPanel
        {
            Padding = new Thickness(0f),
            VerticalScroll = ScrollStyle.Always,
            BackColor = SKColors.White,
        };

        for (int index = 0; index < 5; index++)
        {
            stack.Controls.Add(new Panel { Height = 50f, Padding = new Thickness(0f) });
        }

        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        stack.Controls.Add(wrapper);

        using var scene = new InViewScene(stack, 200f, 100f);

        Assert.IsFalse(wrapper.IsLive, "the stack leaves a child beyond its band unarranged");
        Assert.AreEqual(0, child.MeasureCount);

        stack.ScrollTo(0f, 190f);

        Assert.IsTrue(wrapper.IsLive, "scrolling the wrapper into the band makes it live");
        Assert.AreEqual(1, child.MeasureCount);
        Assert.AreEqual(1, child.LayoutCount);
    }

    [TestMethod]
    public void ASpeculativeSizeIsUsedUntilTheChildIsLiveEvenWithoutAParent()
    {
        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        using var wrapper = new LazyLayout(child, new SKSize(120f, 45f));

        Assert.AreEqual(new SKSize(120f, 45f), wrapper.Measure(new SKSize(300f, 200f)));
        Assert.AreEqual(0, child.MeasureCount, "measuring the lazy wrapper never measures the child");
        Assert.AreSame(wrapper, child.Parent);
        Assert.AreEqual(1, wrapper.Controls.Count);
    }

    [TestMethod]
    public void AWrapperInViewOnTheFirstPassGoesLive()
    {
        var root = Root();
        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(10f, 10f, 110f, 50f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        root.Controls.Add(wrapper);

        using var scene = new InViewScene(root, 200f, 100f);

        Assert.IsTrue(wrapper.IsLive, "the wrapper is in view on the first completed pass");
        Assert.AreEqual(1, child.MeasureCount);
        Assert.AreEqual(1, child.LayoutCount);
        Assert.AreEqual(new SKSize(80f, 30f), wrapper.Size);
    }

    [TestMethod]
    public void AWiderSpeculativeChangeBeforeGoingLiveResizesTheWrapper()
    {
        var root = Root();
        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var cover = Cover(new SKRect(10f, 10f, 160f, 50f));
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(10f, 10f, 110f, 50f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        root.Controls.Add(wrapper);
        root.Controls.Add(cover);

        using var scene = new InViewScene(root, 200f, 100f);

        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(new SKSize(100f, 40f), wrapper.Size);

        wrapper.SpeculativeSize = new SKSize(150f, 40f);
        scene.Layout();

        Assert.IsFalse(wrapper.IsLive, "still covered, so still lazy");
        Assert.AreEqual(new SKSize(150f, 40f), wrapper.Size, "the new speculative size took effect");
        Assert.AreEqual(0, child.MeasureCount);
    }

    [TestMethod]
    public void ALazyActivationReportsSettledStackGeometry()
    {
        var stack = new StackPanel
        {
            Padding = new Thickness(0f),
            VerticalScroll = ScrollStyle.Always,
            BackColor = SKColors.White,
        };

        var rows = new List<SpyControl>();
        for (int index = 0; index < 50; index++)
        {
            var child = new SpyControl { PreferredSize = new SKSize(80f, 100f) };
            rows.Add(child);
            stack.Controls.Add(new LazyLayout
            {
                Child = child,
                SpeculativeSize = new SKSize(100f, 40f),
            });
        }

        using var scene = new InViewScene(stack, 200f, 100f);

        var liveBefore = rows.Count(child => child.MeasureCount > 0);
        var events = 0;
        stack.AddScrollGeometryChangedHandler(_ => events++);

        // Bring fresh rows into the viewport. They become live in the follow-up layout that the
        // EffectiveInView dispatch starts, which the host's global notification suppresses.
        stack.ScrollTo(0f, 500f);

        Assert.IsTrue(
            rows.Count(child => child.MeasureCount > 0) > liveBefore,
            "new rows entered view and became live");
        Assert.IsTrue(events > 0, "the panel reported geometry after the nested layout pass settled");
        Assert.IsTrue(
            stack.ScrollExtent.Height > 50 * 40f,
            $"the live rows should have grown past the speculative extent: {stack.ScrollExtent.Height}");
    }

    [TestMethod]
    public void ALiveLazyWrapperFollowsALabelHeightChange()
    {
        var root = new Panel
        {
            Padding = new Thickness(0f),
            VerticalScroll = ScrollStyle.Always,
        };

        var label = new Label
        {
            Width = 80f,
            WrapText = true,
            Text = "short",
        };

        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 0f, 100f, 30f),
            Child = label,
            SpeculativeSize = new SKSize(100f, 30f),
        };

        root.Controls.Add(wrapper);

        using var scene = new InViewScene(root, 200f, 150f);

        Assert.IsTrue(wrapper.IsLive);
        var initialHeight = wrapper.Bounds.Height;
        Assert.IsTrue(initialHeight > 0f);

        label.Text = string.Join(' ', Enumerable.Repeat("wrapping", 80));
        scene.Layout();

        Assert.IsTrue(
            wrapper.Bounds.Height > initialHeight,
            $"the live wrapper should take the label's new height: {wrapper.Bounds.Height} vs {initialHeight}");
    }

    [TestMethod]
    public void AProactiveWrapperStaysLazyUntilAnIdlePassAndThenRequestsItsLayout()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
            ProactiveLayout = true,
        };

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsFalse(wrapper.EffectiveInView, "the wrapper is below the viewport");
        Assert.IsFalse(wrapper.IsLive, "being off screen leaves it lazy until the application is idle");
        Assert.AreEqual(0, child.MeasureCount);

        Assert.IsTrue(scene.PumpIdle(), "the idle pass runs for the proactive wrapper");
        Assert.IsTrue(wrapper.IsLive, "the idle pass makes the wrapper live");
        Assert.AreEqual(0, child.MeasureCount, "the idle pass only requests the frame that lays it out");
        Assert.IsTrue(scene.Host.IsUpdatePending, "the requested layout is pending work");

        scene.Layout();
        Assert.AreEqual(1, child.MeasureCount, "the next layout measures the now-live child");
        Assert.AreEqual(1, child.LayoutCount);

        scene.Paint();

        if (scene.Host.IsUpdatePending)
        {
            scene.Paint();
        }

        Assert.IsFalse(scene.Host.IsUpdatePending, "painting settled the requested frame");
    }

    [TestMethod]
    public void AProactiveWrapperIsOffByDefault()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsFalse(scene.PumpIdle(), "no wrapper opted in, so there is no idle handler");
        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(0, child.MeasureCount);
    }

    [TestMethod]
    public void AClearedProactivePropertyRemovesTheWrapperFromTheIdleQueue()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
            ProactiveLayout = true,
        };

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);
        wrapper.ProactiveLayout = false;

        Assert.IsFalse(scene.PumpIdle(), "no wrapper is left in the idle queue");
        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(0, child.MeasureCount);
    }

    [TestMethod]
    public void ProactiveWrappersBecomeLiveOnePerIdlePassInTreeOrder()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var wrappers = new List<LazyLayout>();
        var children = new List<SpyControl>();

        for (var i = 0; i < 3; i++)
        {
            var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
            var wrapper = new LazyLayout
            {
                AutoSize = true,
                Bounds = new SKRect(0f, 250f + i * 60f, 100f, 290f + i * 60f),
                Child = child,
                SpeculativeSize = new SKSize(100f, 40f),
                ProactiveLayout = true,
            };

            children.Add(child);
            wrappers.Add(wrapper);
            panel.Controls.Add(wrapper);
        }

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(scene.PumpIdle());
        Assert.IsTrue(wrappers[0].IsLive, "the first wrapper in tree order goes live first");
        Assert.IsFalse(wrappers[1].IsLive);
        Assert.IsFalse(wrappers[2].IsLive);

        scene.Layout();
        scene.Paint();
        Assert.IsTrue(children[0].MeasureCount > 0, "the first child is laid out after its idle pass");
        Assert.AreEqual(0, children[1].MeasureCount);
        Assert.AreEqual(0, children[2].MeasureCount);

        Assert.IsTrue(scene.PumpIdle());
        Assert.IsTrue(wrappers[1].IsLive, "the next pass takes the next wrapper");
        Assert.IsFalse(wrappers[2].IsLive);

        scene.Layout();
        scene.Paint();
        Assert.IsTrue(children[1].MeasureCount > 0, "the second child follows its own frame");
        Assert.AreEqual(0, children[2].MeasureCount);

        Assert.IsTrue(scene.PumpIdle());
        Assert.IsTrue(wrappers[2].IsLive, "the last wrapper follows on the third pass");

        scene.Layout();
        scene.Paint();

        Assert.IsFalse(scene.PumpIdle(), "with every wrapper live there is nothing left for idle");
        Assert.IsTrue(children[2].MeasureCount > 0, "and its child is laid out too");
    }

    private sealed class SpyControl : Control
    {
        public SKSize PreferredSize { get; set; }

        public int MeasureCount { get; private set; }

        public int LayoutCount { get; private set; }

        public int PaintCount { get; private set; }

        protected override SKSize MeasureContent(SKSize availableSize)
        {
            MeasureCount++;
            return PreferredSize;
        }

        protected override void OnLayout() => LayoutCount++;

        protected override void OnPaintBackground(SKCanvas canvas, SKRect rect)
        {
            PaintCount++;
            base.OnPaintBackground(canvas, rect);
        }
    }
}
