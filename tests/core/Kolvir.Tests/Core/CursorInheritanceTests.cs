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
    /// <summary>A control that assigned nothing takes the nearest assignment above it.</summary>
    [TestMethod]
    public void AControlWithNoCursorOfItsOwnTakesTheNearestAncestors()
    {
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
