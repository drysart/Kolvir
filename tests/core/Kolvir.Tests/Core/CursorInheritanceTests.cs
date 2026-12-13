using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// A cursor assigned to a container answers for everything inside it, so a panel that is dragged as a
/// whole says so once instead of each of its children repeating it.
/// </summary>
/// <remarks>
/// The resolution runs on demand rather than being cached like the inherited colours, because what a
/// control shows depends on where the pointer is as well as on the tree. These tests pin the walk and
/// the one thing a cache would have needed: nobody is told when a control that is already under a
/// still pointer changes what it shows.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class CursorInheritanceTests : HeadlessTestBase
{
    /// <summary>
    /// A tree that names no cursor anywhere ends the walk at the arrow: the root acts as an assignment
    /// of <see cref="Cursor.Default"/>, so there is no such thing as an unresolved cursor.
    /// </summary>
    [TestMethod]
    public void TheRootOfATreeThatNamesNoCursorActsAsAnAssignmentOfTheArrow()
    {
        using var root = new Panel();
        using var middle = new Panel();
        using var leaf = new Panel();
        root.Controls.Add(middle);
        middle.Controls.Add(leaf);

        Assert.AreEqual(Kolvir.Cursor.Default, root.EffectiveCursor, "the root has nothing above it to ask");
        Assert.AreEqual(Kolvir.Cursor.Default, middle.EffectiveCursor);
        Assert.AreEqual(Kolvir.Cursor.Default, leaf.EffectiveCursor, "and neither does anything under it");
        Assert.AreEqual(Kolvir.Cursor.Default, leaf.GetCursorAt(new SKPoint(1f, 1f)), "a point asks the same question");
    }

    /// <summary>
    /// The same shape with the root naming something: what the root assigns answers for the whole tree,
    /// which is the other half of acting as the top of the walk.
    /// </summary>
    [TestMethod]
    public void WhatTheRootAssignsAnswersForEverythingUnderIt()
    {
        using var root = new Panel { Cursor = Kolvir.Cursor.SizeAll };
        using var middle = new Panel();
        using var leaf = new Panel();
        root.Controls.Add(middle);
        middle.Controls.Add(leaf);

        Assert.AreEqual(Kolvir.Cursor.SizeAll, leaf.EffectiveCursor);
    }

    /// <summary>
    /// A splitter's resize cursor is about the band, not about the controls either side of it: the
    /// container's own cursor is inherited by both panels, so it cannot be what says "drag here".
    /// </summary>
    [TestMethod]
    public void AChildOfASplitContainerDoesNotInheritTheResizeCursor()
    {
        using var split = new SplitContainer();
        var child = new Panel();
        split.Panel1.Controls.Add(child);

        Assert.AreEqual(Cursor.Default, split.Panel1.EffectiveCursor, "a panel is not the splitter");
        Assert.AreEqual(Cursor.Default, child.EffectiveCursor, "and neither is anything in it");
    }

    /// <summary>The band answers with a resize cursor and the panels over it do not, from one session.</summary>
    [TestMethod]
    public void TheSplitterBandAnswersWithTheResizeCursorAndThePanelsDoNot()
    {
        var split = new SplitContainer();
        using var scene = HeadlessScene.Create(split, 200f, 100f);

        var band = split.SplitterRect;
        Assert.IsTrue(band.Width > 0f, "the splitter has a band to hover");

        scene.Host.ProcessMouseMove(new SKPoint(band.MidX, 50f));
        Assert.AreEqual(Cursor.SizeWE, scene.Host.Cursor, "the band is where a drag begins");

        scene.Host.ProcessMouseMove(new SKPoint(band.Left / 2f, 50f));
        Assert.AreEqual(Cursor.Default, scene.Host.Cursor, "the panel beside it is not");
    }

    /// <summary>A fixed splitter answers with nothing at all, even over its band.</summary>
    [TestMethod]
    public void AFixedSplitterDoesNotAnswerWithAResizeCursor()
    {
        var split = new SplitContainer { IsSplitterFixed = true };
        using var scene = HeadlessScene.Create(split, 200f, 100f);

        var band = split.SplitterRect;
        scene.Host.ProcessMouseMove(new SKPoint(band.MidX, 50f));

        Assert.AreEqual(Cursor.Default, scene.Host.Cursor, "a splitter that cannot be dragged says nothing");
    }

    /// <summary>
    /// While the splitter is being dragged it owns the cursor, wherever the pointer has got to: the
    /// band moves with the drag and is a frame behind, so asking whatever is under the pointer would
    /// flicker between the resize and the arrow.
    /// </summary>
    [TestMethod]
    public void ADraggedSplitterKeepsTheResizeCursorOffItsBand()
    {
        var split = new SplitContainer();
        using var scene = HeadlessScene.Create(split, 200f, 100f);

        var band = split.SplitterRect;
        var grab = new SKPoint(band.MidX, 50f);
        var pulledTo = new SKPoint(band.Left / 2f, 50f);

        scene.Host.ProcessMouseMove(grab);
        Assert.AreEqual(Cursor.SizeWE, scene.Host.Cursor, "over the band, before the press");

        scene.Host.ProcessMouseDown(grab, MouseButtons.Left, Modifiers.None);
        Assert.IsTrue(split.IsDragging, "the press started the drag");

        scene.Host.ProcessMouseMove(pulledTo);
        Assert.AreEqual(Cursor.SizeWE, scene.Host.Cursor, "the drag has left the band, and still owns the pointer");

        scene.Host.ProcessMouseUp(pulledTo, MouseButtons.Left, Modifiers.None);
        Assert.AreEqual(
            Cursor.Default,
            scene.Host.Cursor,
            "the release hands the pointer back without waiting for it to move");
    }

    /// <summary>
    /// The rule is the capture, not the splitter: a press hands the pointer to the control it landed
    /// on, and that control answers until the button comes up.
    /// </summary>
    [TestMethod]
    public void APressedControlAnswersForThePointerUntilItIsReleased()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        var pressing = new Panel { Padding = Thickness.Empty, Bounds = new SKRect(0f, 0f, 80f, 40f) };
        var hand = new Panel { Padding = Thickness.Empty, Cursor = Kolvir.Cursor.Hand, Bounds = new SKRect(100f, 0f, 180f, 40f) };
        panel.Controls.Add(pressing);
        panel.Controls.Add(hand);

        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        var press = new SKPoint(10f, 10f);
        var over = new SKPoint(140f, 10f);

        scene.Host.ProcessMouseMove(over);
        Assert.AreEqual(Kolvir.Cursor.Hand, scene.Host.Cursor, "the hand is under the pointer");

        scene.Host.ProcessMouseMove(press);
        Assert.AreEqual(Kolvir.Cursor.Default, scene.Host.Cursor, "and out of it again");

        scene.Host.ProcessMouseDown(press, MouseButtons.Left, Modifiers.None);
        scene.Host.ProcessMouseMove(over);
        Assert.AreEqual(
            Kolvir.Cursor.Default,
            scene.Host.Cursor,
            "the pressed control owns the pointer, so the hand under it does not answer");

        scene.Host.ProcessMouseUp(over, MouseButtons.Left, Modifiers.None);
        Assert.AreEqual(Kolvir.Cursor.Hand, scene.Host.Cursor, "and gives it back on release");
    }

    /// <summary>A control that assigned nothing takes the nearest assignment above it.</summary>
    [TestMethod]
    public void AControlWithNoCursorOfItsOwnTakesTheNearestAncestors()    {
        using var outer = new Panel { Cursor = Kolvir.Cursor.Hand };
        using var middle = new Panel();
        using var inner = new Panel();
        outer.Controls.Add(middle);
        middle.Controls.Add(inner);

        Assert.AreEqual(Kolvir.Cursor.Hand, inner.EffectiveCursor, "nothing was assigned between the two");
    }

    /// <summary>Two assignments on one chain: the nearer one is the answer.</summary>
    [TestMethod]
    public void TheNearestAssignmentWins()
    {
        using var outer = new Panel { Cursor = Kolvir.Cursor.Hand };
        using var crossing = new Panel { Cursor = Kolvir.Cursor.Cross };
        using var plain = new Panel();
        outer.Controls.Add(crossing);
        outer.Controls.Add(plain);
        crossing.Controls.Add(new Panel());

        Assert.AreEqual(Kolvir.Cursor.Cross, crossing.Controls[0].EffectiveCursor, "the nearer assignment answers");
        Assert.AreEqual(Kolvir.Cursor.Hand, plain.EffectiveCursor, "and an unrelated child still takes the far one");
    }

    /// <summary>
    /// The arrow assigned where the pointer is says the arrow rather than handing the question upwards:
    /// a child opts out of an ancestor's hand pointer.
    /// </summary>
    [TestMethod]
    public void AssigningTheDefaultCursorStopsTheInheritance()
    {
        using var outer = new Panel { Cursor = Kolvir.Cursor.Hand };
        using var child = new Panel { Cursor = Kolvir.Cursor.Default };
        using var grandchild = new Panel();
        outer.Controls.Add(child);
        child.Controls.Add(grandchild);

        Assert.AreEqual(Kolvir.Cursor.Default, child.EffectiveCursor, "an assignment of the arrow is an assignment");
        Assert.AreEqual(Kolvir.Cursor.Default, grandchild.EffectiveCursor, "and the walk stops there");
    }

    /// <summary>What a point asks for is the resolved cursor, not the one this control assigned.</summary>
    [TestMethod]
    public void GetCursorAtAnswersWithTheInheritedCursor()
    {
        using var outer = new Panel { Cursor = Kolvir.Cursor.Cross };
        using var child = new Panel();
        outer.Controls.Add(child);

        Assert.AreEqual(Kolvir.Cursor.Cross, child.GetCursorAt(new SKPoint(1f, 1f)));
    }

    /// <summary>
    /// A control that changes what it shows under a pointer that is not moving tells the host, or the
    /// platform keeps showing the old pointer until the mouse happens to move.
    /// </summary>
    [TestMethod]
    public void AssigningACursorUnderAStillPointerUpdatesTheHost()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        var child = new Panel { Padding = Thickness.Empty, Bounds = new SKRect(0f, 0f, 80f, 40f) };
        panel.Controls.Add(child);

        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        var over = new SKPoint(10f, 10f);
        scene.Host.ProcessMouseMove(over);
        Assert.AreEqual(Kolvir.Cursor.Default, scene.Host.Cursor, "the pointer starts on the ordinary arrow");

        child.Cursor = Kolvir.Cursor.Hand;
        Assert.AreEqual(Kolvir.Cursor.Hand, scene.Host.Cursor, "the pointer did not move, so the control had to say so");

        panel.Cursor = Kolvir.Cursor.Cross;
        Assert.AreEqual(
            Kolvir.Cursor.Hand,
            scene.Host.Cursor,
            "the nearer assignment still answers, even though an ancestor changed");

        child.Cursor = PropertyValue.Inherited;
        Assert.AreEqual(Kolvir.Cursor.Cross, scene.Host.Cursor, "clearing it hands the question back up");
    }

    /// <summary>
    /// An assignment nowhere near the pointer changes nothing: the host asks again from the control
    /// that is under the pointer, and that control's answer did not change.
    /// </summary>
    [TestMethod]
    public void AssigningACursorElsewhereLeavesThePointerAlone()
    {
        var panel = new Panel { Padding = Thickness.Empty };
        var child = new Panel { Padding = Thickness.Empty, Bounds = new SKRect(0f, 0f, 40f, 20f) };
        panel.Controls.Add(child);

        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        scene.Host.ProcessMouseMove(new SKPoint(150f, 60f));

        child.Cursor = Kolvir.Cursor.Hand;

        Assert.AreEqual(Kolvir.Cursor.Default, scene.Host.Cursor, "the pointer is over neither the child nor its parent's hand");
    }
}
