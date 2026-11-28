using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The two repaint rules a backdrop filter needs: the local one, which a frosted control applies to
/// damage it receives, and the global one, which only the host can apply.
/// </summary>
/// <remarks>
/// <para>
/// Both are assertions about the damaged region rather than about pixels, because that is the decision
/// the library makes and it is the part that can be wrong in a way a screenshot would not show - a
/// frost that samples stale pixels inside itself leaves a seam, and one that is never invalidated when
/// its neighbours change simply stops keeping up.
/// </para>
/// <para>
/// The global rule runs at frame start, so a test that wants to see it paints a frame and reads
/// <see cref="UiHost.LastFrameArea"/>; a test that wants the local rule alone reads
/// <see cref="UiHost.PendingUpdateBounds"/> before any frame has run.
/// </para>
/// </remarks>
[TestClass]
public sealed class BackdropFilterDamageTests : HeadlessTestBase
{
    private const float Sigma = 4f;

    /// <summary>The radius above realizes a reach of 12, which every case below is laid out around.</summary>
    private const int Reach = 12;

    [TestMethod]
    public void AFrostedControlRepaintsItsWholeBoundsForDamageInsideIt()
    {
        var (root, card) = Card(new BackdropBlur(Sigma));
        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        card.Invalidate(new SKRect(10f, 10f, 20f, 20f), invalidateChildren: false);

        Assert.AreEqual(
            new SKRectI(40, 30, 140, 110),
            scene.Host.PendingUpdateBounds,
            "a frost samples pixels the damaged area does not cover, so it cannot be repainted in pieces");
    }

    [TestMethod]
    public void ABlurOfZeroKeepsTheSmallRepaint()
    {
        var (root, card) = Card(new BackdropBlur(0f));
        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        card.Invalidate(new SKRect(10f, 10f, 20f, 20f), invalidateChildren: false);

        Assert.AreEqual(
            new SKRectI(50, 40, 60, 50),
            scene.Host.PendingUpdateBounds,
            "a blur of nothing realizes nothing, so the control repaints like any other");
    }

    [TestMethod]
    public void DamageWithinReachOfAFrostedControlRepaintsItWhole()
    {
        var (root, card, neighbour) = Neighbours(gap: 5f);
        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        neighbour.Invalidate(new SKRect(5f, 5f, 15f, 15f), invalidateChildren: false);
        scene.Paint();

        Assert.IsTrue(
            Covers(scene.Host.LastFrameArea, new SKRectI(100, 40, 260, 140)),
            $"damage outside the control but inside its reach changes its pixels, so the whole of it is repainted: {scene.Host.LastFrameArea}");
    }

    [TestMethod]
    public void DamageBeyondReachLeavesAFrostedControlAlone()
    {
        var (root, card, neighbour) = Neighbours(gap: 30f);
        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        neighbour.Invalidate(new SKRect(5f, 5f, 15f, 15f), invalidateChildren: false);
        scene.Paint();

        Assert.IsFalse(
            Covers(scene.Host.LastFrameArea, new SKRectI(100, 40, 260, 140)),
            "damage outside the reach cannot change a pixel of the control, so it is not repainted");
    }

    [TestMethod]
    public void TheRuleClosesOverChainedFrostedControls()
    {
        // Two cards a reach and a half apart: the damage reaches the second but not the first, and
        // the second is what reaches the first. They are added far one first, so a single scan -
        // which tests the far card before anything has grown - cannot cover both.
        var root = Stage();
        var far = Frosted(new SKRect(130f, 20f, 230f, 100f), Sigma);
        var near = Frosted(new SKRect(20f, 20f, 120f, 100f), Sigma);

        root.Controls.Add(far);
        root.Controls.Add(near);

        using var scene = HeadlessScene.Create(root, 300f, 200f);
        using var damage = new SKRegion(new SKRectI(5, 40, 15, 60));

        var scans = scene.Host.ExpandBackdropDamage(damage);

        Assert.IsTrue(damage.Contains(new SKRectI(20, 20, 120, 100)), "the damage reaches the near card");
        Assert.IsTrue(
            damage.Contains(new SKRectI(130, 20, 230, 100)),
            "the repainted near card is damage for the far one, which no single scan sees");
        Assert.AreEqual(
            3,
            scans,
            "one scan adds the near card, the next adds the far one, and the third confirms it is closed");
    }

    [TestMethod]
    public void AnOverlayWithAFrostIsRepaintedWithTheTreeUnderIt()
    {
        var root = Stage();
        var neighbour = new Panel
        {
            Bounds = new SKRect(75f, 60f, 95f, 100f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Black,
        };

        root.Controls.Add(neighbour);

        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;

        var overlay = Frosted(new SKRect(100f, 40f, 260f, 140f), Sigma);
        scene.Host.AddOverlay(overlay);
        scene.Paint();

        neighbour.Invalidate(new SKRect(5f, 5f, 15f, 15f), invalidateChildren: false);
        scene.Paint();

        Assert.IsTrue(
            Covers(scene.Host.LastFrameArea, new SKRectI(100, 40, 260, 140)),
            $"an overlay paints into the same surface, so it is within reach of damage in the tree: {scene.Host.LastFrameArea}");
    }

    [TestMethod]
    public void ATreeWithNoFrostIsLeftAlone()
    {
        var root = Stage();
        var neighbour = new Panel
        {
            Bounds = new SKRect(60f, 60f, 80f, 100f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Black,
        };

        root.Controls.Add(neighbour);

        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        using var damage = new SKRegion(new SKRectI(65, 65, 75, 75));

        Assert.AreEqual(0, scene.Host.ExpandBackdropDamage(damage), "there is no frost, so there is nothing to close");
        Assert.AreEqual(new SKRectI(65, 65, 75, 75), damage.Bounds, "and the region is exactly what was damaged");

        neighbour.Invalidate(new SKRect(5f, 5f, 15f, 15f), invalidateChildren: false);
        scene.Paint();

        Assert.AreEqual(new SKRectI(65, 65, 75, 75), scene.Host.LastFrameArea, "the frame covers the damage and no more");
    }

    [TestMethod]
    public void ATreeThatNeverHadAFrostIsNeverWalkedForOne()
    {
        var root = Stage();

        var neighbour = new Panel
        {
            Bounds = new SKRect(60f, 60f, 80f, 100f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Black,
        };

        root.Controls.Add(neighbour);

        using var scene = HeadlessScene.Create(root, 300f, 200f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        // Ordinary application activity: a subtree arrives, a control is hidden and shown, one is
        // removed. Every one of those marks the frosted list stale, so without the "a frost has ever
        // been seen" gate the next partial frame would walk the whole tree looking for one.
        var entering = new Panel
        {
            Bounds = new SKRect(120f, 60f, 140f, 100f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Black,
        };

        root.Controls.Add(entering);
        entering.Visible = false;
        entering.Visible = true;
        root.Controls.Remove(entering);

        scene.Paint();

        neighbour.Invalidate(new SKRect(5f, 5f, 15f, 15f), invalidateChildren: false);
        scene.Paint();

        Assert.AreEqual(
            0,
            scene.Host.BackdropCollections,
            "an application that never assigns a backdrop filter never walks its tree looking for one");

        Assert.AreEqual(new SKRectI(65, 65, 75, 75), scene.Host.LastFrameArea, "and the frame is still exactly the damage");
    }

    /// <summary>A filled stage with nothing on it.</summary>
    private static Panel Stage() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        Border = Border.None,
        BackColor = SKColors.White,
    };

    /// <summary>A frosted card.</summary>
    private static Panel Frosted(SKRect bounds, float sigma) => new()
    {
        Bounds = bounds,
        Padding = Thickness.Empty,
        Border = Border.None,
        BackColor = new SKColor(0x40, 0x60, 0x80),
        BackdropFilter = new BackdropBlur(sigma),
    };

    /// <summary>A stage with one card on it, at a fixed place the assertions are written against.</summary>
    private static (Panel Root, Panel Card) Card(BackdropFilter filter)
    {
        var root = Stage();

        var card = new Panel
        {
            Bounds = new SKRect(40f, 30f, 140f, 110f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Gray,
            BackdropFilter = filter,
        };

        root.Controls.Add(card);
        return (root, card);
    }

    /// <summary>
    /// A frosted card at a fixed place and a plain neighbour a given distance to its left, so the
    /// same damage is inside the card's reach in one case and outside it in the other.
    /// </summary>
    private static (Panel Root, Panel Card, Panel Neighbour) Neighbours(float gap)
    {
        var root = Stage();
        var card = Frosted(new SKRect(100f, 40f, 260f, 140f), Sigma);

        var neighbour = new Panel
        {
            Bounds = new SKRect(100f - gap - 20f, 60f, 100f - gap, 100f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = SKColors.Black,
        };

        root.Controls.Add(card);
        root.Controls.Add(neighbour);
        return (root, card, neighbour);
    }

    /// <summary>Answers whether every pixel of <paramref name="inner"/> is inside <paramref name="outer"/>.</summary>
    private static bool Covers(SKRectI outer, SKRectI inner) =>
        outer.Left <= inner.Left
        && outer.Top <= inner.Top
        && outer.Right >= inner.Right
        && outer.Bottom >= inner.Bottom;
}
