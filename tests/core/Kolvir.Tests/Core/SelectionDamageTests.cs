using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A selection change damages the controls it touched and nothing else: a click into a text box
/// repaints the two fields, not the window, and a host-level selection repaints what it covered
/// before as well as what it covers after.
/// </summary>
/// <remarks>
/// <para>
/// The assertions are made the way a retained backend sees the frame, the same way
/// <see cref="LayoutDamageTests"/> makes them: one surface is kept alive between paints, the first
/// paint is full, and each later paint covers only what the host reports. Sampling the surface
/// afterwards is what separates "the damage was right" from "the damage wrote the pixels it had
/// to" - a highlight left behind is the thing a user sees.
/// </para>
/// <para>
/// The text-box case is the reported shape: a press focuses the field, the field activates its
/// caret, and the caret claims the host selection - which used to repaint the whole window for an
/// owner change that has nothing on screen outside the two fields.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Pixels")]
public sealed class SelectionDamageTests : HeadlessTestBase
{
    private const float WindowWidth = 240f;
    private const float WindowHeight = 160f;

    private static readonly SKColor PageColor = new(0xFF101820);
    private static readonly SKColor ChildColor = new(0xFFE8E0D0);
    private static readonly SKColor OtherColor = new(0xFF2E7D32);
    private static readonly SKColor ThirdColor = new(0xFF1565C0);

    /// <summary>The two fields the click moves between, small enough for the damage to be telling.</summary>
    private static readonly SKRect FirstBounds = new(10f, 10f, 110f, 34f);
    private static readonly SKRect SecondBounds = new(10f, 60f, 110f, 84f);

    private static SKRectI SurfaceBounds => new(0, 0, (int)WindowWidth, (int)WindowHeight);

    /// <summary>The region the two controls a click touches occupy.</summary>
    private static SKRectI TwoFieldsBounds => new(
        (int)FirstBounds.Left,
        (int)FirstBounds.Top,
        (int)FirstBounds.Right,
        (int)SecondBounds.Bottom);

    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// A click into a text box damages that box and the box that had the caret before it - not the
    /// window.
    /// </summary>
    /// <remarks>
    /// The click is driven the way the control does it: the press focuses the second field
    /// (<see cref="TextBox"/> activates its caret from <c>OnGotFocus</c>), and the caret then claims
    /// the host's selection from the first field.
    /// </remarks>
    [TestMethod]
    public void AClickIntoATextBoxDamagesTheBoxAndThePreviousOwner()
    {
        using var font = TestFont.Pin();

        var (scene, first, second) = BuildTwoFields();
        using (scene)
        {
            scene.Host.PartialUpdates = true;

            using var surface = NewSurface(scene);
            Paint(scene, surface);

            first.Focus();
            first.Select(0, 3);
            Assert.AreSame(first, scene.Host.SelectionOwner, "the first field has to own the selection for this case to mean anything");

            Paint(scene, surface);

            var firstRect = RectOf(first);
            var secondRect = RectOf(second);

            second.Focus();
            second.Select(0, 0);

            Assert.AreSame(second, scene.Host.SelectionOwner, "the click claims the selection for the field it lands in");

            SKRectI damage = scene.Host.PendingUpdateBounds;

            AssertCovers(damage, firstRect, "the field that had the caret");
            AssertCovers(damage, secondRect, "the field the click landed in");

            Assert.AreNotEqual(SurfaceBounds, damage, "a selection owner change must not damage the window");

            int damagedArea = damage.Width * damage.Height;
            int surfaceArea = SurfaceBounds.Width * SurfaceBounds.Height;

            Assert.IsTrue(
                damagedArea < surfaceArea / 2,
                $"the damage should be far smaller than the surface; it was {damage}, " +
                $"{damagedArea} of {surfaceArea} square pixels");

            TestContext.WriteLine(
                $"the click damaged {damage} ({damagedArea} px of {surfaceArea}); " +
                $"the two fields occupy {TwoFieldsBounds}, the surface is {SurfaceBounds}");

            Paint(scene, surface);

            AssertCovers(scene.Host.LastFrameArea, damage, "the presented frame");
            Assert.AreNotEqual(SurfaceBounds, scene.Host.LastFrameArea, "and it is not the whole window");
        }
    }

    /// <summary>With the debug paint on, the flash a click makes is the two fields, not the window.</summary>
    [TestMethod]
    public void TheDebugPaintFlashesOnlyTheControlsAClickTouched()
    {
        using var font = TestFont.Pin();

        var (scene, first, second) = BuildTwoFields();
        using (scene)
        {
            scene.Host.PartialUpdates = true;

            using var surface = NewSurface(scene);
            Paint(scene, surface);

            first.Focus();
            first.Select(0, 3);
            Paint(scene, surface);

            scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

            second.Focus();
            second.Select(0, 0);
            Paint(scene, surface);

            var secondRect = RectOf(second);

            SKRectI area = scene.Host.LastFrameArea;

            Assert.AreNotEqual(SurfaceBounds, area, "a click must not flash the whole surface");

            Assert.AreEqual(
                SKColors.Red,
                PixelAt(surface, CentreX(secondRect), CentreY(secondRect)),
                "the field the click landed in is held red");

            Assert.AreNotEqual(
                SKColors.Red,
                PixelAt(surface, (int)WindowWidth - 1, (int)WindowHeight - 1),
                "a corner the click never touched is content, not a full-surface flash");
        }
    }

    /// <summary>
    /// The common click - an owner change with no host-level selection anywhere - asks for no
    /// damage of its own.
    /// </summary>
    /// <remarks>
    /// <c>ClaimSelection</c> used to answer <c>null -&gt; first box</c> with a whole-surface
    /// repaint, which is the state every press on a fresh field is in. What the user sees is the
    /// field's own repaint from its caret, so the claim itself is allowed to cost nothing.
    /// </remarks>
    [TestMethod]
    public void ClaimingWithNoHostSelectionDamagesNothing()
    {
        using var font = TestFont.Pin();

        var (scene, _, second) = BuildTwoFields();
        using (scene)
        {
            scene.Host.PartialUpdates = true;

            using var surface = NewSurface(scene);
            Paint(scene, surface);

            Assert.IsTrue(scene.Host.Selection.IsEmpty, "nothing should be selected to begin with");
            Assert.IsNull(scene.Host.SelectionOwner, "and no control should own a selection");

            second.ClaimSelection();

            Assert.AreEqual(SKRectI.Empty, scene.Host.PendingUpdateBounds, "the claim of an empty selection asks for nothing");
            Assert.IsFalse(scene.Host.IsUpdatePending, "and leaves no frame outstanding");

            // The press itself, which is what the user made happen: the field repaints, and only
            // the field.
            second.Focus();

            var secondRect = RectOf(second);

            AssertCovers(scene.Host.PendingUpdateBounds, secondRect, "the field the press landed in");
            Assert.AreEqual(secondRect, scene.Host.PendingUpdateBounds, "and nothing but the field");
        }
    }

    /// <summary>
    /// Clearing a host-level selection that spans two controls damages both of them, and not a
    /// third control that sits elsewhere in the tree.
    /// </summary>
    [TestMethod]
    public void AHostSelectionOverTwoControlsDamagesBothAndNotTheThird()
    {
        var root = NewPage();

        // The third control is first in the visual order, so a selection that starts at the middle
        // control and ends at the last one cannot reach it.
        var third = Swatch(ThirdColor, new SKRect(10f, 10f, 70f, 50f));
        var first = Swatch(ChildColor, new SKRect(10f, 60f, 70f, 100f));
        var second = Swatch(OtherColor, new SKRect(10f, 110f, 70f, 150f));

        root.Controls.Add(third);
        root.Controls.Add(first);
        root.Controls.Add(second);

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var host = scene.Host;
        host.Selection.Begin(new SelectionPosition(first, 0.5f));
        host.Selection.SetFocus(new SelectionPosition(second, 0.5f));

        Assert.AreEqual(2, host.Selection.Ranges.Count, "the selection should span exactly the two controls");
        Assert.IsTrue(host.Selection.Contains(first), "the control the drag started in");
        Assert.IsTrue(host.Selection.Contains(second), "and the one it ended in");
        Assert.IsFalse(host.Selection.Contains(third), "the control before them is not part of it");

        Paint(scene, surface);

        var thirdRect = RectOf(third);

        host.Selection.Clear();

        SKRectI damage = scene.Host.PendingUpdateBounds;

        AssertCovers(damage, RectOf(first), "the first control the selection covered");
        AssertCovers(damage, RectOf(second), "the second control the selection covered");
        Assert.IsFalse(Covers(damage, thirdRect), $"the control it never touched must not be damaged; the damage was {damage}");
        Assert.AreNotEqual(SurfaceBounds, damage, "clearing a selection is not a window repaint");

        Paint(scene, surface);

        Assert.AreEqual(
            ThirdColor,
            PixelAt(surface, CentreX(thirdRect), CentreY(thirdRect)),
            "the untouched control is still its own colour");
    }

    /// <summary>
    /// A selection that shrinks repaints the area it left, so no highlight is left behind on a
    /// retained surface.
    /// </summary>
    /// <remarks>
    /// This is the old-union-new rule: the highlight under the control that dropped out was
    /// correct when it was painted and is stale the moment the range is gone, and nothing else
    /// repaints that control because nothing else changed in it.
    /// </remarks>
    [TestMethod]
    public void AShrinkingSelectionRepaintsTheAreaItLeftBehind()
    {
        var root = NewPage();

        var first = Swatch(ChildColor, new SKRect(10f, 10f, 110f, 70f));
        var second = Swatch(OtherColor, new SKRect(10f, 90f, 110f, 150f));

        root.Controls.Add(first);
        root.Controls.Add(second);

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var firstRect = RectOf(first);
        var secondRect = RectOf(second);
        SKColor plainFirst = PixelAt(surface, CentreX(firstRect), CentreY(firstRect));
        SKColor plainSecond = PixelAt(surface, CentreX(secondRect), CentreY(secondRect));

        Assert.AreEqual(ChildColor, plainFirst, "the first control starts out in its own colour");
        Assert.AreEqual(OtherColor, plainSecond, "and so does the second");

        var host = scene.Host;
        host.Selection.Begin(new SelectionPosition(first, 0.5f));
        host.Selection.SetFocus(new SelectionPosition(second, 0.5f));

        Paint(scene, surface);

        Assert.AreNotEqual(
            plainSecond,
            PixelAt(surface, CentreX(secondRect), CentreY(secondRect)),
            "the control the selection covers is drawn selected");

        // Back to the first control alone: the second drops out of the selection.
        host.Selection.SetFocus(new SelectionPosition(first, 0.5f));

        Assert.IsTrue(host.Selection.Contains(first), "the selection is still on the first control");
        Assert.IsFalse(host.Selection.Contains(second), "and the second has dropped out of it");

        SKRectI damage = scene.Host.PendingUpdateBounds;

        AssertCovers(damage, secondRect, "the area the selection left");
        Assert.AreNotEqual(SurfaceBounds, damage, "the shrink was local");

        Paint(scene, surface);

        Assert.AreEqual(
            plainSecond,
            PixelAt(surface, CentreX(secondRect), CentreY(secondRect)),
            "the highlight has to be painted over, not left behind");

        Assert.AreNotEqual(
            plainFirst,
            PixelAt(surface, CentreX(firstRect), CentreY(firstRect)),
            "and the control that is still selected keeps its highlight");
    }

    /// <summary>
    /// A control that is detached before the change lands cannot take the repaint, so the change
    /// falls back to the whole surface and its pixels are repainted anyway.
    /// </summary>
    /// <remarks>
    /// Disposing a container detaches its children without repainting the area they occupied, so
    /// the retained surface is left holding the highlight of a control that is no longer in any
    /// tree. A local repaint would go nowhere and leave it there; the fallback covers it. Together
    /// with <see cref="AShrinkingSelectionRepaintsTheAreaItLeftBehind"/> this pins both branches:
    /// a change it can reach is local, and a change it cannot is the whole surface.
    /// </remarks>
    [TestMethod]
    public void ATouchedControlThatWasDetachedStillHasItsPixelsRepainted()
    {
        var root = NewPage();

        var container = new Panel
        {
            Bounds = new SKRect(10f, 10f, 110f, 70f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        };

        var first = Swatch(OtherColor, new SKRect(0f, 0f, 90f, 50f));
        container.Controls.Add(first);

        var second = Swatch(OtherColor, new SKRect(10f, 90f, 110f, 150f));

        root.Controls.Add(container);
        root.Controls.Add(second);

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var firstRect = RectOf(first);
        int firstX = CentreX(firstRect);
        int firstY = CentreY(firstRect);

        SKColor plainFirst = PixelAt(surface, firstX, firstY);
        Assert.AreEqual(OtherColor, plainFirst, "the control inside the container starts out in its own colour");

        var host = scene.Host;
        host.Selection.Begin(new SelectionPosition(first, 0.5f));
        host.Selection.SetFocus(new SelectionPosition(second, 0.5f));

        Paint(scene, surface);

        Assert.AreNotEqual(
            plainFirst,
            PixelAt(surface, firstX, firstY),
            "the control inside the container is drawn selected");

        // The container goes away and takes its child with it, leaving the child's highlight on the
        // surface: nothing repainted the area it occupied.
        container.Dispose();

        Assert.IsNull(first.Host, "the disposed container has detached its child");

        host.Selection.Clear();

        Paint(scene, surface);

        Assert.AreEqual(
            ChildColor,
            PixelAt(surface, firstX, firstY),
            "the area the detached control covered is repainted as the surface behind it");

        Assert.AreEqual(
            OtherColor,
            PixelAt(surface, CentreX(RectOf(second)), CentreY(RectOf(second))),
            "and the control that is still there loses its highlight");

        AssertCovers(
            scene.Host.LastFrameArea,
            SurfaceBounds,
            "a change it cannot damage locally repaints the whole surface");
    }

    /// <summary>A page-coloured root with two small text fields on it.</summary>
    private static (HeadlessScene Scene, TextBox First, TextBox Second) BuildTwoFields()
    {
        var root = NewPage();

        var first = new TextBox { Text = "first field", Bounds = FirstBounds };
        var second = new TextBox { Text = "second field", Bounds = SecondBounds };

        root.Controls.Add(first);
        root.Controls.Add(second);

        return (HeadlessScene.Create(root, WindowWidth, WindowHeight), first, second);
    }

    private static Panel NewPage() => new()
    {
        Dock = DockStyle.Fill,
        Padding = Thickness.Empty,
        Border = Border.None,
        BackColor = PageColor,
    };

    /// <summary>A control that takes part in the host selection as a whole, so its highlight is its rectangle.</summary>
    private static Panel Swatch(SKColor color, SKRect bounds) => new()
    {
        Bounds = bounds,
        Padding = Thickness.Empty,
        Border = Border.None,
        BackColor = color,
        Selectable = true,
    };

    private static SKSurface NewSurface(HeadlessScene scene) => SKSurface.Create(
        new SKImageInfo(
            (int)scene.ClientSize.Width,
            (int)scene.ClientSize.Height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul));

    private static void Paint(HeadlessScene scene, SKSurface surface)
    {
        scene.Host.Paint(surface.Canvas);
        surface.Canvas.Flush();
    }

    private static SKColor PixelAt(SKSurface surface, int x, int y)
    {
        using var pixels = surface.PeekPixels();
        return pixels.GetPixelColor(x, y);
    }

    /// <summary>A control's rectangle in host coordinates, rounded out the way damage is.</summary>
    private static SKRectI RectOf(Control control)
    {
        SKPoint origin = control.GetPositionInHost();

        return new SKRectI(
            (int)MathF.Floor(origin.X),
            (int)MathF.Floor(origin.Y),
            (int)MathF.Ceiling(origin.X + control.Width),
            (int)MathF.Ceiling(origin.Y + control.Height));
    }

    private static int CentreX(SKRectI rect) => (rect.Left + rect.Right) / 2;

    private static int CentreY(SKRectI rect) => (rect.Top + rect.Bottom) / 2;

    /// <summary>True when <paramref name="outer"/> covers every pixel of <paramref name="inner"/>.</summary>
    private static bool Covers(SKRectI outer, SKRectI inner) =>
        outer.Left <= inner.Left &&
        outer.Top <= inner.Top &&
        outer.Right >= inner.Right &&
        outer.Bottom >= inner.Bottom;

    private static void AssertCovers(SKRectI outer, SKRectI inner, string what) =>
        Assert.IsTrue(
            Covers(outer, inner),
            $"{what} at {inner} should be inside the damage, which was {outer}");
}
