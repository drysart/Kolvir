using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Kolvir.Backend.Headless;
using Kolvir.Multiline;

namespace Kolvir.Feature.Animations.Tests;

/// <summary>
/// Animated scrolling: the container's displayed position driven a frame at a time by the feature, with
/// the assigned position - what the application asked for - staying exactly where the container put it.
/// </summary>
/// <remarks>
/// <para>
/// The clock is the harness's, so time moves only when a test moves it: every duration below is a
/// number of milliseconds advanced by hand, never a wait. The scheduler is the one the application was
/// given for the same reason the package's other tests do it that way - what is being proved is the
/// production path, not a stand-in beside it.
/// </para>
/// <para>
/// The wheel and the keys go through the host's own entry points, so what attaches a container is the
/// route a real turn takes, not a test-side call to the subscription. That is the whole point of the
/// bootstrap tests: an application that configures a duration and touches no per-control member must
/// still glide, which nothing but the real path can prove.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Animations")]
public sealed class ScrollAnimationTests : AnimationsTestBase
{
    private static readonly TimeSpan TwoHundred = TimeSpan.FromMilliseconds(200);

    // ---- The glide itself. ----

    [TestMethod]
    public void TheBootstrapGlidesWithNoPerControlMemberTouched()
    {
        // The application configures a non-zero default and nothing else: no ScrollDuration, no
        // ScrollToAnimated, no handler. If this snaps, the feature has no way to find a container.
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-150f);

        Assert.AreEqual(150f, panel.VerticalOffset, 0.01f, "the container assigned the target as it always does");
        Assert.AreEqual(0f, panel.DisplayVerticalOffset, 0.01f, "and the paint has not moved yet");
        Assert.IsTrue(panel.IsScrollAnimating, "the feature took the displayed pair");

        scene.Harness.Frame(100);

        Assert.IsTrue(
            panel.DisplayVerticalOffset > 0f && panel.DisplayVerticalOffset < 150f,
            $"half a duration in, the paint is on its way: {panel.DisplayVerticalOffset}");

        scene.Harness.Frame(100);

        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "the last frame lands exactly on the target");
        Assert.IsFalse(panel.IsScrollAnimating, "and nothing is left running");
        Assert.IsFalse(scene.Harness.Frames.IsRunning, "the clock stops when the last glide finishes");
    }

    [TestMethod]
    public void TheGlideFollowsTheDefaultEaseOutCubicFrameByFrame()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-150f);

        // 150 px over 200 ms on EaseOutCubic: 1 - (1 - t)^3 at a quarter, a half and three quarters.
        foreach (var (milliseconds, expected) in new[] { (50, 86.71875f), (50, 131.25f), (50, 147.65625f), (50, 150f) })
        {
            scene.Harness.Frame(milliseconds);

            Assert.AreEqual(expected, panel.DisplayVerticalOffset, 0.02f, $"at {milliseconds} ms into the frame");
        }
    }

    [TestMethod]
    public void AGlideLandsTheDisplayExactlyOnTheAssignedOffset()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-150f);

        // Ease-out cubic is within a hundredth of a pixel of the target by 199 ms, so the frame the
        // timeline finishes on writes a value the frame dedup drops: 150 against 149.99998. The
        // settle that follows is the only thing left that can put the paint on the target, and it
        // must do so exactly rather than skipping the write as "the same frame".
        scene.Harness.Frame(199);

        Assert.IsTrue(panel.IsScrollAnimating, "the timeline has not finished yet");
        Assert.AreNotEqual(panel.VerticalOffset, panel.DisplayVerticalOffset, "and the paint is still short of it");

        scene.Harness.Frame(1);

        Assert.AreEqual(
            150f,
            panel.DisplayVerticalOffset,
            "the settled glide is on the assigned offset exactly, not a hundredth of a pixel short");
        Assert.AreEqual(panel.VerticalOffset, panel.DisplayVerticalOffset, "and the pair agrees bit-for-bit");
        Assert.IsFalse(panel.IsScrollAnimating, "with nothing left running");
    }

    [TestMethod]
    public void AGlideLeavesTheAssignedTargetAloneForTheWholeMotion()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        int layouts = 0;
        using var layoutSubscription = UiHost.AddLayoutCompletedHandler(_ => layouts++);
        layouts = 0;

        scene.Wheel(-150f);

        Assert.AreEqual(0, layouts, "a taken request raises no layout notification of its own");

        scene.Harness.Frame(50);

        Assert.IsTrue(layouts > 0, "a frame does notify, because the content moved under the viewport");
        Assert.AreEqual(150f, panel.VerticalOffset, 0.01f, "and the target never moved");
    }

    // ---- Reconciliation: every interruption ends somewhere defined. ----

    [TestMethod]
    public void ARetargetMidFlightStartsFromThePaintAndEndsOnTheSecondTarget()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-150f);
        scene.Harness.Frame(100);

        float reached = panel.DisplayVerticalOffset;
        Assert.IsTrue(reached > 0f && reached < 150f, "mid-flight");

        // A second turn while the first is still moving: the container assigns 200 (clamped to the
        // range) and the feature re-eases from where the paint actually is.
        scene.Wheel(-100f);

        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f, "the target moved as the container said it should");
        Assert.AreEqual(reached, panel.DisplayVerticalOffset, 0.01f, "and the paint did not jump forward");

        scene.Harness.Frame(1);

        Assert.IsTrue(
            panel.DisplayVerticalOffset >= reached,
            "the retarget continues the motion rather than starting again from zero");

        scene.Harness.Frame(200);

        Assert.AreEqual(200f, panel.DisplayVerticalOffset, 0.01f, "the completed glide ends on the second target");
        Assert.IsFalse(panel.IsScrollAnimating);
    }

    [TestMethod]
    public void AScrollToMidFlightDeclinesAndSnaps()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-150f);
        scene.Harness.Frame(100);

        panel.ScrollTo(0f, 40f);

        Assert.AreEqual(40f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(40f, panel.DisplayVerticalOffset, 0.01f, "an exact scroll wins over the glide in flight");
        Assert.IsFalse(panel.IsScrollAnimating, "and the glide stopped with it");
        Assert.IsFalse(scene.Harness.Frames.IsRunning, "which leaves no clock running");

        scene.Harness.Frame(500);

        Assert.AreEqual(40f, panel.DisplayVerticalOffset, 0.01f, "and no frame arrives afterwards to move it back");
    }

    [TestMethod]
    public void AThumbDragMidFlightDeclinesAndSnaps()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-150f);
        scene.Harness.Frame(100);

        // The path a thumb drag takes: OnBarScrolled calls ScrollTo with ScrollCause.Thumb, which is a
        // cause no container claims as its own user scrolling.
        panel.ScrollTo(0f, 60f, ScrollCause.Thumb);

        Assert.AreEqual(60f, panel.DisplayVerticalOffset, 0.01f, "the drag is instant frame by frame");
        Assert.IsFalse(panel.IsScrollAnimating);
        Assert.IsFalse(scene.Harness.Frames.IsRunning);
    }

    [TestMethod]
    public void ADisposedHostStopsTheGlideAndReleasesThePaint()
    {
        var root = new Panel { Padding = Thickness.Empty };
        var panel = Panel();
        panel.Dock = DockStyle.Fill;
        root.Controls.Add(panel);

        using var scene = Scene.Create(root, TwoHundred);

        scene.Wheel(panel, -150f);
        scene.Harness.Frame(100);

        Assert.IsTrue(panel.IsScrollAnimating, "mid-flight");

        panel.Dispose();

        Assert.IsFalse(panel.IsScrollAnimating, "a disposed container is not left animating");
        Assert.AreEqual(
            panel.VerticalOffset,
            panel.DisplayVerticalOffset,
            0.01f,
            "and the release left the paint on the target");

        scene.Harness.Frame(500);

        Assert.AreEqual(panel.VerticalOffset, panel.DisplayVerticalOffset, 0.01f, "no frame arrives afterwards");
        Assert.IsFalse(scene.Harness.Frames.IsRunning, "the clock is idle");
    }

    // ---- The two halves: the application's defaults and the per-control overrides. ----

    [TestMethod]
    public void AZeroDurationSnapsOnTheSameTurnAndStartsNoClock()
    {
        // An application that replaces the defaults with zero means every scroll is instant.
        using var scene = Scene.Create(Panel(), TimeSpan.Zero);

        var panel = scene.Panel;

        scene.Wheel(-150f);

        Assert.AreEqual(150f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "a zero duration is instant");
        Assert.IsFalse(panel.IsScrollAnimating);
        Assert.AreEqual(0, scene.Harness.Frames.Starts, "and it never asked for a frame");
    }

    [TestMethod]
    public void WithNoSchedulerADurationSnapsRatherThanFreezingTheControl()
    {
        // Defaults registered and a duration set, but no AddAnimations() and so no clock. The handler
        // must decline: the container snaps, and nothing waits for a frame that will not arrive.
        using var scene = Scene.Create(Panel(), duration: null, register: false, defaultsOnly: TwoHundred);

        var panel = scene.Panel;
        panel.ScrollDuration = TwoHundred;

        scene.Wheel(-150f);

        Assert.AreEqual(150f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "no clock means no glide, not a frozen control");
        Assert.IsFalse(panel.IsScrollAnimating);
        Assert.AreEqual(0, scene.Harness.Frames.Starts);
    }

    [TestMethod]
    public void APerControlZeroMakesOnePanelInstant()
    {
        var root = new Panel { Padding = Thickness.Empty };
        var instant = Panel();
        instant.Dock = DockStyle.Top;
        instant.Height = 45f;
        var gliding = Panel();
        gliding.Dock = DockStyle.Top;
        gliding.Height = 45f;

        root.Controls.Add(instant);
        root.Controls.Add(gliding);

        using var scene = Scene.Create(root, TwoHundred, height: 100f);

        instant.ScrollDuration = TimeSpan.Zero;

        scene.Wheel(instant, -40f);
        scene.Wheel(gliding, -40f);

        Assert.AreEqual(40f, instant.DisplayVerticalOffset, 0.01f, "zero is a value, not an absence");
        Assert.IsFalse(instant.IsScrollAnimating);
        Assert.AreEqual(0f, gliding.DisplayVerticalOffset, 0.01f, "while the other panel inherits the duration");
        Assert.IsTrue(gliding.IsScrollAnimating);
    }

    [TestMethod]
    public void APerControlDurationMakesOnePanelAnimateWhenTheApplicationAsksForNone()
    {
        var root = new Panel { Padding = Thickness.Empty };
        var instant = Panel();
        instant.Dock = DockStyle.Top;
        instant.Height = 45f;
        var gliding = Panel();
        gliding.Dock = DockStyle.Top;
        gliding.Height = 45f;

        root.Controls.Add(instant);
        root.Controls.Add(gliding);

        using var scene = Scene.Create(root, TimeSpan.Zero, height: 100f);

        gliding.ScrollDuration = TwoHundred;

        scene.Wheel(instant, -40f);
        scene.Wheel(gliding, -40f);

        Assert.AreEqual(40f, instant.DisplayVerticalOffset, 0.01f, "the application's zero still decides for this one");
        Assert.IsFalse(instant.IsScrollAnimating);
        Assert.AreEqual(0f, gliding.DisplayVerticalOffset, 0.01f, "and the override is what makes the other one move");
        Assert.IsTrue(gliding.IsScrollAnimating);

        scene.Harness.Frame(200);

        Assert.AreEqual(40f, gliding.DisplayVerticalOffset, 0.01f);
    }

    [TestMethod]
    public void APerControlEasingIsTheCurveTheGlideUses()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;
        panel.ScrollEasing = Easing.Linear;

        scene.Wheel(-150f);
        scene.Harness.Frame(50);

        Assert.AreEqual(37.5f, panel.DisplayVerticalOffset, 0.01f, "linear at a quarter of the duration is a quarter of the way");
        Assert.AreSame(Easing.Linear, panel.ScrollEasing);

        scene.Harness.Frame(150);

        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f);
    }

    [TestMethod]
    public void ReplacingTheDefaultsDoesNotChangeTheGlideInFlight()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;
        scene.Wheel(-150f);

        scene.Harness.Frame(100);

        // A settings page saving halfway through the motion.
        var defaults = scene.Application.Services.GetRequiredService<ScrollAnimationDefaults>();
        defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(600) };

        scene.Harness.Frame(100);

        Assert.AreEqual(
            150f,
            panel.DisplayVerticalOffset,
            0.01f,
            "the glide finished on the duration it started with, not the one just saved");
        Assert.IsFalse(panel.IsScrollAnimating);
    }

    [TestMethod]
    public void ARetargetAfterAReplacementUsesTheNewDuration()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;
        scene.Wheel(-50f);

        scene.Harness.Frame(100);

        float start = panel.DisplayVerticalOffset;
        Assert.IsTrue(start > 0f && start < 50f, "one glide is mid-flight");

        var defaults = scene.Application.Services.GetRequiredService<ScrollAnimationDefaults>();
        defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(400) };

        // A new request, so it reads what is in force now: the distance left, over 400 ms.
        scene.Wheel(-100f);

        scene.Harness.Frame(100);

        float curveAtAQuarter = (float)Easing.EaseOutCubic(0.25);
        float curveAtAHalf = (float)Easing.EaseOutCubic(0.5);
        float remaining = 150f - start;

        Assert.AreEqual(
            start + (remaining * curveAtAQuarter),
            panel.DisplayVerticalOffset,
            0.02f,
            "a quarter of the new duration has played");
        Assert.IsTrue(
            panel.DisplayVerticalOffset < start + (remaining * curveAtAHalf),
            "the duration it replaced would already be further along");

        scene.Harness.Frame(300);

        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "and it still lands on the target");
    }

    // ---- The containers' own declarations. ----

    [TestMethod]
    public void AListsKeyScrollingGlides()
    {
        var list = new BandedList(60) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = Scene.Create(list, TwoHundred);

        list.Focus();

        Assert.IsTrue(scene.Host.ProcessKeyDown(Key.End), "the list takes End");

        Assert.IsTrue(list.VerticalOffset > 0f, "the lead row moved and the view has to follow it");
        Assert.AreEqual(0f, list.DisplayVerticalOffset, 0.01f, "the paint has not moved yet");
        Assert.IsTrue(list.IsScrollAnimating, "a list declares its keys, so a key scroll glides");

        scene.Harness.Frame(200);

        Assert.AreEqual(list.VerticalOffset, list.DisplayVerticalOffset, 0.01f);
    }

    [TestMethod]
    public void ATextBoxCaretScrollStaysInstantEvenWhileItsWheelIsGliding()
    {
        using var scene = Box(out var box);

        scene.Wheel(box, -48f);

        Assert.IsTrue(box.IsScrollAnimating, "the wheel is the one cause the text box declares");

        box.CaretIndex = box.Text.Length;

        var host = (IScrollHost)box;

        Assert.AreEqual(
            host.VerticalOffset,
            host.DisplayVerticalOffset,
            0.01f,
            "a caret follow is exact and wins over the glide in flight");
        Assert.IsFalse(box.IsScrollAnimating);
        Assert.IsFalse(scene.Harness.Frames.IsRunning);
    }

    [TestMethod]
    public void ATextBoxWheelGlides()
    {
        using var scene = Box(out var box);

        scene.Wheel(box, -48f);

        var host = (IScrollHost)box;
        float target = host.VerticalOffset;

        Assert.IsTrue(target > 0f);
        Assert.AreEqual(0f, host.DisplayVerticalOffset, 0.01f);
        Assert.IsTrue(box.IsScrollAnimating);

        scene.Harness.Frame(200);

        Assert.AreEqual(target, host.DisplayVerticalOffset, 0.01f);
    }

    // ---- The opt-in. ----

    [TestMethod]
    public void NothingAnimatesWhenTheApplicationNeverOptedIn()
    {
        using var scene = Scene.Create(Panel(), duration: null, register: false);

        var panel = scene.Panel;
        panel.ScrollDuration = TwoHundred;   // stored, and nothing to run it on

        scene.Wheel(-150f);

        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "no package, no glide");
        Assert.IsFalse(panel.IsScrollAnimating);
        Assert.AreEqual(0, scene.Harness.Frames.Starts);
    }

    [TestMethod]
    public void TheRegisteredDefaultsAreTheDocumentedOnes()
    {
        var services = new ServiceCollection();
        services.AddAnimations();

        using var provider = services.BuildServiceProvider();
        var defaults = provider.GetRequiredService<ScrollAnimationDefaults>();

        Assert.AreSame(ScrollAnimationOptions.Default, defaults.Options, "the registration holds the type's default set");
        Assert.AreEqual(TimeSpan.FromMilliseconds(200), defaults.Options.Duration);
        Assert.AreEqual(Easing.EaseOutCubic(0.5d), defaults.Options.Easing(0.5d), 1e-9, "and the recommended curve");
    }

    [TestMethod]
    public void ASecondAddAnimationsIsANoOp()
    {
        var services = new ServiceCollection();
        services.AddAnimations();
        services.AddAnimations();

        Assert.AreEqual(
            1,
            services.Count(descriptor => descriptor.ServiceType == typeof(ScrollAnimationDefaults)),
            "one service, however many calls");

        using var provider = services.BuildServiceProvider();
        var defaults = provider.GetRequiredService<ScrollAnimationDefaults>();

        Assert.AreSame(ScrollAnimationOptions.Default, defaults.Options, "and the registered set is still the default");
    }

    [TestMethod]
    public void TheDefaultsCanBeReplacedWhileTheApplicationRuns()
    {
        var services = new ServiceCollection();
        services.AddAnimations();

        using var provider = services.BuildServiceProvider();
        var defaults = provider.GetRequiredService<ScrollAnimationDefaults>();

        defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(120) };

        Assert.AreEqual(TimeSpan.FromMilliseconds(120), defaults.Options.Duration);
        Assert.AreEqual(Easing.EaseOutCubic(0.5d), defaults.Options.Easing(0.5d), 1e-9, "the rest of the set is carried over");
        Assert.ThrowsExactly<ArgumentNullException>(() => defaults.Options = null!);
    }

    [TestMethod]
    public void APlainAddAnimationsGlidesOnTheDocumentedDefaults()
    {
        // Nothing but the opt-in, no per-control member touched: the registered set is what runs.
        using var scene = Scene.Create(Panel(), duration: null);

        var panel = scene.Panel;

        scene.Wheel(-150f);

        Assert.IsTrue(panel.IsScrollAnimating, "the wheel glides");

        scene.Harness.Frame(100);

        Assert.IsTrue(
            panel.DisplayVerticalOffset > 0f && panel.DisplayVerticalOffset < 150f,
            "half a duration in, the paint is on its way");

        scene.Harness.Frame(100);

        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "and 200 ms is the whole glide");
    }

    [TestMethod]
    public void ARetargetAfterARunningGlideUsesTheSameHandler()
    {
        // Two turns in a row on a container nobody touched per-control: the second must retarget the
        // glide, not replace its handler or add a second one.
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        scene.Wheel(-20f);
        scene.Harness.Frame(16);
        scene.Wheel(-20f);
        scene.Harness.Frame(200);

        Assert.AreEqual(40f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(40f, panel.DisplayVerticalOffset, 0.01f, "both detents landed");
        Assert.IsFalse(panel.IsScrollAnimating);
    }

    // ---- The explicit assignment. ----

    [TestMethod]
    public void TheAnimatedMembersAnimateExactlyLikeTheWheel()
    {
        using var scene = Scene.Create(Panel(), TwoHundred);

        var panel = scene.Panel;

        panel.ScrollToAnimated(0f, 120f);

        Assert.AreEqual(120f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(0f, panel.DisplayVerticalOffset, 0.01f);
        Assert.IsTrue(panel.IsScrollAnimating, "Explicit is taken whatever the container claims");

        scene.Harness.Frame(200);

        Assert.AreEqual(120f, panel.DisplayVerticalOffset, 0.01f);

        // ScrollByAnimated adds to the assigned pair, exactly as ScrollBy does.
        panel.ScrollByAnimated(0f, 20f);

        Assert.AreEqual(140f, panel.VerticalOffset, 0.01f, "the target moved from where the glide landed");
        Assert.IsTrue(panel.IsScrollAnimating);

        scene.Harness.Frame(200);

        Assert.AreEqual(140f, panel.AnimatedScrollOffset.Y, 0.01f, "the point reports the assigned pair");

        // The settable whole-position, and its getter.
        panel.AnimatedScrollOffset = new SKPoint(0f, 60f);

        Assert.AreEqual(60f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(140f, panel.DisplayVerticalOffset, 0.01f, "the setter is ScrollToAnimated, so it glides");

        scene.Harness.Frame(200);

        Assert.AreEqual(60f, panel.DisplayVerticalOffset, 0.01f);
        Assert.AreEqual(60f, panel.AnimatedScrollOffset.Y, 0.01f);
    }

    [TestMethod]
    public void TheAnimatedMembersDoNothingOnAControlThatCannotScroll()
    {
        var label = new Label("not a container");

        Assert.IsNull(label.ScrollDuration);

        label.ScrollDuration = TwoHundred;
        label.ScrollEasing = Easing.Linear;

        Assert.AreEqual(TwoHundred, label.ScrollDuration, "the value is stored, it is not a failure");
        Assert.AreSame(Easing.Linear, label.ScrollEasing);
        Assert.IsFalse(label.IsScrollAnimating);
        Assert.AreEqual(SKPoint.Empty, label.AnimatedScrollOffset);

        label.ScrollToAnimated(10f, 20f);
        label.ScrollByAnimated(10f, 20f);
        label.AnimatedScrollOffset = new SKPoint(30f, 40f);

        Assert.IsFalse(label.IsScrollAnimating, "and none of the three did anything");
    }

    // ---- Helpers. ----

    /// <summary>A panel with one band of content in it, scrollable on the vertical axis only.</summary>
    [TestMethod]
    public void ALayoutAnchorCorrectionRetargetsAnInFlightGlideInsteadOfSnappingOrDrifting()
    {
        var band = new Band(300f);
        var anchor = new ShiftOnLayoutAnchor();
        var panel = new Panel
        {
            Padding = Thickness.Empty,
            VerticalScroll = ScrollStyle.Automatic,
            ScrollAnchor = anchor,
        };
        panel.Controls.Add(band);

        using var scene = Scene.Create(panel, TwoHundred);

        scene.Wheel(-150f);
        scene.Harness.Frame(100);

        var beforeLayout = panel.DisplayVerticalOffset;
        Assert.IsTrue(panel.IsScrollAnimating);
        Assert.IsTrue(beforeLayout > 0f && beforeLayout < 150f);

        anchor.Shift = 40f;
        band.Bounds = new SKRect(0f, 0f, 100f, 320f);
        panel.PerformLayout();

        Assert.AreEqual(190f, panel.VerticalOffset, 0.01f, "the anchor moved the assigned target");
        Assert.AreEqual(
            beforeLayout + 40f,
            panel.DisplayVerticalOffset,
            0.01f,
            "the displayed position moved by the same layout correction, so the visible content did not jump");
        Assert.IsTrue(panel.IsScrollAnimating, "the glide was retargeted, not abandoned");

        scene.Harness.Frame(200);

        Assert.AreEqual(190f, panel.DisplayVerticalOffset, 0.01f, "and it lands on the corrected anchor target");
        Assert.IsFalse(panel.IsScrollAnimating);
    }

    private sealed class ShiftOnLayoutAnchor : ScrollAnchor
    {
        public float Shift { get; set; }

        public override object? Capture(Panel panel) => null;

        public override void Restore(Panel panel, object? state)
        {
            if (Shift != 0f)
            {
                panel.ScrollTo(panel.HorizontalOffset, panel.VerticalOffset + Shift);
            }
        }
    }

    private static Panel Panel()
    {
        var panel = new Panel
        {
            Padding = Thickness.Empty,
            VerticalScroll = ScrollStyle.Automatic,
        };

        panel.Controls.Add(new Band(300f));
        return panel;
    }

    /// <summary>One focused multi-line field holding a document far taller than the window.</summary>
    private static Scene Box(out TextBox box)
    {
        box = new TextBox(string.Join('\n', Enumerable.Range(1, 60).Select(line => $"line {line} of a long document")))
        {
            Dock = DockStyle.Fill,
        };

        box.Multiline = true;

        var scene = Scene.Create(box, TwoHundred, width: 320f, height: 60f);
        box.Focus();
        return scene;
    }

    /// <summary>A band as wide as the content area and as tall as it was built.</summary>
    private sealed class Band : Control
    {
        public Band(float height) => Bounds = new SKRect(0f, 0f, 100f, height);
    }

    /// <summary>A list whose rows are all one height, so a row can be named by its index.</summary>
    private sealed class BandedList : VirtualList
    {
        private readonly int _count;

        public BandedList(int count) => _count = count;

        public override int ItemCount => _count;

        public override string GetItemText(int index) =>
            index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public override object? GetItem(int index) => index;

        protected override float MeasureItemWidth() => 100f;

        protected override void OnDrawItem(SKCanvas canvas, int index, SKRect bounds, DrawItemState state, SKColor textColor) =>
            Painter.Fill(canvas, bounds, new SKColor((byte)(32 + (index * 6)), 0, 0));
    }

    /// <summary>
    /// A real application, a real window and a real control tree on the headless backend, with an
    /// animation harness behind the scheduler the application resolves.
    /// </summary>
    private sealed class Scene : IDisposable
    {
        private Scene(AnimationHarness harness, Application application, Window window, HeadlessWindowBackend backend)
        {
            Harness = harness;
            Application = application;
            Window = window;
            Backend = backend;
        }

        public AnimationHarness Harness { get; }

        public Application Application { get; }

        public Window Window { get; }

        public HeadlessWindowBackend Backend { get; }

        public UiHost Host => Backend.Host;

        /// <summary>The scene's scrollable panel, for the tests whose tree is one.</summary>
        public Panel Panel =>
            Window.Content as Panel ?? throw new InvalidOperationException("the scene's tree is not a panel");

        /// <param name="root">The control tree.</param>
        /// <param name="duration">
        /// The application-wide duration to put in force after registration, or null to leave the set
        /// <c>AddAnimations()</c> registered as it is.
        /// </param>
        /// <param name="register">False to build an application that never opted into the feature.</param>
        /// <param name="defaultsOnly">
        /// A duration to register with the defaults service and no scheduler at all, which is the one
        /// shape the parameterless registration cannot produce.
        /// </param>
        /// <param name="width">Client width.</param>
        /// <param name="height">Client height.</param>
        public static Scene Create(
            Control root,
            TimeSpan? duration,
            bool register = true,
            TimeSpan? defaultsOnly = null,
            float width = 200f,
            float height = 100f)
        {
            var harness = new AnimationHarness();

            var options = new ApplicationOptions();

            if (register || defaultsOnly is not null)
            {
                options.ConfigureServices = services =>
                {
                    if (register)
                    {
                        services.AddSingleton(harness.Scheduler);
                    }

                    if (defaultsOnly is { } withoutClock)
                    {
                        services.TryAddSingleton(new ScrollAnimationDefaults(new ScrollAnimationOptions { Duration = withoutClock }));
                    }
                    else
                    {
                        services.AddAnimations();
                    }
                };
            }

            var application = new Application(new HeadlessApplicationBackend(), options);

            if (register && defaultsOnly is null && duration is { } durationInForce)
            {
                var defaults = application.Services.GetRequiredService<ScrollAnimationDefaults>();
                defaults.Options = defaults.Options with { Duration = durationInForce };
            }

            var window = new Window("scroll", root) { ClientSize = new SKSize(width, height) };

            if (window.Backend is not HeadlessWindowBackend backend)
            {
                application.Dispose();
                harness.Dispose();
                throw new InvalidOperationException("the scene needs a headless window backend");
            }

            // The setter above already drove layout, but a second pass is what makes the scene
            // independent of that detail - and the feature anchors its capture handler on the pass.
            window.Host.PerformLayout();

            return new Scene(harness, application, window, backend);
        }

        /// <summary>Turns the wheel once over the centre of <paramref name="control"/>.</summary>
        public void Wheel(Control control, float delta)
        {
            var origin = control.GetPositionInHost();
            Backend.SimulateMouseWheel(
                new SKPoint(origin.X + (control.Width / 2f), origin.Y + (control.Height / 2f)),
                delta);
        }

        /// <summary>Turns the wheel once over the scene's panel.</summary>
        public void Wheel(float delta) => Wheel(Panel, delta);

        public void Dispose()
        {
            Window.Close();
            Application.Dispose();
            Harness.Dispose();
        }
    }
}
