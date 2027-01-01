using SkiaSharp;
using Kolvir;
using System.Runtime.CompilerServices;

namespace Kolvir.Tests;

/// <summary>
/// The two passes of the input route: a key press or release aimed at the focused control, and a
/// pointer press, release, move or wheel turn aimed at the hit or captured control, are offered to
/// that control and then to each of its ancestors, so a container sees the input of the control it
/// holds without taking the focus for itself.
/// </summary>
/// <remarks>
/// The route has one path and two passes over it. These tests pin that the capture handlers run
/// root first and the bubble handlers target first, that the existing <see cref="Control.OnKeyDown"/>
/// and <see cref="Control.OnKeyUp"/> handling still runs exactly once and only at the control the key
/// was aimed at, and that stopping propagation in the capture pass skips that handling. The pointer
/// events travel the same path, with the pointer capture overriding the target and nothing else.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class InputRoutingTests : HeadlessTestBase
{
    [TestMethod]
    public void AHandlerOnAnAncestorSeesTheKeyItsFocusedChildSaw()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var seen = new List<string>();
        panel.AddInputBubbleHandler((_, e) =>
        {
            var key = (KeyEventArgs)e;
            seen.Add($"{key.Key} on {(e.Target == child ? "the child" : "somewhere else")}");
        });

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "A on the child" },
            seen,
            "the panel hears the key the child received, and the event names the child as its target");
    }

    [TestMethod]
    public void AReleaseTravelsTheSamePathAsThePress()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var seen = new List<Key>();
        panel.AddInputBubbleHandler((_, e) => seen.Add(((KeyEventArgs)e).Key));

        scene.TypeKey(Key.A);

        CollectionAssert.AreEqual(
            new[] { Key.A, Key.A },
            seen.ToArray(),
            "both halves of a keystroke reach the container, so a key pressed in a child can be released in it");
        CollectionAssert.AreEqual(
            new[] { "down A", "up A" },
            child.Events.ToArray(),
            "and the child still runs its own press and release handling");
    }

    [TestMethod]
    public void TheTargetsOwnHandlingStillRunsAndStillClaimsTheKey()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        Assert.IsTrue(
            scene.Host.ProcessKeyDown(Key.A),
            "a key the control claimed is reported to the platform as consumed");

        scene.KeyUp(Key.A);

        CollectionAssert.AreEqual(
            new[] { "down A", "up A" },
            child.Events.ToArray(),
            "the override that handled keys before the route existed still handles them");
    }

    [TestMethod]
    public void BubbleHandlersRunBeforeTheControlsOwnHandling()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var seen = new List<string>();
        child.AddInputBubbleHandler((_, _) => seen.Add("bubble handler"));
        child.AddKeyDownHandler((_, _) => seen.Add("key down handler"));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "bubble handler", "key down handler" },
            seen.ToArray(),
            "the bubble handler sees the key before the control acts on it, which is what lets a handler suppress it");
        CollectionAssert.AreEqual(
            new[] { "down A" },
            child.Events.ToArray(),
            "and the control's own handling runs after both handlers");
    }

    [TestMethod]
    public void PreventDefaultSkipsTheTargetsOwnHandlingAndTheWalkCarriesOn()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);
        child.AddInputBubbleHandler((_, e) => e.PreventDefault());

        var consumed = scene.Host.ProcessKeyDown(Key.A);

        Assert.AreEqual(0, child.Events.Count, "nothing acts on the key at the target");
        Assert.AreEqual(1, onPanel, "and the containers above still see it");
        Assert.IsFalse(consumed, "an event nobody claimed is left to the platform");
    }

    [TestMethod]
    public void AControlThatOverridesOnInputBubbleWithoutCallingBaseLosesItsOwnHandling()
    {
        var child = new SwallowingBubble { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        scene.Key(Key.A);

        Assert.AreEqual(
            0,
            child.Downs,
            "an override that skips base suppresses the legacy dispatch, the same way every other override hides what its base does");
    }

    [TestMethod]
    public void ADisabledControlRaisesItsHandlersAndDoesNotActOnTheKey()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        // Disabling a control that holds the focus clears it, so the host has no target to aim a
        // key at; what is left to check is the rule the route itself relies on - the handlers run
        // and the legacy virtual, which is where the enabled gate lives, does not. The route is what
        // keeps a disabled subtree off an event (the tests below), so this one calls the dispatcher
        // directly: a disabled node the route would have skipped still cannot act.
        child.Enabled = false;
        Assert.IsNull(scene.Host.FocusedControl, "disabling the focused control gives up the focus");

        var onChild = 0;
        child.AddInputBubbleHandler((_, _) => onChild++);

        var e = new KeyEventArgs(Key.A) { Target = child, Kind = InputEventKind.KeyPress };
        child.RaiseInputBubble(e);

        Assert.AreEqual(1, onChild, "the dispatcher is not gated on enabled, and its handlers still run");
        Assert.AreEqual(0, child.Events.Count, "but its own handling does not");
    }

    [TestMethod]
    public void ADisabledControlStopsTheEventAtItselfAndItsSubtree()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var disabled = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        disabled.Controls.Add(child);
        root.Controls.Add(disabled);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var order = new List<string>();
        Control? seenTarget = null;
        root.AddInputCaptureHandler((_, _) => order.Add("root capture"));
        root.AddInputBubbleHandler((_, e) =>
        {
            order.Add("root bubble");
            seenTarget = e.Target;
        });
        disabled.AddInputCaptureHandler((_, _) => order.Add("disabled capture"));
        disabled.AddInputBubbleHandler((_, _) => order.Add("disabled bubble"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));
        child.AddMouseMoveHandler((_, _) => order.Add("child handling"));

        // A disabled subtree is already invisible to the hit test, so the only way a press is aimed
        // inside one is a pointer capture taken before the container was disabled - a control that
        // becomes disabled while it holds the pointer. That is the path this test routes.
        scene.Press(child);
        CollectionAssert.AreEqual(
            new[]
            {
                "root capture", "disabled capture", "child capture",
                "child bubble", "disabled bubble", "root bubble",
            },
            order,
            "the whole path is walked while nothing is disabled");

        order.Clear();
        seenTarget = null;
        child.Events.Clear();
        disabled.Enabled = false;

        scene.MoveTo(child);

        CollectionAssert.AreEqual(
            new[] { "root capture", "root bubble" },
            order,
            "the capture walk stops before the disabled container and the bubble walk starts at the "
            + "first control above it, so neither the container nor the control inside it is offered the move");
        Assert.AreEqual(0, child.Events.Count, "and the target's own handling never runs");
        Assert.AreSame(
            child,
            seenTarget,
            "the event still names the control it was aimed at, which is why the legacy virtual was never dispatched");
    }

    [TestMethod]
    public void AControlUnderADisabledAncestorGetsNothingEither()
    {
        // Only the outermost container is disabled. The panel inside it is nominally enabled, so a
        // walk that asked each control's own flag instead of EffectiveInert would let it through
        // and offer it - and its child - an event the disabled subtree is meant to keep out.
        var child = new PointerLog { Dock = DockStyle.Fill };
        var inner = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var disabled = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var outer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        inner.Controls.Add(child);
        disabled.Controls.Add(inner);
        outer.Controls.Add(disabled);
        root.Controls.Add(outer);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var order = new List<string>();
        root.AddInputCaptureHandler((_, _) => order.Add("root capture"));
        outer.AddInputCaptureHandler((_, _) => order.Add("outer capture"));
        disabled.AddInputCaptureHandler((_, _) => order.Add("disabled capture"));
        inner.AddInputCaptureHandler((_, _) => order.Add("inner capture"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));
        inner.AddInputBubbleHandler((_, _) => order.Add("inner bubble"));
        disabled.AddInputBubbleHandler((_, _) => order.Add("disabled bubble"));
        outer.AddInputBubbleHandler((_, _) => order.Add("outer bubble"));
        root.AddInputBubbleHandler((_, _) => order.Add("root bubble"));

        scene.Press(child);
        order.Clear();
        child.Events.Clear();
        disabled.Enabled = false;

        scene.MoveTo(child);

        CollectionAssert.AreEqual(
            new[] { "root capture", "outer capture", "outer bubble", "root bubble" },
            order,
            "the event is confined to the reachable prefix of the path: the enabled ancestors above the "
            + "disabled container see both passes, and nothing from the container down sees anything");
        Assert.IsTrue(
            inner.Enabled.TryGetValue<InheritedValue>(out _),
            "the inner panel's own flag was never touched");
        Assert.IsTrue(inner.EffectiveInert, "but it is inert all the same, which is what keeps it out");
        Assert.AreEqual(0, child.Events.Count, "nothing inside the disabled subtree acted on the move");
    }

    [TestMethod]
    public void AnInertControlStopsTheEventAtItselfAndItsSubtree()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var inert = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        inert.Controls.Add(child);
        root.Controls.Add(inert);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var order = new List<string>();
        root.AddInputCaptureHandler((_, _) => order.Add("root capture"));
        root.AddInputBubbleHandler((_, _) => order.Add("root bubble"));
        inert.AddInputCaptureHandler((_, _) => order.Add("inert capture"));
        inert.AddInputBubbleHandler((_, _) => order.Add("inert bubble"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));

        scene.Press(child);
        order.Clear();
        child.Events.Clear();

        inert.Inert = true;

        scene.MoveTo(child);

        Assert.IsTrue(child.EffectiveEnabled, "inertness says nothing about what the control can do");
        CollectionAssert.AreEqual(
            new[] { "root capture", "root bubble" },
            order,
            "the passes stop at an inert node exactly as they do at a disabled one");
        Assert.AreEqual(0, child.Events.Count, "and the control inside it is never offered the event");
    }

    [TestMethod]
    public void ADisabledRootLeavesNoHandlerOnThePath()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(child);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var order = new List<string>();
        root.AddInputCaptureHandler((_, _) => order.Add("root capture"));
        root.AddInputBubbleHandler((_, _) => order.Add("root bubble"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));
        child.AddMouseMoveHandler((_, _) => order.Add("child handling"));

        // The press captures the pointer, so the move afterwards is aimed at the child without the
        // hit test having a say: the path is root > child with the root disabled, which is the one
        // path the rule leaves entirely unvisited.
        scene.Press(child);
        CollectionAssert.AreEqual(
            new[] { "root capture", "child capture", "child bubble", "root bubble" },
            order,
            "the reachable round trip is the whole path, which is what the disabled one is about to lose");

        order.Clear();
        child.Events.Clear();
        root.Enabled = false;

        scene.MoveTo(child);

        Assert.AreEqual(0, order.Count, "a disabled root means neither pass visits any node, the root included");
        Assert.AreEqual(0, child.Events.Count, "and the target's own handling never runs");
    }

    [TestMethod]
    public void AnAllEnabledPathStillWalksEveryNodeOnBothPasses()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        middle.Controls.Add(child);
        root.Controls.Add(middle);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var order = new List<string>();
        root.AddInputCaptureHandler((_, _) => order.Add("root capture"));
        middle.AddInputCaptureHandler((_, _) => order.Add("middle capture"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));
        child.AddMouseDownHandler((_, _) => order.Add("child handling"));
        middle.AddInputBubbleHandler((_, _) => order.Add("middle bubble"));
        root.AddInputBubbleHandler((_, _) => order.Add("root bubble"));

        scene.Press(child);

        CollectionAssert.AreEqual(
            new[]
            {
                "root capture", "middle capture", "child capture",
                "child bubble", "child handling", "middle bubble", "root bubble",
            },
            order,
            "with nothing disabled the capture pass covers the whole path down and the bubble pass the whole path back up");
    }

    [TestMethod]
    public void ADisabledSubtreeIsSkippedByTheWheelToo()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var disabled = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        disabled.Controls.Add(child);
        root.Controls.Add(disabled);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        var order = new List<string>();
        root.AddInputCaptureHandler((_, _) => order.Add("root capture"));
        root.AddMouseWheelHandler((_, _) => order.Add("root handling"));
        root.AddInputBubbleHandler((_, _) => order.Add("root bubble"));
        disabled.AddInputCaptureHandler((_, _) => order.Add("disabled capture"));
        disabled.AddInputBubbleHandler((_, _) => order.Add("disabled bubble"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));

        scene.Press(child);
        order.Clear();
        child.Events.Clear();
        disabled.Enabled = false;

        Assert.IsFalse(
            scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 40f), -48f),
            "a turn inside a disabled subtree is claimed by nobody");

        CollectionAssert.AreEqual(
            new[] { "root capture", "root bubble", "root handling" },
            order,
            "the wheel's own handling is still dispatched at every node on the pass, but only on the "
            + "reachable prefix: the root's bubble handlers run before its own handling, the way they do at the target");
        Assert.AreEqual(0, child.Events.Count, "the control inside the disabled subtree was never offered the turn");
    }

    [TestMethod]
    public void ThePathIsRootFirstAndTheBubblePassWalksItBackwards()
    {
        var inner = new KeyLog { Dock = DockStyle.Fill };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var outer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        middle.Controls.Add(inner);
        outer.Controls.Add(middle);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        inner.Focus();

        // The path itself is a buffer on the host now rather than a fresh array per event, so the
        // order is pinned where it is observable: the capture pass is the path read front to back,
        // and the bubble pass is the same path read back to front.
        var capture = new List<Control>();
        var order = new List<Control>();
        outer.AddInputCaptureHandler((sender, _) => capture.Add((Control)sender));
        middle.AddInputCaptureHandler((sender, _) => capture.Add((Control)sender));
        inner.AddInputCaptureHandler((sender, _) => capture.Add((Control)sender));
        outer.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));
        middle.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));
        inner.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new Control[] { outer, middle, inner },
            capture,
            "the path runs from the root down to the target, which is the order the capture pass walks it in");

        CollectionAssert.AreEqual(
            new Control[] { inner, middle, outer },
            order,
            "and the bubble pass visits the target first, then each ancestor, in the reverse of the path");
    }

    [TestMethod]
    public void ARouteStartedFromAHandlerDoesNotRewriteTheOuterWalksPath()
    {
        // The outer key is aimed at inner, whose path is outer > middle > inner. A handler on it
        // moves the focus and presses a key aimed at other, whose path is only outer > other. The
        // two paths disagree at index 1, which is where the outer walk still has to go when the
        // nested route returns - so a buffer shared by both walks would send it to the wrong node,
        // silently, for the rest of the outer event.
        var inner = new KeyLog { Dock = DockStyle.Fill };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        middle.Controls.Add(inner);
        var other = new KeyLog { Dock = DockStyle.Fill };
        var outer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        outer.Controls.Add(middle);
        outer.Controls.Add(other);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        var outerWalk = new List<string>();
        var nestedWalk = new List<string>();
        var nested = false;

        inner.AddInputBubbleHandler((_, e) =>
        {
            if (e.Target != inner)
            {
                return;
            }

            outerWalk.Add("inner");

            if (nested)
            {
                return;
            }

            nested = true;
            other.Focus();
            scene.Host.ProcessKeyDown(Key.B);
        });

        middle.AddInputBubbleHandler((_, e) =>
        {
            if (e.Target == inner)
            {
                outerWalk.Add("middle");
            }
        });

        outer.AddInputBubbleHandler((_, e) =>
        {
            if (e.Target == inner)
            {
                outerWalk.Add("outer");
            }
            else if (e.Target == other)
            {
                nestedWalk.Add("outer");
            }
        });

        inner.Focus();
        scene.Host.ProcessKeyDown(Key.A);

        CollectionAssert.AreEqual(
            new[] { "outer" },
            nestedWalk.ToArray(),
            "the handler really did route a second key, aimed at the control it moved the focus to");

        CollectionAssert.AreEqual(
            new[] { "down B" },
            other.Events.ToArray(),
            "and that key reached its own target");

        CollectionAssert.AreEqual(
            new[] { "inner", "middle", "outer" },
            outerWalk.ToArray(),
            "the outer walk still visits its own nodes, in its own order, after the nested one ran");
    }

    [TestMethod]
    public void ARoutedPointerMovesAllocationDoesNotGrowWithThePath()
    {
        // A pointer move is routed like any other event, and ProcessMouseMove runs at pointer rate,
        // so an array per route is an allocation per move - the cost section 8 of dev-docs/INPUT.md
        // names. The path is a buffer per host now, so a move must not cost more in a deeper tree.
        // Measuring two depths rather than asserting a byte count keeps the test about the path:
        // whatever else a move allocates, it allocates the same amount at both depths.
        long shallow = SteadyStateMoveAllocation(pathDepth: 2);
        long deep = SteadyStateMoveAllocation(pathDepth: 8);

        Assert.AreEqual(
            shallow,
            deep,
            $"10,000 routed pointer moves allocated {shallow} bytes on a 2-node path and {deep} bytes on an 8-node one");
    }

    /// <summary>
    /// Builds a chain of <paramref name="pathDepth"/> panels in a real scene, then reports the bytes
    /// 10,000 routed pointer moves over the deepest one allocate in the steady state.
    /// </summary>
    /// <param name="pathDepth">How many nodes the routed event's path has, the target included.</param>
    /// <returns>The bytes the measured moves allocated on this thread.</returns>
    private static long SteadyStateMoveAllocation(int pathDepth)
    {
        Panel root = new() { Dock = DockStyle.Fill, Padding = Thickness.Empty };

        for (int i = 1; i < pathDepth; i++)
        {
            var parent = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
            parent.Controls.Add(root);
            root = parent;
        }

        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var point = scene.CenterOf(root);

        // The first walk at a depth is the one that grows the host's buffer, and the loop is run
        // twice so that a one-off cost - a tier-up JIT, the first hit test - lands in the warm
        // window. Neither the warm-up nor the discarded window is folded into the measured one.
        scene.MoveTo(point);
        scene.MoveTo(point);

        _ = MoveAllocation(scene.Host, point, 10_000);

        return MoveAllocation(scene.Host, point, 10_000);
    }

    /// <summary>Moves the pointer <paramref name="count"/> times and reports the bytes that allocated.</summary>
    /// <param name="host">The host to drive.</param>
    /// <param name="point">Where to move to.</param>
    /// <param name="count">How many moves to measure.</param>
    /// <returns>The bytes allocated on this thread by the loop.</returns>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static long MoveAllocation(UiHost host, SKPoint point, int count)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < count; i++)
        {
            host.ProcessMouseMove(point);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [TestMethod]
    public void AKeyTheTargetClaimsDoesNotReachItsAncestors()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);

        scene.Key(Key.A);

        Assert.AreEqual(0, onPanel, "an event the target claimed stops at the target, which is what stopPropagation means");
    }

    [TestMethod]
    public void ACaptureHandlerOnAnAncestorSeesTheKeyBeforeItsFocusedChildDoes()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var outer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        middle.Controls.Add(child);
        outer.Controls.Add(middle);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        child.Focus();

        var order = new List<string>();
        outer.AddInputCaptureHandler((_, _) => order.Add("outer capture"));
        middle.AddInputCaptureHandler((_, _) => order.Add("middle capture"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "outer capture", "middle capture", "child capture", "child bubble" },
            order.ToArray(),
            "the capture pass runs from the root down to the target before the bubble pass starts");
        CollectionAssert.AreEqual(
            new[] { "down A" },
            child.Events.ToArray(),
            "and the key still reaches the child's own handling");
    }

    [TestMethod]
    public void StopPropagationInTheCapturePassSkipsTheTargetsOwnHandling()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanelBubble = 0;
        panel.AddInputBubbleHandler((_, _) => onPanelBubble++);
        panel.AddInputCaptureHandler((_, e) => e.StopPropagation());

        var consumed = scene.Host.ProcessKeyDown(Key.A);

        Assert.AreEqual(
            0,
            child.Events.Count,
            "a key stopped in the capture pass never reaches the target's own handling");
        Assert.AreEqual(0, onPanelBubble, "and the bubble pass does not run at all");
        Assert.IsTrue(consumed, "the capture pass claimed the key");
    }

    [TestMethod]
    public void TheTargetCanStopItsOwnCaptureVisitAndNeverReachItsKeyDown()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        child.AddInputCaptureHandler((_, e) => e.StopPropagation());

        var consumed = scene.Host.ProcessKeyDown(Key.A);

        Assert.IsTrue(consumed, "the target claimed the key on its capture visit");
        Assert.AreEqual(
            0,
            child.Events.Count,
            "a control that stops propagation in its own capture visit never reaches its own key handling");
    }

    [TestMethod]
    public void TheTargetIsVisitedByBothPassesAndIsCapturingTellsThemApart()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var visits = new List<string>();
        child.AddInputCaptureHandler((_, e) => visits.Add($"capture {e.IsCapturing}"));
        child.AddInputBubbleHandler((_, e) => visits.Add($"bubble {e.IsCapturing}"));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "capture True", "bubble False" },
            visits.ToArray(),
            "the target sees the event on both passes, and IsCapturing says which visit it is in");
    }

    [TestMethod]
    public void ADisabledMenuItemsShortcutFallsThroughToTheFocusedControl()
    {
        var saved = 0;
        var save = new MenuItem("&Save", () => saved++)
        {
            Shortcut = new Shortcut(Key.S, Modifiers.Control),
            Enabled = false,
        };
        var bar = new MenuBar(new Menu("&File", save));
        var box = new TextBox { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(box, 200f, 80f);

        scene.Window.MenuBar = bar;
        scene.Host.PerformLayout();
        box.Focus();

        var seen = new List<Key>();
        box.AddKeyDownHandler((_, e) => seen.Add(e.Key));

        var consumed = scene.Host.ProcessKeyDown(Key.S, Modifiers.Control);

        Assert.IsFalse(consumed, "a disabled item does not claim its shortcut");
        Assert.AreEqual(0, saved, "and its command does not run");
        CollectionAssert.AreEqual(
            new[] { Key.S },
            seen.ToArray(),
            "the key reaches the focused control instead of vanishing");
    }

    [TestMethod]
    public void AltFMnemonicOpensTheMenuWithoutTheFocusedTextBoxSeeingTheKey()
    {
        var bar = new MenuBar(new Menu("&File", new MenuItem("&Save")));
        var box = new TextBox { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(box, 200f, 80f);

        scene.Window.MenuBar = bar;
        scene.Host.PerformLayout();
        box.Focus();

        var seen = new List<Key>();
        box.AddInputCaptureHandler((_, e) => seen.Add(((KeyEventArgs)e).Key));
        box.AddKeyDownHandler((_, e) => seen.Add(e.Key));

        Assert.IsTrue(scene.Host.ProcessKeyDown(Key.F, Modifiers.Alt), "the mnemonic claims the key");

        Assert.IsNotNull(scene.Host.MenuBar, "the window has an in-window bar");
        Assert.IsTrue(scene.Host.MenuBar!.IsMenuOpen, "and Alt+F opens the File menu");
        Assert.AreEqual(0, seen.Count, "the text box sees the key on neither pass");
    }

    [TestMethod]
    public void TheSecondPressOfAHeldKeyIsMarkedAsARepeat()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        scene.Key(Key.A);
        scene.Key(Key.A, isRepeat: true);
        scene.Key(Key.A, isRepeat: true);
        scene.KeyUp(Key.A);

        CollectionAssert.AreEqual(
            new[] { false, true, true },
            child.PressRepeats,
            "the first press is not a repeat and every press of the held key after it is");
        CollectionAssert.AreEqual(
            new[] { "down A", "down A", "down A", "up A" },
            child.Events,
            "repeats travel the chain as ordinary presses rather than being filtered out of it");
    }

    [TestMethod]
    public void BothPassesSeeTheRepeatFlag()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var seen = new List<string>();
        child.AddInputCaptureHandler((_, e) => seen.Add($"capture {((KeyEventArgs)e).IsRepeat}"));
        child.AddInputBubbleHandler((_, e) => seen.Add($"bubble {((KeyEventArgs)e).IsRepeat}"));

        scene.Key(Key.Backspace);
        scene.Key(Key.Backspace, isRepeat: true);

        CollectionAssert.AreEqual(
            new[]
            {
                "capture False",
                "bubble False",
                "capture True",
                "bubble True",
            },
            seen,
            "a capture handler that ignores repeats and one that acts on them both read the same flag");
    }

    [TestMethod]
    public void ASinkIsToldWhichPressesAreRepeats()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var sink = new RepeatRecordingSink();
        using var registration = scene.Host.AddInputSink(sink);

        scene.Key(Key.Escape);
        scene.Key(Key.Escape, isRepeat: true);

        CollectionAssert.AreEqual(
            new[] { false, true },
            sink.Repeats,
            "the first tier receives every press and can tell the user's from the platform's");
        Assert.AreEqual(0, child.Events.Count, "the sink took both presses");
    }

    [TestMethod]
    public void PreventDefaultExpressesAReadOnlyFieldWithoutClaimingTheKey()
    {
        var box = new TextBox { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(box);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        box.Focus();
        scene.Type("ab");
        Assert.AreEqual("ab", box.Text, "the field has something to delete");

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);

        // The read-only state, expressed where it belongs: nothing at the target acts, and nothing is
        // claimed either, so the containers above still see the key.
        box.AddInputBubbleHandler((_, e) => e.PreventDefault());

        var consumed = scene.Host.ProcessKeyDown(Key.Backspace);

        Assert.AreEqual("ab", box.Text, "the field did not act on the key");
        Assert.AreEqual(1, onPanel, "and the containers above still see it");
        Assert.IsFalse(
            consumed,
            "a key nobody claimed is not reported as consumed, which is what a Handled that lied about acting would do");
    }

    [TestMethod]
    public void AControlCanExpressItsReadOnlyStateFromItsOwnCaptureVisit()
    {
        var child = new ReadOnlyFromCapture { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);

        var consumed = scene.Host.ProcessKeyDown(Key.Backspace);

        Assert.AreEqual(
            0,
            child.Downs,
            "the control skips its own handling without claiming the key, so nothing above it is told a lie");
        Assert.AreEqual(1, onPanel, "and the container above still sees the key");
        Assert.IsFalse(consumed, "the key is declined rather than claimed");
    }

    [TestMethod]
    public void TheTextFollowsHandledRatherThanDefaultPrevented()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();
        child.AddInputBubbleHandler((_, e) => e.PreventDefault());

        Assert.IsFalse(
            scene.Host.ProcessKeyDown(Key.A),
            "a key the tree declined to act on but did not claim is left to the platform, so its character still arrives");

        child.AddInputBubbleHandler((_, e) => e.StopPropagation());

        Assert.IsTrue(
            scene.Host.ProcessKeyDown(Key.A),
            "a key the tree claimed is reported as consumed, which is what stops the text and the composition that would follow");
    }

    [TestMethod]
    public void ABubbleHandlerOnAPanelSeesThePressAndTheReleaseOnItsChild()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        var seen = new List<string>();
        panel.AddInputBubbleHandler((_, e) => seen.Add(
            $"{e.Kind} on {(ReferenceEquals(e.Target, child) ? "the child" : "somewhere else")}"));

        scene.Press(child);
        scene.Release(child);

        CollectionAssert.AreEqual(
            new[] { "PointerPress on the child", "PointerRelease on the child" },
            seen,
            "the container hears both halves of a click on the control it holds");
        CollectionAssert.AreEqual(
            new[] { "down Left", "up Left" },
            child.Events,
            "and the child still runs its own press and release handling");
    }

    [TestMethod]
    public void ACaptureHandlerOnAPanelSeesThePressBeforeItsChild()
    {
        var child = new PointerLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        var order = new List<string>();
        panel.AddInputCaptureHandler((_, _) => order.Add("panel capture"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));
        child.AddMouseDownHandler((_, _) => order.Add("child handling"));
        panel.AddInputBubbleHandler((_, _) => order.Add("panel bubble"));

        scene.Press(child);

        CollectionAssert.AreEqual(
            new[] { "panel capture", "child capture", "child bubble", "child handling", "panel bubble" },
            order,
            "a press travels the capture pass root first and the bubble pass target first");
    }

    [TestMethod]
    public void APointerCaptureOverridesTheTargetAndKeepsThePath()
    {
        var first = new PointerLog { Bounds = new SKRect(0f, 0f, 200f, 40f) };
        var second = new PointerLog { Bounds = new SKRect(0f, 40f, 200f, 120f) };
        var root = new Panel { Padding = Thickness.Empty };
        root.Controls.Add(first);
        root.Controls.Add(second);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        var releases = new List<string>();
        root.AddInputBubbleHandler((_, e) =>
        {
            if (e.Kind == InputEventKind.PointerRelease)
            {
                releases.Add(ReferenceEquals(e.Target, first) ? "the first" : "the second");
            }
        });

        scene.Press(first);

        // The pointer moves off the pressed control and onto its sibling, and the release follows
        // the capture rather than the hit test (**D23**) ...
        scene.MoveTo(second);
        scene.Release(second);

        Assert.AreEqual(
            "up Left",
            first.Events.Last(),
            "the control that received the press received the move and the release");
        Assert.IsFalse(second.Events.Count > 0, "the sibling under the pointer received nothing");
        Assert.AreEqual(
            "the first",
            releases.Single(),
            "and the capture changed the target, not the path: the containers above still saw it (**D7**)");
        Assert.IsNull(scene.Host.CapturedControl, "the release ended the capture");
    }

    [TestMethod]
    public void APointerCaptureDoesNotSkipTheHostsPointerTracking()
    {
        var under = new PointerLog { Bounds = new SKRect(0f, 0f, 200f, 40f), TabStop = true };
        var captured = new PointerLog { Bounds = new SKRect(0f, 40f, 200f, 120f) };
        var root = new Panel { Padding = Thickness.Empty };
        root.Controls.Add(under);
        root.Controls.Add(captured);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        scene.Host.CaptureMouse(captured);
        scene.MoveTo(under);

        Assert.AreSame(under, scene.Host.HoveredControl, "the host still tracks the control under the pointer");
        Assert.AreEqual(
            "move",
            captured.Events.Single(),
            "while the captured control is where the move is routed (**D19**)");

        scene.Press(under);

        Assert.AreSame(under, scene.Host.FocusedControl, "a press still moves the focus");
        Assert.AreSame(under, scene.Host.CapturedControl, "and captures the control it landed on");
    }

    [TestMethod]
    public void APointerReleaseFollowsTheCaptureNotTheFocus()
    {
        var first = new PointerLog { Bounds = new SKRect(0f, 0f, 200f, 40f) };
        var second = new PointerLog { Bounds = new SKRect(0f, 40f, 200f, 120f) };
        var root = new Panel { Padding = Thickness.Empty };
        root.Controls.Add(first);
        root.Controls.Add(second);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        scene.Press(first);
        second.Focus();

        Assert.AreSame(second, scene.Host.FocusedControl, "the focus moved between the press and the release");

        scene.Release(first);

        Assert.AreEqual(
            "up Left",
            first.Events.Last(),
            "the button that received the press receives the release, whatever the focus does (**D23**)");
    }

    [TestMethod]
    public void AWheelTurnStopsAtTheFirstControlThatClaimsIt()
    {
        var child = new PointerLog { Bounds = new SKRect(0f, 0f, 200f, 80f), ClaimWheel = true };
        var outer = new Panel { Padding = Thickness.Empty };
        outer.Controls.Add(child);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        var outerWheels = 0;
        outer.AddMouseWheelHandler((_, _) => outerWheels++);

        Assert.IsTrue(
            scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 40f), -48f),
            "the child claimed the turn");
        CollectionAssert.AreEqual(new[] { "wheel" }, child.Events, "the child was offered the turn");
        Assert.AreEqual(0, outerWheels, "and the container was not, because the turn stopped where it was claimed");

        child.ClaimWheel = false;

        Assert.IsFalse(
            scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 40f), -48f),
            "a turn nobody claims is left to the platform");
        Assert.AreEqual(1, outerWheels, "and the container above the child is still offered one it can take");
    }

    [TestMethod]
    public void TheWheelTravelsTheSamePathAsThePress()
    {
        var child = new PointerLog { Bounds = new SKRect(0f, 0f, 200f, 80f) };
        var outer = new Panel { Padding = Thickness.Empty };
        outer.Controls.Add(child);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        var order = new List<string>();
        outer.AddInputCaptureHandler((_, _) => order.Add("outer capture"));
        outer.AddInputBubbleHandler((_, _) => order.Add("outer bubble"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));
        child.AddMouseWheelHandler((_, _) => order.Add("child handling"));

        Assert.IsFalse(
            scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 40f), -48f),
            "nobody claimed the turn");

        CollectionAssert.AreEqual(
            new[] { "outer capture", "child bubble", "child handling", "outer bubble" },
            order,
            "the wheel travels the same capture and bubble passes as a press");
    }

    [TestMethod]
    public void EveryNodeOnThePathGetsThePointerInItsOwnCoordinates()
    {
        var child = new Panel { Bounds = new SKRect(40f, 30f, 140f, 90f), Padding = Thickness.Empty };
        var root = new Panel { Padding = Thickness.Empty };
        root.Controls.Add(child);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        var atChild = SKPoint.Empty;
        var atRoot = SKPoint.Empty;
        child.AddInputBubbleHandler((_, e) =>
        {
            if (e.Kind == InputEventKind.PointerMove)
            {
                atChild = ((MouseEventArgs)e).Location;
            }
        });
        root.AddInputBubbleHandler((_, e) =>
        {
            if (e.Kind == InputEventKind.PointerMove)
            {
                atRoot = ((MouseEventArgs)e).Location;
            }
        });

        scene.MoveTo(new SKPoint(60f, 50f));

        Assert.AreEqual(20f, atChild.X, 0.01f, "the child hears the pointer in its own space");
        Assert.AreEqual(20f, atChild.Y, 0.01f);
        Assert.AreEqual(60f, atRoot.X, 0.01f, "and the container hears the same pointer in the host's");
        Assert.AreEqual(50f, atRoot.Y, 0.01f);
    }

    [TestMethod]
    public void HoverEnterAndLeaveStayOnThePointerAndKeepTheirOrder()
    {
        var child = new Panel { Bounds = new SKRect(20f, 20f, 120f, 80f), Padding = Thickness.Empty };
        var outer = new Panel { Padding = Thickness.Empty, HoverIncludesChildren = true };
        outer.Controls.Add(child);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        var order = new List<string>();
        outer.AddMouseEnterHandler((_, _) => order.Add("outer enter"));
        outer.AddMouseLeaveHandler((_, _) => order.Add("outer leave"));
        child.AddMouseEnterHandler((_, _) => order.Add("child enter"));
        child.AddMouseLeaveHandler((_, _) => order.Add("child leave"));

        scene.MoveTo(new SKPoint(50f, 50f));

        CollectionAssert.AreEqual(
            new[] { "outer enter", "child enter" },
            order,
            "enter goes shallowest first");

        order.Clear();
        scene.MoveTo(new SKPoint(5f, 5f));

        CollectionAssert.AreEqual(
            new[] { "child leave" },
            order,
            "moving within the container leaves only the child, deepest first");

        order.Clear();
        scene.Host.ProcessMouseLeave();

        CollectionAssert.AreEqual(
            new[] { "outer leave" },
            order,
            "and leaving the surface ends the container's hover too");
    }

    [TestMethod]
    public void HoverEnterAndLeaveCarryThePointerInTheControlsOwnCoordinates()
    {
        var child = new Panel { Bounds = new SKRect(20f, 20f, 120f, 80f), Padding = Thickness.Empty };
        var outer = new Panel { Padding = Thickness.Empty };
        outer.Controls.Add(child);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        MouseEventArgs? enter = null;
        MouseEventArgs? leave = null;
        child.AddMouseEnterHandler((_, e) => enter = e);
        child.AddMouseLeaveHandler((_, e) => leave = e);

        scene.Host.ProcessMouseMove(new SKPoint(50f, 50f), Modifiers.Alt);

        Assert.IsNotNull(enter);
        Assert.AreSame(child, enter.Target);
        Assert.AreEqual(30f, enter.Location.X, 0.01f);
        Assert.AreEqual(30f, enter.Location.Y, 0.01f);
        Assert.AreEqual(new SKPoint(50f, 50f), enter.HostLocation);
        Assert.AreEqual(MouseButtons.None, enter.Button);
        Assert.AreEqual(Modifiers.Alt, enter.Modifiers);

        scene.Host.ProcessMouseMove(new SKPoint(5f, 5f), Modifiers.Shift);

        Assert.IsNotNull(leave);
        Assert.AreSame(child, leave.Target);
        Assert.AreEqual(-15f, leave.Location.X, 0.01f);
        Assert.AreEqual(-15f, leave.Location.Y, 0.01f);
        Assert.AreEqual(new SKPoint(5f, 5f), leave.HostLocation);
        Assert.AreEqual(MouseButtons.None, leave.Button);
        Assert.AreEqual(Modifiers.Shift, leave.Modifiers);
    }

    [TestMethod]
    public void MouseMoveCarriesTheButtonsCurrentlyHeld()
    {
        using var panel = new Panel { Padding = Thickness.Empty };
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        var moves = new List<MouseEventArgs>();
        panel.AddMouseMoveHandler((_, e) => moves.Add(e));

        var pressed = new SKPoint(10f, 10f);
        var dragged = new SKPoint(20f, 20f);
        scene.Host.ProcessMouseMove(pressed);
        scene.Host.ProcessMouseDown(pressed, MouseButtons.Left);
        scene.Host.ProcessMouseMove(dragged);
        scene.Host.ProcessMouseUp(dragged, MouseButtons.Left);
        scene.Host.ProcessMouseMove(pressed);

        Assert.AreEqual(3, moves.Count);
        Assert.AreEqual(MouseButtons.None, moves[0].Buttons);
        Assert.AreEqual(MouseButtons.Left, moves[1].Buttons, "the held button travels with the move");
        Assert.AreEqual(MouseButtons.None, moves[1].Button, "and a move names no changed button");
        Assert.AreEqual(MouseButtons.None, moves[2].Buttons, "the release cleared it");
        Assert.AreEqual(new SKPoint(20f, 20f), moves[1].Location);
    }

    [TestMethod]
    public void ARightClickStillReachesTheControlsContextMenu()
    {
        var button = new Button("Go") { Bounds = new SKRect(0f, 0f, 200f, 40f) };
        button.ContextMenu = new ContextMenu().Add("Own row");
        var other = new Panel { Bounds = new SKRect(0f, 40f, 200f, 120f), Padding = Thickness.Empty };
        var root = new Panel { Padding = Thickness.Empty };
        root.Controls.Add(button);
        root.Controls.Add(other);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        using var presenter = new RecordingPresenter();

        var presses = 0;
        button.AddInputBubbleHandler((_, e) =>
        {
            if (e.Kind == InputEventKind.PointerPress)
            {
                presses++;
            }
        });

        var point = scene.CenterOf(button);
        scene.Host.ProcessMouseDown(point, MouseButtons.Right);

        // A pointer capture held elsewhere must not move the menu: the context menu selects its
        // target by hit test, so the capture is only the routed pointer's target (**D19**).
        scene.Host.CaptureMouse(other);

        Assert.IsTrue(scene.Host.ProcessContextMenu(point), "the right-click still shows a menu");
        Assert.AreEqual(1, presses, "the right press travelled the path first");
        Assert.AreEqual("Own row", presenter.Shown!.Items[0].Text, "and the menu is the control's own, unchanged");
    }

    [TestMethod]
    public void ARightClickRaisesTheContextMenuWhenItsClickHandlerDoesNotSuppressTheDefault()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        panel.ContextMenu = new ContextMenu().Add("Own row");
        using var scene = HeadlessScene.Create(panel, 200f, 120f);

        using var presenter = new RecordingPresenter();

        int clicks = 0;
        int menuEvents = 0;
        panel.AddClickHandler((_, e) =>
        {
            clicks++;
            Assert.AreEqual(MouseButtons.Right, e.Button, "the click names the right button");
        });
        using (panel.AddContextMenuOpeningHandler(_ => menuEvents++))
        {
            var point = new SKPoint(50f, 50f);
            scene.Host.ProcessMouseDown(point, MouseButtons.Right);
            scene.Host.ProcessMouseUp(point, MouseButtons.Right);

            Assert.IsTrue(scene.Host.ProcessContextMenu(point), "the default context menu opens");
        }

        Assert.AreEqual(1, clicks);
        Assert.AreEqual(1, menuEvents, "the context menu opening handler sees the right click's menu");
        Assert.IsNotNull(presenter.Shown);
    }

    [TestMethod]
    public void ARightClickClickHandlerCanSuppressTheContextMenuEvents()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        panel.ContextMenu = new ContextMenu().Add("Own row");
        using var scene = HeadlessScene.Create(panel, 200f, 120f);

        using var presenter = new RecordingPresenter();

        int clicks = 0;
        int menuEvents = 0;
        panel.AddClickHandler((_, e) =>
        {
            clicks++;
            e.PreventDefault();
        });
        using (panel.AddContextMenuOpeningHandler(_ => menuEvents++))
        {
            var point = new SKPoint(50f, 50f);
            scene.Host.ProcessMouseDown(point, MouseButtons.Right);
            scene.Host.ProcessMouseUp(point, MouseButtons.Right);

            Assert.IsFalse(
                scene.Host.ProcessContextMenu(point),
                "suppressing the click's default keeps the context menu from opening");
        }

        Assert.AreEqual(1, clicks);
        Assert.AreEqual(0, menuEvents, "no context menu opening events run when the click suppressed its default");
        Assert.IsNull(presenter.Shown, "and no menu is handed to the presenter");
    }

    /// <summary>A control that records the pointer handling it receives, and can claim wheel turns.</summary>
    private sealed class PointerLog : Control
    {
        public List<string> Events { get; } = [];

        public bool ClaimWheel { get; set; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Events.Add($"down {e.Button}");
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            Events.Add($"up {e.Button}");
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Events.Add("move");
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Events.Add("wheel");

            if (ClaimWheel)
            {
                e.Handled = true;
            }
        }
    }

    /// <summary>Keeps the menu a process-wide presenter was asked to show, and restores the one before it.</summary>
    private sealed class RecordingPresenter : IContextMenuPresenter, IDisposable
    {
        private readonly IContextMenuPresenter? _previous = ContextMenuPresenter.Current;

        public RecordingPresenter() => ContextMenuPresenter.Current = this;

        public ContextMenu? Shown { get; private set; }

        public void Show(ContextMenuRequest request) => Shown = request.Menu;

        public void Dispose() => ContextMenuPresenter.Current = _previous;
    }

    /// <summary>A control that records the key handling it receives, and can claim every key.</summary>
    private sealed class KeyLog : Control
    {
        public List<string> Events { get; } = [];

        /// <summary>The repeat flag of each press this control handled, in order.</summary>
        public List<bool> PressRepeats { get; } = [];

        public bool ClaimKeys { get; set; }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            Events.Add($"down {e.Key}");
            PressRepeats.Add(e.IsRepeat);

            if (ClaimKeys)
            {
                e.Handled = true;
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            Events.Add($"up {e.Key}");
        }
    }

    /// <summary>A sink that takes every press and records whether it was a repeat.</summary>
    private sealed class RepeatRecordingSink : IInputSink
    {
        /// <summary>The repeat flag of each press this sink was offered, in order.</summary>
        public List<bool> Repeats { get; } = [];

        public bool ProcessKeyDown(Key key, Modifiers modifiers, bool isRepeat)
        {
            Repeats.Add(isRepeat);
            return true;
        }

        public bool ProcessTextInput(string text) => true;
    }

    /// <summary>
    /// A control whose read-only state is expressed the way D2 says it should be: it declines to act
    /// on the key from its own capture visit and claims nothing.
    /// </summary>
    private sealed class ReadOnlyFromCapture : Control
    {
        public int Downs { get; private set; }

        protected override void OnInputCapture(InputEventArgs e)
        {
            base.OnInputCapture(e);

            if (ReferenceEquals(e.Target, this))
            {
                e.PreventDefault();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e) => Downs++;
    }

    /// <summary>A control that takes the bubble pass for itself without calling base.</summary>
    private sealed class SwallowingBubble : Control
    {
        public int Downs { get; private set; }

        protected override void OnInputBubble(InputEventArgs e)
        {
        }

        protected override void OnKeyDown(KeyEventArgs e) => Downs++;
    }
}
