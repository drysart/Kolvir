using Kolvir;
using SkiaSharp;

namespace Kolvir.Feature.VirtualDom.Tests;

/// <summary>
/// Composition: a component emitted as a node of another component's render keeps a mount of its own,
/// so its state updates reach its own subtree and nothing else.
/// </summary>
/// <remarks>
/// The parent decides that a child is there and where it sits; the child decides what it looks like and
/// re-renders itself when its own state changes. These tests hold the two halves of that apart: a
/// parent's render leaves the child alone, and a child's render leaves the parent alone.
/// </remarks>
[TestClass]
[TestCategory("VirtualDom")]
public sealed class CompositionTests
{
    [TestMethod]
    public void AChildComponentRendersInsideItsParent()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);

        using var mount = VirtualDomRuntime.Mount(host, parent);

        Assert.AreEqual(1, parent.Renders);
        Assert.AreEqual(1, child.Renders, "the child rendered once, for its first mount");
        Assert.AreEqual("one", Texts(mount).Single());
    }

    [TestMethod]
    public void AChildSetStateRendersOnlyTheChild()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        var control = ChildControls(mount).Single();

        child.Change("two");

        scene.Frame();

        Assert.AreEqual(2, child.Renders, "the child rendered its own new state");
        Assert.AreEqual(1, parent.Renders, "and the parent did not render at all");
        Assert.AreEqual("two", Texts(mount).Single(), "the screen followed the child's state");
        Assert.AreSame(control, ChildControls(mount).Single(), "the child's control was patched, not rebuilt");
    }

    [TestMethod]
    public void AParentRenderLeavesTheChildAlone()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        var control = ChildControls(mount).Single();

        parent.Bump();

        scene.Frame();

        Assert.AreEqual(2, parent.Renders);
        Assert.AreEqual(1, child.Renders, "emitting the child again does not re-render it");
        Assert.AreSame(control, ChildControls(mount).Single(), "nor rebuild its controls");
    }

    [TestMethod]
    public void RemovingAChildDisposesItsMount()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        parent.Hide(child);

        scene.Frame();

        Assert.AreEqual(0, ChildControls(mount).Count, "the child's controls went with it");

        child.Change("two");

        scene.Frame();

        Assert.AreEqual(1, child.Renders, "a removed child has no tree to patch");
    }

    [TestMethod]
    public void ReorderingKeyedChildrenMovesTheirControls()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var first = new Child("a");
        var second = new Child("b");
        var parent = new Parent(first, second);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        var childControls = ChildControls(mount);

        parent.Reverse();

        scene.Frame();

        var after = ChildControls(mount);
        Assert.AreEqual("b,a", string.Join(",", Texts(mount)), "the order followed the parent's state");
        Assert.AreSame(childControls[0], after[1], "the first child's control moved rather than being rebuilt");
        Assert.AreSame(childControls[1], after[0], "and so did the second's");
        Assert.AreEqual(1, first.Renders);
        Assert.AreEqual(1, second.Renders, "moving a child does not re-render it");
    }

    [TestMethod]
    public void ADifferentChildInTheSameSlotIsMountedAfresh()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var first = new Child("a");
        var parent = new Parent(first);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        var second = new Child("b");
        parent.Replace(first, second);

        scene.Frame();

        Assert.AreEqual("b", Texts(mount).Single(), "the slot shows the component the parent now asks for");
        Assert.AreEqual(1, second.Renders);

        first.Change("gone");

        scene.Frame();

        Assert.AreEqual(1, first.Renders, "the replaced child was disposed, so its state goes nowhere");
    }

    [TestMethod]
    public void AComponentCannotBeMountedTwice()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");

        // One instance in two places would leave the first mount patching a component that no longer
        // points at it, so the second place fails instead.
        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => VirtualDomRuntime.Mount(host, new Parent(child, child)));

        StringAssert.Contains(exception.Message, "already mounted");
    }

    [TestMethod]
    public void AComponentNodeCannotBeTheRootOfAMount()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);

        var exception = Assert.ThrowsExactly<ArgumentException>(
            () => VirtualDomRuntime.Mount(host, (VNode)new VComponent(new Child("one"))));

        StringAssert.Contains(exception.Message, nameof(ComponentMount));
    }

    [TestMethod]
    public void AComponentNodeCannotAlsoBeGivenChildren()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => VirtualDomRuntime.Mount(host, new ChildWithChildren(new Child("one"))));

        StringAssert.Contains(exception.Message, "cannot be given Children");
    }

    [TestMethod]
    public void AComponentNodeGivenOnlyNullsWasGivenNoChildren()
    {
        // The rule above has to agree with what the walk does with a child list, and the walk drops
        // nulls - so a component handed nothing but nulls has not been given children, which is what
        // lets an optional child be written the same way on a component node as on any other.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");

        using var mount = VirtualDomRuntime.Mount(host, new ChildWithOptionalChild(child));

        Assert.AreEqual(1, child.Renders, "the component renders its own tree and no other");
        Assert.AreEqual(1, ((Panel)mount.Root!).Controls.Count, "and the null added nothing beside it");
    }

    [TestMethod]
    public void AComponentChildOfAComponentChildRenders()
    {
        // Nesting is the ordinary shape of a screen, so depth has to work without a special case: each
        // level mounts, patches and disposes its own subtree.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var leaf = new Child("deep");
        var middle = new Wrapper(new Wrapper(leaf));
        using var mount = VirtualDomRuntime.Mount(host, middle);

        Assert.AreEqual("deep", ((Label)Descend(mount.Root!, 3)).Text);

        middle.Bump();

        scene.Frame();

        Assert.AreEqual(1, leaf.Renders, "a render three levels up does not reach the leaf");
        Assert.AreEqual("deep", ((Label)Descend(mount.Root!, 3)).Text);
    }

    /// <summary>Walks the single-child chain a wrapper makes, so a depth can be checked by label.</summary>
    private static Control Descend(Control control, int depth)
    {
        for (int i = 0; i < depth; i++)
        {
            control = ((Panel)control).Controls.OfType<Control>().Last();
        }

        return control;
    }

    /// <summary>A component whose whole state is the text in a box it renders.</summary>
    private sealed class Editor : Component
    {
        internal string Text { get; private set; } = string.Empty;

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;

            return new VPanel
            {
                Dock = DockStyle.Fill,
                Children =
                [
                    new VTextBox
                    {
                        Dock = DockStyle.Fill,
                        Text = Text,
                        TextChanged = sender => Edit(sender),
                    },
                ],
            };
        }

        private void Edit(object sender)
        {
            if (sender is not TextBox box || string.Equals(box.Text, Text, StringComparison.Ordinal))
            {
                return;
            }

            Text = box.Text;
            SetState();
        }
    }

    /// <summary>A component that changes the kind of its root node, which no patch can follow.</summary>
    private sealed class Swapper : Component
    {
        private bool _swapped;

        public override VNode Render() => _swapped
            ? new VLabel { Text = "now a label" }
            : new VPanel { Dock = DockStyle.Fill };

        internal void Swap()
        {
            _swapped = true;
            SetState();
        }
    }

    /// <summary>A component whose only job is to emit another component.</summary>
    private sealed class Wrapper : Component
    {
        private readonly Component _inner;

        internal Wrapper(Component inner) => _inner = inner;

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;

            return new VPanel
            {
                Dock = DockStyle.Fill,
                Children = [new VComponent(_inner) { Key = _inner }],
            };
        }

        internal void Bump() => SetState();
    }

    [TestMethod]
    public void ADisposedMountInTheSameBatchRendersNothing()
    {
        // The parent drains first - it was queued first - and its render removes the child, so the
        // child's queued render is skipped. That is why the batch is taken before any render runs and a
        // disposed mount renders nothing.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        parent.Hide(child);
        child.Change("two");

        scene.Frame();

        Assert.AreEqual(0, ChildControls(mount).Count, "the child's controls went with it");
        Assert.AreEqual(1, child.Renders, "a mount disposed by an earlier render in the batch renders nothing");
    }

    [TestMethod]
    public void AChildThatRendersBeforeItIsRemovedStillEndsRemoved()
    {
        // The other order, for the same frame: the child drains first and re-renders, then the parent's
        // render disposes it. The frame ends with the same tree either way, which is what makes the
        // order of the queue invisible to the result.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        child.Change("two");
        parent.Hide(child);

        scene.Frame();

        Assert.AreEqual(0, ChildControls(mount).Count, "the child is gone either way");
        Assert.AreEqual(2, child.Renders, "it rendered, and then its parent removed it");

        scene.Frame();

        Assert.AreEqual(2, child.Renders, "and a later frame renders nothing for it");
    }

    [TestMethod]
    public void WorkQueuedDuringAFrameDrainsInTheSameFrame()
    {
        // Passing the queue again after each pass is what lets a render that hands another component a
        // new model show up in the same frame, instead of one frame per component boundary.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var first = new Trigger();
        var second = new Trigger();
        var leaf = new Child("before");
        var holder = new Holder(first, second, leaf);
        using var mount = VirtualDomRuntime.Mount(host, holder);

        first.OnRender = () => second.SetState();
        second.OnRender = () => leaf.Change("after");
        first.SetState();

        scene.Frame();

        Assert.AreEqual(2, first.Renders, "the queued trigger rendered");
        Assert.AreEqual(2, second.Renders, "the mount it queued rendered in the same frame");
        Assert.AreEqual(2, leaf.Renders, "and so did the one that was queued in turn");
        Assert.AreEqual("after", Texts(mount)[2], "the frame shows the work from every pass");
    }

    [TestMethod]
    public void AMountQueuedAgainAfterItRenderedWaitsForTheNextFrame()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var first = new Child("before");
        var trigger = new Trigger();
        var late = new Child("late");
        var holder = new Holder(first, trigger, late);
        using var mount = VirtualDomRuntime.Mount(host, holder);

        trigger.OnRender = () =>
        {
            first.Change("again");
            late.Change("late again");
        };

        first.Change("first");
        trigger.SetState();

        scene.Frame();

        Assert.AreEqual(2, first.Renders, "a mount queued after its turn rendered only once this frame");
        Assert.AreEqual(2, trigger.Renders);
        Assert.AreEqual(2, late.Renders, "work queued for a mount that had not rendered yet still ran");
        Assert.AreEqual("first", Texts(mount)[0], "the skipped mount has to wait for its new state");
        Assert.AreEqual("late again", Texts(mount)[2]);

        scene.Frame();

        Assert.AreEqual(3, first.Renders, "and the skipped mount renders on the next frame");
        Assert.AreEqual("again", Texts(mount)[0]);
    }

    [TestMethod]
    public void AFreshMountRenderedDuringTheFrameIsNotRenderedAgainInIt()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var parent = new FreshMountParent();
        using var mount = VirtualDomRuntime.Mount(host, parent);
        scene.Frame();

        parent.Show();
        scene.Frame();

        Assert.AreEqual(1, parent.First!.Renders, "the fresh mount rendered once when it was mounted, and waited on its second request");
        Assert.AreEqual(1, parent.Second!.Renders);

        scene.Frame();

        Assert.AreEqual(2, parent.First.Renders, "and it renders on the next frame");
    }

    [TestMethod]
    public void AMountWhoseControlLeftTheTreeIsANoOp()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("one");
        var parent = new Parent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        var control = ChildControls(mount).Single();
        child.Change("two");
        Stage(mount).Controls.Remove(control);

        scene.Frame();

        Assert.AreEqual(1, child.Renders, "a mount whose controls are no longer in the tree renders nothing");

        scene.Frame();

        Assert.AreEqual(1, child.Renders, "and it stays forgotten");
    }

    [TestMethod]
    public void ATextBoxChangeRendersOnlyTheComponentThatOwnsIt()
    {
        // The demo's row in miniature: a child component whose state is a text box's text. Typing
        // changes the component, which re-renders and echoes the same text back to the box it came
        // from - and an assignment of the text a box already holds is not a change, so the echo does
        // not re-enter the handler and does not move the caret.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var editor = new Editor();
        var holder = new Wrapper(editor);
        using var mount = VirtualDomRuntime.Mount(host, holder);

        var box = ((Panel)mount.Root!).Controls.OfType<Panel>().Single().Controls.OfType<TextBox>().Single();

        box.Text = "typed";

        scene.Frame();

        Assert.AreEqual("typed", editor.Text, "the component took the box's text");
        Assert.AreEqual(2, editor.Renders, "one render for the keystroke, and the echo is not another");
        Assert.AreEqual(1, holder.Renders, "the component that holds it did not render");
        Assert.AreEqual("typed", box.Text);
        Assert.AreSame(box, ((Panel)mount.Root!).Controls.OfType<Panel>().Single().Controls.OfType<TextBox>().Single(), "the box was patched, not rebuilt");
    }

    [TestMethod]
    public void AChildThatReplacesItsOwnRootKeepsItsPlace()
    {
        // A child is free to return a different kind of root node than it did last time, which swaps the
        // control the slot holds. The parent's record has to follow that, or the next parent render
        // would put the old control back into the tree beside the new one.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Swapper();
        var holder = new Wrapper(child);
        using var mount = VirtualDomRuntime.Mount(host, holder);

        child.Swap();

        scene.Frame();

        var root = (Panel)mount.Root!;
        Assert.AreEqual(1, root.Controls.Count, "the child's own swap left nothing behind");
        Assert.IsInstanceOfType<Label>(root.Controls.OfType<Control>().Single());

        holder.Bump();

        scene.Frame();

        root = (Panel)mount.Root!;
        Assert.AreEqual(
            1,
            root.Controls.Count,
            $"a parent render did not re-add the old root: [{string.Join(", ", root.Controls.OfType<Control>().Select(control => control.GetType().Name))}]");
        Assert.IsInstanceOfType<Label>(root.Controls.OfType<Control>().Single(), "and the slot still holds the new one");
    }

    [TestMethod]
    public void AComponentWhoseRenderThrowsDoesNotStrandTheRestOfTheFrame()
    {
        // The batch leaves the queue before it renders, so an exception escaping one render would leave
        // everything behind it marked pending and never queued again. The throwing mount swaps in its
        // error label and reports to the application, and the rest of the frame still renders.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);

        var first = new Child("first");
        var thrower = new ThrowOnce("boom");
        var last = new Child("last");
        var parent = new Holder(first, thrower, last);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        var reported = new List<Exception>();
        using var handler = scene.Application.AddUnhandledExceptionHandler((_, e) =>
        {
            reported.Add(e.Exception);
            e.Handled = true;
        });

        first.Change("one");
        thrower.Change("two");
        last.Change("three");

        scene.Frame();

        Assert.AreEqual(1, reported.Count, "the render that threw was reported to the application");
        StringAssert.Contains(reported[0].Message, "boom");
        Assert.IsInstanceOfType<InvalidOperationException>(reported[0].InnerException, "wrapped as a handled render failure, with the original inside");
        Assert.AreEqual(2, first.Renders, "the component before it rendered");
        Assert.AreEqual(2, last.Renders, "and so did the component after it");

        var controls = ChildControls(mount);
        Assert.AreEqual("one", ((Panel)controls[0]).Controls.OfType<Label>().First().Text);
        Assert.AreEqual("boom", ((Label)controls[1]).Text, "the thrower's slot shows the failure where its tree was");
        Assert.AreEqual(SKColors.Red, ((Label)controls[1]).EffectiveBackColor);
        Assert.AreEqual("three", ((Panel)controls[2]).Controls.OfType<Label>().First().Text, "and the screen shows both healthy neighbours too");
    }

    [TestMethod]
    public void AComponentWhoseRenderThrewIsNotStranded()
    {
        // The throw itself must not leave the mount unable to render again: the flag it was queued for
        // is cleared before the render runs, so the next SetState queues it like any other.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var thrower = new ThrowOnce("boom");
        var parent = new Holder(thrower);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        using var handler = scene.Application.AddUnhandledExceptionHandler((_, e) => e.Handled = true);

        thrower.Change("two");
        scene.Frame();

        Assert.AreEqual(2, thrower.Renders, "the render ran and threw");

        thrower.Change("three");
        scene.Frame();

        Assert.AreEqual(3, thrower.Renders, "and the next frame rendered it again");
        Assert.AreEqual("three", Texts(mount).Single());
    }

    [TestMethod]
    public void UnmountingASubtreeDisposesTheComponentsInsideIt()
    {
        // A component can be nested below ordinary nodes, so the unwinding has to recurse: a plain
        // record's children are where a nested component's mount lives.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var child = new Child("nested");
        var parent = new NestedParent(child);
        using var mount = VirtualDomRuntime.Mount(host, parent);

        parent.Hide();

        scene.Frame();

        Assert.AreEqual(0, ((Panel)mount.Root!).Controls.Count, "the subtree went with it");

        child.Change("after");

        scene.Frame();

        Assert.AreEqual(1, child.Renders, "the nested component was disposed with the subtree");

        // And because it was disposed rather than left mounted, the same instance can be mounted again.
        using var again = VirtualDomRuntime.Mount(host, child);

        Assert.AreEqual(2, child.Renders, "a fresh mount rendered it once more");
    }

    [TestMethod]
    public void AFailedFirstRenderLeavesTheComponentMountable()
    {
        // A failed first render mounts the error label rather than failing the mount, and the component
        // stays attached: it can be re-rendered in place as soon as it stops throwing, and - the mount
        // having succeeded - a second mount of it is still refused.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var thrower = new ThrowOnce("boom", throwOnRender: 1);

        using var mount = VirtualDomRuntime.Mount(host, thrower);

        Assert.AreEqual(1, thrower.Renders, "the first render ran, and threw");
        Assert.AreEqual("boom", ((Label)mount.Root!).Text, "and the mount shows the failure in its place");

        Assert.ThrowsExactly<InvalidOperationException>(() => VirtualDomRuntime.Mount(new Panel(), thrower));

        thrower.SetState();
        scene.Frame();

        Assert.AreEqual(2, thrower.Renders, "attached, so SetState renders it again");
        Assert.AreEqual("boom", ((Panel)mount.Root!).Controls.OfType<Label>().First().Text);
    }

    [TestMethod]
    public void AChildThatIsNotAComponentStillComposes()
    {
        // VComponent wraps IComponent, not Component, so a view model with its own base class composes
        // like any other: its own mount, its own renders, and a parent render that leaves it alone.
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);
        var inner = new PlainChild("inner");
        var parent = new Emits(inner);

        var mount = VirtualDomRuntime.Mount(host, parent);

        Assert.AreEqual(1, inner.Renders, "the child mounted and rendered");
        Assert.AreEqual(1, parent.Renders);
        Assert.AreEqual("inner", Texts(mount).Single());

        inner.Change("changed");
        scene.Frame();

        Assert.AreEqual(2, inner.Renders, "its own Invalidate rendered it");
        Assert.AreEqual(1, parent.Renders, "and the parent was not involved");
        Assert.AreEqual("changed", Texts(mount).Single());

        parent.Rerender();
        scene.Frame();

        Assert.AreEqual(2, parent.Renders, "the parent re-rendered");
        Assert.AreEqual(2, inner.Renders, "and the child did not");

        mount.Dispose();

        inner.Change("after");

        scene.Frame();

        Assert.AreEqual(2, inner.Renders, "disposing the parent's mount detached the child too");
    }

    /// <summary>A parent that holds any components, so a failing one can sit in a list beside good ones.</summary>
    private sealed class Holder : Component
    {
        private readonly Component[] _children;

        internal Holder(params Component[] children) => _children = children;

        public override VNode Render() => new VPanel
        {
            Dock = DockStyle.Fill,
            Children =
            [
                new VPanel
                {
                    Dock = DockStyle.Fill,
                    Children = [.. _children.Select(child => new VComponent(child) { Key = child })],
                },
            ],
        };
    }

    /// <summary>An <see cref="IComponent"/> with no <see cref="Component"/> above it, used as a child.</summary>
    private sealed class PlainChild : IComponent
    {
        private string _text;

        internal PlainChild(string text) => _text = text;

        internal int Renders { get; private set; }

        internal ComponentMount? Mount { get; private set; }

        public VNode Render()
        {
            Renders++;
            return new VPanel { Dock = DockStyle.Top, Children = [new VLabel { Text = _text }] };
        }

        public void Attach(ComponentMount mount) => Mount = mount;

        public void Detach(ComponentMount mount)
        {
            if (ReferenceEquals(Mount, mount))
            {
                Mount = null;
            }
        }

        internal void Change(string text)
        {
            _text = text;
            Mount?.Invalidate();
        }
    }

    /// <summary>A parent that emits one <see cref="IComponent"/> child, whoever implemented it.</summary>
    private sealed class Emits : Component
    {
        private readonly IComponent _child;

        internal Emits(IComponent child) => _child = child;

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;
            return new VPanel
            {
                Dock = DockStyle.Fill,
                Children =
                [
                    new VPanel { Dock = DockStyle.Fill, Children = [new VComponent(_child)] },
                ],
            };
        }

        internal void Rerender() => SetState();
    }

    /// <summary>A component whose render throws on the Nth render, so a failure can be aimed.</summary>
    private sealed class ThrowOnce : Component
    {
        private readonly int _throwOnRender;

        internal ThrowOnce(string text, int throwOnRender = 2)
        {
            Text = text;
            _throwOnRender = throwOnRender;
        }

        internal string Text { get; private set; }

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;

            if (Renders == _throwOnRender)
            {
                throw new InvalidOperationException("boom");
            }

            return new VPanel
            {
                Dock = DockStyle.Top,
                Children = [new VLabel { Text = Text }],
            };
        }

        internal void Change(string text)
        {
            Text = text;
            SetState();
        }
    }

    /// <summary>A component that nests another one below an ordinary node, and can drop the subtree.</summary>
    private sealed class NestedParent : Component
    {
        private readonly Child _child;
        private bool _hidden;

        internal NestedParent(Child child) => _child = child;

        public override VNode Render()
        {
            var children = new List<VNode>();

            if (!_hidden)
            {
                children.Add(new VPanel
                {
                    Dock = DockStyle.Fill,
                    Children = [new VComponent(_child)],
                });
            }

            return new VPanel { Dock = DockStyle.Fill, Children = children };
        }

        internal void Hide()
        {
            _hidden = true;
            SetState();
        }
    }

    /// <summary>The panel the parent docked the children into.</summary>
    private static Panel Stage(ComponentMount mount) =>
        ((Panel)mount.Root!).Controls.OfType<Panel>().Single();

    /// <summary>The controls the child components made, in order.</summary>
    private static List<Control> ChildControls(ComponentMount mount) => [.. Stage(mount).Controls];

    /// <summary>What each child is showing, in order, read back from the controls.</summary>
    private static string[] Texts(ComponentMount mount) =>
        [.. Stage(mount).Controls.Select(control => ((Panel)control).Controls.OfType<Label>().First().Text ?? string.Empty)];

    /// <summary>A parent that creates and mounts two components together when shown, once.</summary>
    private sealed class FreshMountParent : Component
    {
        private bool _show;

        internal Trigger? First { get; private set; }

        internal Trigger? Second { get; private set; }

        public override VNode Render()
        {
            if (!_show)
            {
                return new VPanel { Dock = DockStyle.Fill };
            }

            var first = new Trigger();
            var second = new Trigger();
            second.OnRender = () => first.SetState();
            First = first;
            Second = second;

            return new VPanel
            {
                Dock = DockStyle.Fill,
                Children = [new VComponent(first), new VComponent(second)],
            };
        }

        internal void Show()
        {
            _show = true;
            SetState();
        }
    }

    /// <summary>A component that runs an action each time it renders, so a render can queue another.</summary>
    private sealed class Trigger : Component
    {
        internal Action? OnRender { get; set; }

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;
            OnRender?.Invoke();

            return new VPanel
            {
                Dock = DockStyle.Top,
                Children = [new VLabel { Text = "trigger" }],
            };
        }
    }

    /// <summary>A component whose whole state is the text it shows.</summary>
    private sealed class Child : Component
    {
        private string _text;

        internal Child(string text) => _text = text;

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;

            return new VPanel
            {
                Dock = DockStyle.Top,
                Children = [new VLabel { Text = _text }],
            };
        }

        internal void Change(string text)
        {
            _text = text;
            SetState();
        }
    }

    /// <summary>
    /// A component that puts children on a component node, which is a mistake: the child's own render
    /// is what says what the child contains.
    /// </summary>
    /// <summary>The shape an optional child has: a component node listing only nulls.</summary>
    private sealed class ChildWithOptionalChild : Component
    {
        private readonly Child _child;

        internal ChildWithOptionalChild(Child child) => _child = child;

        public override VNode Render() => new VPanel
        {
            Dock = DockStyle.Fill,
            Children = [new VComponent(_child) { Children = [null] }],
        };
    }

    private sealed class ChildWithChildren : Component
    {
        private readonly Child _child;

        internal ChildWithChildren(Child child) => _child = child;

        public override VNode Render() => new VPanel
        {
            Dock = DockStyle.Fill,
            Children =
            [
                new VComponent(_child) { Children = [new VLabel { Text = "and this as well" }] },
            ],
        };
    }

    /// <summary>
    /// A component that renders other components: its state is which are showing and in what order, and
    /// none of it is the children's state.
    /// </summary>
    private sealed class Parent : Component
    {
        private readonly List<Child> _children;
        private readonly List<Child> _hidden = [];
        private bool _reversed;
        private int _bumps;

        internal Parent(params Child[] children) => _children = [.. children];

        internal int Renders { get; private set; }

        public override VNode Render()
        {
            Renders++;

            var showing = _children.Where(child => !_hidden.Contains(child)).ToList();

            if (_reversed)
            {
                showing.Reverse();
            }

            return new VPanel
            {
                Dock = DockStyle.Fill,
                Children =
                [
                    new VLabel { Dock = DockStyle.Top, Text = $"{_bumps} bumps" },
                    new VPanel
                    {
                        Dock = DockStyle.Fill,
                        Children = [.. showing.Select(child => new VComponent(child) { Key = child })],
                    },
                ],
            };
        }

        /// <summary>Changes state that only the parent shows, to prove the children are untouched.</summary>
        internal void Bump()
        {
            _bumps++;
            SetState();
        }

        internal void Reverse()
        {
            _reversed = !_reversed;
            SetState();
        }

        internal void Hide(Child child)
        {
            _hidden.Add(child);
            SetState();
        }

        internal void Replace(Child previous, Child next)
        {
            _children[_children.IndexOf(previous)] = next;
            SetState();
        }
    }
}
