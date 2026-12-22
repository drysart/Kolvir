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
    public void AProactiveWrapperStaysLazyUntilAnIdlePassLaysItOut()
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
        Assert.AreEqual(1, child.MeasureCount, "the idle pass lays the live child out");
        Assert.AreEqual(1, child.LayoutCount);
        Assert.IsTrue(scene.Host.IsUpdatePending, "the changed surface still needs a paint");

        scene.Paint();

        Assert.IsFalse(scene.Host.IsUpdatePending, "painting settled the changed surface");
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
    public void ProactiveWrappersBecomeLiveAndLayOutInOneIdlePassInTreeOrder()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var wrappers = new List<LazyLayout>();
        var children = new List<SpyControl>();
        var order = new List<int>();

        for (var i = 0; i < 3; i++)
        {
            var index = i;
            var child = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
            var wrapper = new LazyLayout
            {
                AutoSize = true,
                Bounds = new SKRect(0f, 250f + i * 60f, 100f, 290f + i * 60f),
                Child = child,
                SpeculativeSize = new SKSize(100f, 40f),
                ProactiveLayout = true,
            };
            wrapper.AddBecameLiveHandler(_ => order.Add(index));

            children.Add(child);
            wrappers.Add(wrapper);
            panel.Controls.Add(wrapper);
        }

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(scene.PumpIdle());
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, order, "wrappers become live in tree order");
        Assert.IsTrue(wrappers.All(wrapper => wrapper.IsLive), "one idle pass brings every pending wrapper live");
        Assert.IsTrue(children.All(child => child.MeasureCount > 0), "and lays every child out");
        Assert.IsTrue(children.All(child => child.LayoutCount > 0), "once each");

        scene.Paint();

        Assert.IsFalse(scene.PumpIdle(), "with every wrapper live there is nothing left for idle");
        Assert.IsFalse(scene.Host.IsUpdatePending, "and the painted surface is settled");
    }

    [TestMethod]
    public void NestedProactiveWrappersBecomeLiveInTreeOrderInOneIdlePass()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var innerChild = new SpyControl { PreferredSize = new SKSize(80f, 30f) };
        var inner = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 0f, 100f, 40f),
            Child = innerChild,
            SpeculativeSize = new SKSize(100f, 40f),
            ProactiveLayout = true,
        };
        var middle = new Panel
        {
            Padding = new Thickness(0f),
        };
        middle.Controls.Add(inner);

        var outer = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = middle,
            SpeculativeSize = new SKSize(100f, 40f),
            ProactiveLayout = true,
        };

        var order = new List<string>();
        outer.AddBecameLiveHandler(_ => order.Add("outer"));
        inner.AddBecameLiveHandler(_ => order.Add("inner"));

        panel.Controls.Add(outer);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(scene.PumpIdle());
        CollectionAssert.AreEqual(new[] { "outer", "inner" }, order, "an outer wrapper becomes live before the wrapper inside it");
        Assert.IsTrue(outer.IsLive);
        Assert.IsTrue(inner.IsLive);
        Assert.IsTrue(innerChild.MeasureCount > 0, "the nested child is laid out by the same idle pass");
    }

    [TestMethod]
    public void ABecameLiveHandlerThatInvalidatesDoesNotStopTheIdleBatch()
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
            wrapper.AddBecameLiveHandler(o => ((LazyLayout)o).Invalidate());

            children.Add(child);
            wrappers.Add(wrapper);
            panel.Controls.Add(wrapper);
        }

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(scene.PumpIdle());
        Assert.IsTrue(wrappers.All(wrapper => wrapper.IsLive), "host invalidation from the batch does not stop it");
        Assert.IsTrue(children.All(child => child.MeasureCount > 0), "and the batch still lays out every child");
    }

    [TestMethod]
    public void OtherWorkPendingStopsTheIdleBatchUntilItIsSettled()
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

        wrappers[0].AddBecameLiveHandler(o =>
            ((LazyLayout)o).Host!.Window!.Application.BeginInvoke(() => { }));

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(scene.PumpIdle());
        Assert.IsTrue(wrappers[0].IsLive);
        Assert.IsFalse(wrappers[1].IsLive, "the queued callback stops the batch before the second wrapper");
        Assert.IsFalse(wrappers[2].IsLive);
        Assert.AreEqual(0, children[0].MeasureCount, "and the next frame is left to settle the work");

        scene.Backend.DrainPending();
        scene.Layout();
        scene.Paint();

        if (scene.Host.IsUpdatePending)
        {
            scene.Paint();
        }

        Assert.IsTrue(scene.PumpIdle(), "the remaining wrappers run once the queued work is settled");
        Assert.IsTrue(wrappers[1].IsLive);
        Assert.IsTrue(wrappers[2].IsLive);
        Assert.IsTrue(children[1].MeasureCount > 0);
        Assert.IsTrue(children[2].MeasureCount > 0);
    }

    [TestMethod]
    public void AProactivelyLaidOutWrapperStillRaisesEffectiveInViewChangedWhenItScrollsIntoView()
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

        var inViewChanges = 0;
        wrapper.AddEffectiveInViewChangedHandler(o =>
        {
            if (((LazyLayout)o).EffectiveInView)
            {
                inViewChanges++;
            }
        });

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(scene.PumpIdle());
        scene.Layout();
        scene.Paint();

        if (scene.Host.IsUpdatePending)
        {
            scene.Paint();
        }

        Assert.IsTrue(wrapper.IsLive, "proactive layout made it live while off screen");
        Assert.IsTrue(child.MeasureCount > 0, "and measured its child");
        Assert.AreEqual(0, inViewChanges, "being live off screen is not the same as being in view");

        panel.ScrollTo(0f, 190f);

        Assert.AreEqual(1, inViewChanges, "scrolling it into view still raises the in-view event");
        Assert.IsTrue(wrapper.IsLive);
    }

    [TestMethod]
    public void BecomingLiveAndBecameLiveSurroundTheTransition()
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

        var events = new List<string>();
        wrapper.AddBecomingLiveHandler(o => events.Add($"becoming:{((LazyLayout)o).IsLive}"));
        wrapper.AddBecameLiveHandler(o => events.Add($"became:{((LazyLayout)o).IsLive}"));

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.AreEqual(0, events.Count, "nothing fires while the wrapper is lazy");

        Assert.IsTrue(scene.PumpIdle());

        CollectionAssert.AreEqual(
            new[] { "becoming:False", "became:True" },
            events,
            "BecomingLive runs while IsLive is still false, then BecameLive while it is true");
        Assert.IsTrue(wrapper.IsLive);

        scene.Layout();
        scene.Paint();
        panel.ScrollTo(0f, 190f);

        Assert.AreEqual(2, events.Count, "both events fire once and never again");
    }

    [TestMethod]
    public void BecomingLiveAndBecameLiveAlsoFireOnTheInViewPath()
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
            Bounds = new SKRect(0f, 0f, 100f, 40f),
            Child = child,
            SpeculativeSize = new SKSize(100f, 40f),
        };

        var events = new List<string>();
        wrapper.AddBecomingLiveHandler(o => events.Add($"becoming:{((LazyLayout)o).IsLive}"));
        wrapper.AddBecameLiveHandler(o => events.Add($"became:{((LazyLayout)o).IsLive}"));

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);

        Assert.IsTrue(wrapper.IsLive);
        CollectionAssert.AreEqual(
            new[] { "becoming:False", "became:True" },
            events);
    }

    [TestMethod]
    public void AThrowingBecomingLiveHandlerLeavesTheWrapperLazy()
    {
        var panel = new Panel
        {
            VerticalScroll = ScrollStyle.Always,
            Padding = new Thickness(0f),
            BackColor = SKColors.White,
        };

        var wrapper = new LazyLayout
        {
            AutoSize = true,
            Bounds = new SKRect(0f, 250f, 100f, 290f),
            Child = new SpyControl { PreferredSize = new SKSize(80f, 30f) },
            SpeculativeSize = new SKSize(100f, 40f),
            ProactiveLayout = true,
        };

        var attempts = 0;
        var becameLive = 0;
        Action<object> throwingHandler = _ =>
        {
            attempts++;
            throw new InvalidOperationException("boom");
        };
        wrapper.AddBecomingLiveHandler(throwingHandler);
        wrapper.AddBecameLiveHandler(_ => becameLive++);

        panel.Controls.Add(wrapper);

        using var scene = new InViewScene(panel, 200f, 100f);
        Exception? reported = null;
        scene.Application.AddUnhandledExceptionHandler((_, e) =>
        {
            reported = e.Exception;
            e.Handled = true;
        });

        Assert.IsTrue(scene.PumpIdle());
        Assert.IsInstanceOfType<InvalidOperationException>(reported);
        Assert.IsFalse(wrapper.IsLive);
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(0, becameLive);

        wrapper.RemoveBecomingLiveHandler(throwingHandler);
        Assert.IsTrue(scene.PumpIdle());
        Assert.IsTrue(wrapper.IsLive);
        Assert.AreEqual(1, becameLive);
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
