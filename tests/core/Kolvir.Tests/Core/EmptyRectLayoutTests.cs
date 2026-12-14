using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A control with no width or no height arranges nothing: it is clipped to a rectangle that can show
/// neither it nor its children, so a pass there would place everything at zero and damage areas that
/// are not on screen. The pass that the first real rectangle asks for is the one that matters.
/// </summary>
/// <remarks>
/// This is the shape of a subtree built before it is attached - what the virtual DOM does for every
/// mount - and skipping the empty passes is what keeps building a few thousand rows from costing a
/// pass per container over children that are about to be arranged for real.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class EmptyRectLayoutTests
{
    [TestMethod]
    public void AContainerWithNoRoomDoesNotLayOut()
    {
        using var container = new CountingPanel { Padding = Thickness.Empty };
        using var child = new Panel { Padding = Thickness.Empty };

        container.Controls.Add(child);

        Assert.AreEqual(0, container.Passes, "no rectangle, no pass");
        Assert.AreEqual(SKRect.Empty, child.Bounds, "nothing was arranged into an empty rectangle");
    }

    [TestMethod]
    public void TheFirstRectangleIsThePassThatLaysItOut()
    {
        using var container = new CountingPanel { Padding = Thickness.Empty };
        using var child = new Panel { Padding = Thickness.Empty, Dock = DockStyle.Fill };

        container.Controls.Add(child);
        Assert.AreEqual(0, container.Passes);

        container.Bounds = new SKRect(0f, 0f, 120f, 80f);

        Assert.AreEqual(1, container.Passes, "the rectangle that arrived is arranged once");
        Assert.AreEqual(new SKRect(0f, 0f, 120f, 80f), child.Bounds);
    }

    [TestMethod]
    public void ZeroHeightIsAsEmptyAsZeroWidth()
    {
        using var container = new CountingPanel
        {
            Padding = Thickness.Empty,
            Bounds = new SKRect(0f, 0f, 120f, 0f),
        };
        using var child = new Panel { Padding = Thickness.Empty, Dock = DockStyle.Fill };

        container.Controls.Add(child);

        Assert.AreEqual(0, container.Passes, "a rectangle with no height shows nothing either");
    }

    [TestMethod]
    public void AChildArrangedByItsParentLaysOutOnce()
    {
        using var parent = new Panel
        {
            Padding = Thickness.Empty,
            Bounds = new SKRect(0f, 0f, 200f, 120f),
        };
        using var child = new CountingPanel { Padding = Thickness.Empty, Dock = DockStyle.Fill };

        parent.Controls.Add(child);

        Assert.AreEqual(
            1,
            child.Passes,
            "one pass, from the rectangle the parent gave it; not one at zero and another afterwards");
        Assert.AreEqual(new SKRect(0f, 0f, 200f, 120f), child.Bounds);
    }

    [TestMethod]
    public void HiddenWorkIsStillDeferredRatherThanLost()
    {
        using var container = new CountingPanel { Padding = Thickness.Empty };
        using var child = new Panel { Padding = Thickness.Empty, Dock = DockStyle.Fill };

        container.Controls.Add(child);

        // A rectangle with no area does not count as room, and a pass asked for while the control is
        // suspended is kept for the resume that follows.
        container.SuspendLayout();
        container.Controls.Add(new Panel { Padding = Thickness.Empty, Dock = DockStyle.Top, Height = 10f });
        container.ResumeLayout();

        Assert.AreEqual(0, container.Passes);

        container.Bounds = new SKRect(0f, 0f, 100f, 50f);

        Assert.AreEqual(1, container.Passes);
        Assert.AreEqual(new SKRect(0f, 10f, 100f, 50f), child.Bounds, "both children were arranged");
    }

    /// <summary>A panel that counts the layout passes it runs.</summary>
    private sealed class CountingPanel : Panel
    {
        internal int Passes { get; private set; }

        protected override void OnLayout()
        {
            Passes++;
            base.OnLayout();
        }
    }
}
