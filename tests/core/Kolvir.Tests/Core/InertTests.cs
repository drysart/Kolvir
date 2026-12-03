using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// <see cref="Control.Inert"/>: a control that paints exactly as it would and takes no part in
/// anything else. What <see cref="Control.EffectiveInert"/> resolves through the parent chain, the
/// one-way implication between it and <see cref="Control.EffectiveEnabled"/>, and the interaction
/// the tree does without it - hit testing, focus, the Tab order, hover and the selection walk.
/// </summary>
/// <remarks>
/// The rule these tests pin is the sharp one: an inert control behaves as though it were not in the
/// tree at all, except for layout, arrange and paint. Disabling a control is one way to make it
/// inert, so a disabled subtree gets all of this too; being inert is not a way to disable a control,
/// so an inert control still answers <see cref="Control.EffectiveEnabled"/> with true and paints
/// like a live one.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class InertTests : HeadlessTestBase
{
    [TestMethod]
    public void ANewControlIsNotNullInert()
    {
        using var control = new Control();

        Assert.IsTrue(
            control.Inert.TryGetValue<InheritedValue>(out _),
            "an unassigned Inert reads back as inherit");
        Assert.IsFalse(control.Inert.TryGetValue<bool>(out _));
        Assert.IsFalse(control.EffectiveInert, "inheriting resolves false at the root");
    }

    [TestMethod]
    public void ThePropertyReportsTheAssignment()
    {
        using var control = new Control();

        control.Inert = true;
        Assert.IsTrue(control.Inert.TryGetValue<bool>(out var inert));
        Assert.IsTrue(inert, "the property reports the true that was assigned");
        Assert.IsTrue(control.EffectiveInert);

        control.Inert = PropertyValue.Inherited;
        Assert.IsTrue(control.Inert.TryGetValue<InheritedValue>(out _));
        Assert.IsFalse(control.EffectiveInert);
    }

    [TestMethod]
    public void AnInertContainerMakesItsSubtreeInertWithoutDisablingIt()
    {
        var grandchild = new Control();
        var child = new Panel();
        var parent = new Panel { Inert = true };
        child.Controls.Add(grandchild);
        parent.Controls.Add(child);

        Assert.IsTrue(child.EffectiveInert, "inertness is inherited, so the child is inert too");
        Assert.IsTrue(grandchild.EffectiveInert, "and so is everything below it");
        Assert.IsTrue(grandchild.Enabled.TryGetValue<InheritedValue>(out _), "none of them had a flag set");
        Assert.IsTrue(
            grandchild.EffectiveEnabled,
            "and none of them is disabled, which is what still lets each of them paint as a live control");
    }

    [TestMethod]
    public void ADisabledControlIsInertAndAnInertControlIsStillEnabled()
    {
        using var disabled = new Button("disabled") { Enabled = false };
        using var inert = new Button("inert") { Inert = true };

        Assert.IsFalse(disabled.EffectiveEnabled);
        Assert.IsTrue(disabled.EffectiveInert, "a control that cannot act is not reachable either");

        Assert.IsTrue(inert.EffectiveEnabled, "inert says nothing about what the control can do");
        Assert.IsTrue(inert.EffectiveInert);

        disabled.Enabled = true;
        Assert.IsFalse(disabled.EffectiveInert, "enabling it takes the inertness its disabled state implied with it");
    }

    [TestMethod]
    public void EnablingADisabledSubtreeBringsBackOnlyWhatIsNotNullInert()
    {
        var tool = new Button("tool") { Inert = true };
        var container = new Panel();
        container.Controls.Add(tool);

        container.Enabled = false;
        Assert.IsTrue(tool.EffectiveInert);

        container.Enabled = true;
        Assert.IsTrue(tool.EffectiveInert, "the tool's own inert flag still holds it out");
        Assert.IsTrue(tool.EffectiveEnabled);
    }

    [TestMethod]
    public void InertHandlersFireOnlyWhenTheEffectiveAnswerChanges()
    {
        var child = new Panel();
        var parent = new Panel();
        parent.Controls.Add(child);

        int onChild = 0;
        child.AddInertChangedHandler(_ => onChild++);

        child.Inert = false;
        Assert.AreEqual(
            0,
            onChild,
            "false is the answer already in force, so nothing changed and nothing is announced");

        parent.Inert = true;
        Assert.AreEqual(1, onChild, "an inert container announces the change down its subtree");

        child.Inert = true;
        Assert.AreEqual(1, onChild, "a local assignment under an already-inert ancestor changes nothing");

        parent.Inert = false;
        Assert.AreEqual(
            1,
            onChild,
            "and a container that stops being inert changes nothing for a child that says it is inert itself");

        child.Inert = false;
        Assert.AreEqual(2, onChild, "which is the change that finally makes the child reachable again");
    }

    [TestMethod]
    public void AnAncestorsEnabledStateAnnouncesInertnessToo()
    {
        var button = new Button("go");
        var panel = new Panel();
        panel.Controls.Add(button);

        int onButton = 0;
        button.AddInertChangedHandler(_ => onButton++);

        panel.Enabled = false;

        Assert.AreEqual(1, onButton, "a disabled ancestor is an inert ancestor, so the subtree is told");
    }

    [TestMethod]
    public void AnInertControlIsNotHitTestedAndTheControlBehindItIs()
    {
        var behind = new Control { Dock = DockStyle.Fill };
        var layer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty, Inert = true };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(behind);
        root.Controls.Add(layer);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        var point = scene.CenterOf(behind);

        Assert.AreSame(
            behind,
            root.HitTest(point),
            "the hit test walks straight through the inert layer to the control under it");

        scene.Host.ProcessMouseDown(point, MouseButtons.Left);

        Assert.AreSame(behind, scene.Host.CapturedControl, "the press landed on the control behind the layer");
    }

    [TestMethod]
    public void AnInertSubtreeIsNotHitTestedAtAll()
    {
        var leaf = new Control { Dock = DockStyle.Fill };
        var layer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty, Inert = true };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        layer.Controls.Add(leaf);
        root.Controls.Add(layer);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        Assert.AreSame(
            root,
            root.HitTest(scene.CenterOf(leaf)),
            "nothing inside the inert layer is hit, so the point belongs to the container around it");
    }

    [TestMethod]
    public void ThePointerBehindAnInertLayerBecomesTheHoveredControl()
    {
        var behind = new Control { Dock = DockStyle.Fill };
        var layer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty, Inert = true };
        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(behind);
        root.Controls.Add(layer);
        using var scene = HeadlessScene.Create(root, 200f, 80f);

        scene.MoveTo(behind);

        Assert.AreSame(behind, scene.Host.HoveredControl, "the hover chain skips the inert layer");
        Assert.IsFalse(layer.IsMouseOver, "and the layer itself was never entered");
    }

    [TestMethod]
    public void AnInertControlDoesNotTakeTheFocus()
    {
        var inert = new Button("inert") { Dock = DockStyle.Fill, Inert = true };
        using var scene = HeadlessScene.Create(inert, 200f, 80f);

        inert.Focus();

        Assert.IsNull(scene.Host.FocusedControl, "focusing an inert control does nothing");
        Assert.IsFalse(inert.IsReachable, "and it is not reachable, which is the answer it failed on");
    }

    [TestMethod]
    public void MakingAnAncestorInertClearsTheFocusInsideIt()
    {
        var button = new Button("go") { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(button);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        button.Focus();
        Assert.AreSame(button, scene.Host.FocusedControl);

        panel.Inert = true;

        Assert.IsNull(scene.Host.FocusedControl, "a control inside an inert subtree gives the focus up");
        Assert.IsFalse(button.IsFocused);
    }

    [TestMethod]
    public void TabSkipsAnInertControlAndEverythingInsideIt()
    {
        var first = new Button("first") { Dock = DockStyle.Top };
        var skipped = new Button("skipped") { Dock = DockStyle.Top };
        var inner = new Button("inner") { Dock = DockStyle.Top };
        var container = new Panel { Dock = DockStyle.Top, Height = 60f, Padding = Thickness.Empty };
        var last = new Button("last") { Dock = DockStyle.Top };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        container.Controls.Add(inner);
        panel.Controls.Add(first);
        panel.Controls.Add(skipped);
        panel.Controls.Add(container);
        panel.Controls.Add(last);
        using var scene = HeadlessScene.Create(panel, 200f, 240f);

        skipped.Inert = true;
        container.Inert = true;

        first.Focus();
        scene.Key(Key.Tab);

        Assert.AreSame(
            last,
            scene.Host.FocusedControl,
            "Tab steps over an inert control and over an inert container's contents alike");

        scene.Key(Key.Tab, Modifiers.Shift);

        Assert.AreSame(first, scene.Host.FocusedControl, "and Shift+Tab steps back over the same two");
    }

    [TestMethod]
    public void APressOnAnInertSelectableControlSelectsNothing()
    {
        var label = new Control { Dock = DockStyle.Fill, Selectable = true, Text = "label" };
        using var scene = HeadlessScene.Create(label, 200f, 80f);

        var point = scene.CenterOf(label);

        scene.Host.ProcessMouseDown(point, MouseButtons.Left);

        Assert.IsTrue(label.IsSelected, "the control takes part in a selection while it is live");

        scene.Host.ProcessMouseUp(point, MouseButtons.Left);
        scene.Host.Selection.Clear();

        label.Inert = true;

        scene.Host.ProcessMouseDown(point, MouseButtons.Left);

        Assert.IsTrue(scene.Host.Selection.IsEmpty, "an inert control does not begin a selection");
    }
}
