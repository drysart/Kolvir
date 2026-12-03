using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The bubble pass of the input route: a key press or release aimed at the focused control is
/// offered to that control and then to each of its ancestors, so a container sees the keys of the
/// control it holds without taking the focus for itself.
/// </summary>
/// <remarks>
/// The route has one path and, in this stage, one pass over it. The capture pass, and the pointer
/// events that will travel the same path, are not here yet: what these tests pin is that the
/// existing <see cref="Control.OnKeyDown"/> and <see cref="Control.OnKeyUp"/> handling still runs,
/// exactly once and only at the control the key was aimed at, and that the bubble handlers around it
/// run in the documented order.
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
        // and the legacy virtual, which is where the enabled gate lives, does not.
        child.Enabled = false;
        Assert.IsNull(scene.Host.FocusedControl, "disabling the focused control gives up the focus");

        var onChild = 0;
        child.AddInputBubbleHandler((_, _) => onChild++);

        var e = new KeyEventArgs(Key.A) { Target = child, Kind = InputEventKind.KeyPress };
        child.RaiseInputBubble(e);

        Assert.AreEqual(1, onChild, "a disabled control is still on the route and its handlers still run");
        Assert.AreEqual(0, child.Events.Count, "but its own handling does not");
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

        CollectionAssert.AreEqual(
            new Control[] { outer, middle, inner },
            inner.BuildInputPath(),
            "the path runs from the root down to the target");

        var order = new List<Control>();
        outer.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));
        middle.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));
        inner.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new Control[] { inner, middle, outer },
            order,
            "and the bubble pass visits the target first, then each ancestor, in the reverse of the path");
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

    /// <summary>A control that records the key handling it receives, and can claim every key.</summary>
    private sealed class KeyLog : Control
    {
        public List<string> Events { get; } = [];

        public bool ClaimKeys { get; set; }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            Events.Add($"down {e.Key}");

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
