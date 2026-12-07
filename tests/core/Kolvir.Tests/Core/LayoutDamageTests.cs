using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A layout pass damages the areas its controls left and now cover, and nothing else. A pass that
/// moves nothing damages nothing.
/// </summary>
/// <remarks>
/// <para>
/// The assertions are made the way a retained backend sees the frame: one surface is kept alive
/// between paints, the first paint is full, and each later paint covers only what the host reports.
/// Sampling the surface afterwards is what separates "the damage was right" from "the damage wrote
/// the pixels it was supposed to" - the first is a rectangle comparison, the second is the thing a
/// user sees when a control moves and leaves a copy of itself behind.
/// </para>
/// <para>
/// The label case is the reported shape: a longer string widens one control, which shifts its
/// sibling, and the pass that settles it must damage those rectangles rather than the window.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Pixels")]
public sealed class LayoutDamageTests : HeadlessTestBase
{
    private const float WindowWidth = 240f;
    private const float WindowHeight = 160f;

    private static readonly SKColor PageColor = new(0xFF101820);
    private static readonly SKColor ChildColor = new(0xFFE8E0D0);
    private static readonly SKColor OtherColor = new(0xFF2E7D32);
    private static readonly SKColor MarkerColor = new(0xFFFFC107);

    /// <summary>A string that widens the label and pushes its sibling, inside the window.</summary>
    private const string LongText = "AAAAAAAAAAAA";

    private static SKRectI SurfaceBounds => new(0, 0, (int)WindowWidth, (int)WindowHeight);

    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// A text change damages the label and the sibling it pushed, and not the surface.
    /// </summary>
    /// <remarks>
    /// The pass is the same one a frame would run; calling it directly is what lets the damage be
    /// read before the paint consumes it. The paint then has to present exactly that area.
    /// </remarks>
    [TestMethod]
    public void ATextChangeDamagesTheLabelAndTheSiblingItMoved()
    {
        using var font = TestFont.Pin();

        var (scene, label, sibling) = BuildRow("A");
        using (scene)
        {
            scene.Host.PartialUpdates = true;

            using var surface = NewSurface(scene);
            Paint(scene, surface);

            var labelBefore = RectOf(label);
            var siblingBefore = RectOf(sibling);

            label.Text = LongText;
            scene.Host.PerformLayout();

            var labelAfter = RectOf(label);
            var siblingAfter = RectOf(sibling);

            Assert.AreNotEqual(
                siblingBefore.Left,
                siblingAfter.Left,
                "the longer text has to push the sibling for this case to mean anything");

            SKRectI damage = scene.Host.PendingUpdateBounds;

            AssertCovers(damage, labelBefore, "the label's old rectangle");
            AssertCovers(damage, labelAfter, "the label's new rectangle");
            AssertCovers(damage, siblingBefore, "the sibling's old rectangle");
            AssertCovers(damage, siblingAfter, "the sibling's new rectangle");

            Assert.AreNotEqual(SurfaceBounds, damage, "a pass that moved two controls must not damage the window");

            int damagedArea = damage.Width * damage.Height;
            int surfaceArea = SurfaceBounds.Width * SurfaceBounds.Height;

            Assert.IsTrue(
                damagedArea < surfaceArea / 2,
                $"the damage should be far smaller than the surface; it was {damage}, " +
                $"{damagedArea} of {surfaceArea} square pixels");

            TestContext.WriteLine(
                $"label text change damaged {damage} ({damagedArea} px of {surfaceArea}); " +
                $"full surface would be {SurfaceBounds}");

            Paint(scene, surface);

            AssertCovers(scene.Host.LastFrameArea, damage, "the presented frame");
        }
    }

    /// <summary>A pass that moves nothing damages nothing and leaves the retained surface alone.</summary>
    /// <remarks>
    /// This is the cache/compare case the work exists for: a layout request whose pass arranges the
    /// same rectangles must add no damage, ask for no second frame, and paint no pixel.
    /// </remarks>
    [TestMethod]
    public void APassThatMovesNothingDamagesNothing()
    {
        var root = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        root.Controls.Add(new Panel
        {
            Bounds = new SKRect(10f, 10f, 80f, 60f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        });

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        byte[] before = Pixels(surface);

        scene.Host.RequestLayout();
        Paint(scene, surface);

        Assert.AreEqual(SKRectI.Empty, scene.Host.LastFrameArea, "a pass that moved nothing presents nothing");
        Assert.IsFalse(scene.Host.IsUpdatePending, "and leaves no frame outstanding");
        Assert.AreEqual(SKRectI.Empty, scene.Host.PendingUpdateBounds, "with nothing pending at all");
        CollectionAssert.AreEqual(before, Pixels(surface), "the retained surface must be untouched");
    }

    /// <summary>A control that moves a long way leaves the background where it used to be.</summary>
    [TestMethod]
    public void AControlThatMovesLeavesNoSmear()
    {
        var root = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        var top = new Panel
        {
            Dock = DockStyle.Top,
            Height = 80f,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = OtherColor,
        };

        var below = new Panel
        {
            Dock = DockStyle.Top,
            Height = 20f,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        };

        root.Controls.Add(top);
        root.Controls.Add(below);

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var belowBefore = RectOf(below);
        Assert.IsTrue(belowBefore.Bottom <= 100, $"the setup put the child at {belowBefore}");

        top.Height = 20f;
        Paint(scene, surface);

        var belowAfter = RectOf(below);
        Assert.IsTrue(belowAfter.Top < belowBefore.Top, "the second child has to move up for this case to mean anything");

        Assert.AreEqual(
            PageColor,
            PixelAt(surface, CentreX(belowBefore), CentreY(belowBefore)),
            "the area the child left has to be the page again, not a copy of the child");

        Assert.AreEqual(
            ChildColor,
            PixelAt(surface, CentreX(belowAfter), CentreY(belowAfter)),
            "and the area it moved to has to be the child");

        AssertCovers(scene.Host.LastFrameArea, belowBefore, "the frame still repaints the area that was left");
        Assert.AreNotEqual(SurfaceBounds, scene.Host.LastFrameArea, "the movement was local");
    }

    /// <summary>A control hidden by a running pass has its old area repainted.</summary>
    [TestMethod]
    public void AControlHiddenDuringAPassDamagesItsOldArea()
    {
        var root = new HidingPanel
        {
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        var victim = new Panel
        {
            Bounds = new SKRect(30f, 30f, 90f, 70f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        };

        root.Controls.Add(victim);
        root.Victim = victim;

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var victimRect = RectOf(victim);
        Assert.AreEqual(ChildColor, PixelAt(surface, CentreX(victimRect), CentreY(victimRect)), "the victim starts visible");

        root.HideOnNextLayout = true;
        scene.Host.RequestLayout();
        Paint(scene, surface);

        Assert.IsFalse(victim.Visible, "the pass hid it");
        Assert.AreEqual(
            PageColor,
            PixelAt(surface, CentreX(victimRect), CentreY(victimRect)),
            "the area it occupied is the parent's background again");
        AssertCovers(scene.Host.LastFrameArea, victimRect, "the pass damaged the area the control was hiding in");
    }

    /// <summary>A control removed by a running pass has its old area repainted.</summary>
    /// <remarks>
    /// The owner invalidates its own client rectangle when a child is removed, which contains the
    /// removed child. That is deliberately local: the surface outside the owner is untouched.
    /// </remarks>
    [TestMethod]
    public void AControlRemovedDuringAPassDamagesItsOldArea()
    {
        var page = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        var owner = new RemovingPanel
        {
            Bounds = new SKRect(20f, 20f, 200f, 120f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = OtherColor,
        };

        var victim = new Panel
        {
            Bounds = new SKRect(10f, 10f, 70f, 50f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        };

        owner.Controls.Add(victim);
        owner.Victim = victim;
        page.Controls.Add(owner);

        using var scene = HeadlessScene.Create(page, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var victimRect = RectOf(victim);
        Assert.AreEqual(ChildColor, PixelAt(surface, CentreX(victimRect), CentreY(victimRect)), "the victim starts visible");

        // The owner's own pass, which is what a container asking to re-arrange itself gets.
        owner.RemoveOnNextLayout = true;
        scene.Host.RequestLayout(owner);
        Paint(scene, surface);

        Assert.AreEqual(0, owner.Controls.Count, "the pass removed it");
        Assert.AreEqual(
            OtherColor,
            PixelAt(surface, CentreX(victimRect), CentreY(victimRect)),
            "the area it occupied is the owner's background again");
        AssertCovers(scene.Host.LastFrameArea, victimRect, "the pass damaged the area the control was removed from");

        Assert.IsFalse(
            Covers(scene.Host.LastFrameArea, SurfaceBounds),
            $"the damage belongs to the owner, not the surface: {scene.Host.LastFrameArea}");
    }

    /// <summary>
    /// The two features whose output reaches past the pixels they are given cannot escape the client
    /// rectangle when a pass drives their repaint.
    /// </summary>
    /// <remarks>
    /// A control filter with a margin, and a backdrop filter with a reach, are exactly the painting
    /// the bounds union could miss: the shadow or the blur is produced from pixels around the damage
    /// and could be drawn beyond the control. The existing rule repaints such a control whole; this
    /// pins the other half of that claim - "whole" is its own client rectangle, not the surface. The
    /// clip in <c>Control.Render</c> is what makes it true, so a future change that loses the clip
    /// turns every pixel outside the card here.
    /// </remarks>
    [TestMethod]
    [DataRow("a control filter")]
    [DataRow("a backdrop filter")]
    public void APassDrivenRepaintOfAFilteredControlStaysInsideIt(string what)
    {
        var page = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        var card = new Panel
        {
            Bounds = new SKRect(50f, 30f, 190f, 120f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        };

        using ControlFilter? shadow = what == "a control filter"
            ? ControlFilter.DropShadow(offsetX: 8f, offsetY: 8f, sigma: 4f, SKColors.Black)
            : null;

        if (shadow is not null)
        {
            card.Filter = shadow;
        }
        else
        {
            card.BackdropFilter = new BackdropBlur(6f);
        }

        var mover = new MovingPanel
        {
            Bounds = new SKRect(10f, 10f, 120f, 70f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = OtherColor,
        };

        var dot = new Panel
        {
            Bounds = new SKRect(4f, 4f, 16f, 16f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = MarkerColor,
        };

        mover.Controls.Add(dot);
        mover.Dot = dot;
        card.Controls.Add(mover);
        page.Controls.Add(card);

        using var scene = HeadlessScene.Create(page, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var cardRect = RectOf(card);
        var dotBefore = RectOf(dot);
        Assert.AreEqual(MarkerColor, PixelAt(surface, CentreX(dotBefore), CentreY(dotBefore)), "the dot starts visible");

        using var reference = Snapshot(surface);

        // A pass that only moves a child of the filtered control: the damage it produces is widened
        // to the control's own rectangle, and nothing may be written outside it.
        mover.MoveTo = new SKRect(60f, 30f, 72f, 42f);
        scene.Host.RequestLayout(mover);
        Paint(scene, surface);

        var dotAfter = RectOf(dot);
        Assert.AreNotEqual(dotBefore.Left, dotAfter.Left, "the pass moved the dot");

        AssertCovers(
            scene.Host.LastFrameArea,
            cardRect,
            $"{what}: a filter that cannot be repainted in pieces repaints its whole rectangle");
        Assert.AreNotEqual(
            SurfaceBounds,
            scene.Host.LastFrameArea,
            $"{what}: and 'whole' is the control, not the surface");

        AssertOutsideUnchanged(surface, reference, cardRect, what);
    }

    /// <summary>
    /// A pass started from inside another pass has its damage carried outward, not lost.
    /// </summary>
    /// <remarks>
    /// A container that arranges a child from its own layout handler runs a second pass inside the
    /// first. The inner pass collects the child's old and new rectangles and hands them to the outer
    /// pass, which is the only thing that can reach the host. If that hand-off were lost the damage
    /// would simply not appear and nothing would repaint, which is why this is pinned with pixels as
    /// well as rectangles.
    /// </remarks>
    [TestMethod]
    public void ANestedPassPropagatesItsDamageOutward()
    {
        var page = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        var outer = new NestedPanel
        {
            Bounds = new SKRect(40f, 30f, 200f, 130f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = OtherColor,
        };

        var inner = new MovingPanel
        {
            Bounds = new SKRect(10f, 10f, 90f, 60f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = ChildColor,
        };

        var dot = new Panel
        {
            Bounds = new SKRect(4f, 4f, 18f, 18f),
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = MarkerColor,
        };

        inner.Controls.Add(dot);
        inner.Dot = dot;
        outer.Inner = inner;
        outer.Controls.Add(inner);
        page.Controls.Add(outer);

        using var scene = HeadlessScene.Create(page, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        var dotBefore = RectOf(dot);
        Assert.AreEqual(MarkerColor, PixelAt(surface, CentreX(dotBefore), CentreY(dotBefore)), "the dot starts visible");

        // The outer pass runs the inner pass, and the inner pass moves the dot.
        inner.MoveTo = new SKRect(50f, 30f, 64f, 44f);
        scene.Host.RequestLayout(outer);
        Paint(scene, surface);

        var dotAfter = RectOf(dot);
        Assert.AreNotEqual(dotBefore.Left, dotAfter.Left, "the nested pass moved the dot");

        Assert.AreEqual(
            ChildColor,
            PixelAt(surface, CentreX(dotBefore), CentreY(dotBefore)),
            "the area the dot left is its container's background again");
        Assert.AreEqual(
            MarkerColor,
            PixelAt(surface, CentreX(dotAfter), CentreY(dotAfter)),
            "and the area it moved to is the dot");

        AssertCovers(scene.Host.LastFrameArea, dotBefore, "the inner pass's old area reached the surface");
        AssertCovers(scene.Host.LastFrameArea, dotAfter, "and its new area too");
        Assert.AreNotEqual(SurfaceBounds, scene.Host.LastFrameArea, "the damage stayed local");
    }

    /// <summary>
    /// Ten thousand unchanged children cost one flag and no damage: nothing is allocated per child
    /// and the frame after the pass presents nothing.
    /// </summary>
    /// <remarks>
    /// The measurement is the managed allocation on this thread across the pass. The work this test
    /// guards against is a native region per child, which would be tens of bytes of managed and
    /// unmanaged state each; the pass here must stay in the noise of its own fixed costs.
    /// </remarks>
    [TestMethod]
    public void TenThousandUnchangedChildrenAddNoDamage()
    {
        const int Children = 10_000;

        var root = new ArrangingPanel
        {
            Dock = DockStyle.Fill,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        root.SuspendLayout();

        for (int i = 0; i < Children; i++)
        {
            root.Controls.Add(new Control
            {
                Bounds = new SKRect(0f, i % 120, 10f, (i % 120) + 10f),
            });
        }

        root.ResumeLayout();

        using var scene = HeadlessScene.Create(root, WindowWidth, WindowHeight);
        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        // A warm-up pass so the measurement is of the steady state, not of the first JIT.
        scene.Host.RequestLayout();
        scene.Host.PerformLayout();

        int arrangedBefore = root.Arranged;
        scene.Host.RequestLayout();

        long before = GC.GetAllocatedBytesForCurrentThread();
        scene.Host.PerformLayout();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.AreEqual(
            Children,
            root.Arranged - arrangedBefore,
            "the pass has to hand every child its rectangle for the measurement to mean anything");

        TestContext.WriteLine(
            $"a pass arranging {Children} unchanged children allocated {allocated} bytes " +
            $"({allocated / (double)Children:0.0000} bytes per child)");

        Paint(scene, surface);

        Assert.AreEqual(SKRectI.Empty, scene.Host.LastFrameArea, "the pass damaged nothing");
        Assert.IsFalse(scene.Host.IsUpdatePending, "and no frame is outstanding");

        Assert.IsTrue(
            allocated < 256 * 1024,
            $"a pass over unchanged children must not allocate per child; it allocated {allocated} bytes " +
            $"for {Children} children ({allocated / (double)Children:0.00} bytes each)");
    }

    /// <summary>
    /// The debug paint shows the local damage of a layout-driven repaint, not a full-surface flash.
    /// </summary>
    /// <remarks>
    /// This is the visible proof the work landed: before it, asking for a pass invalidated the whole
    /// surface, so the debug paint turned the window red. Now the pass collects what moved and the
    /// red covers those controls.
    /// </remarks>
    [TestMethod]
    public void ALayoutDrivenRepaintFlashesTheLocalDamage()
    {
        using var font = TestFont.Pin();

        var label = new Label("A") { AutoSize = true, VerticalAlignment = Alignment.Near };
        var sibling = new Label("sibling") { AutoSize = true, VerticalAlignment = Alignment.Near };

        var row = new StackPanel
        {
            Dock = DockStyle.Fill,
            Orientation = StackOrientation.Horizontal,
            Spacing = 4f,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        row.Controls.Add(label);
        row.Controls.Add(sibling);

        // A manual timer, because a debug flash schedules the wait that replaces its red.
        var backend = new TestApplicationBackend();
        using var scene = HeadlessScene.Create(backend, row, WindowWidth, WindowHeight);

        scene.Host.PartialUpdates = true;

        using var surface = NewSurface(scene);
        Paint(scene, surface);

        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        label.Text = LongText;
        Paint(scene, surface);

        SKRectI labelRect = RectOf(label);
        SKRectI damage = scene.Host.LastFrameArea;

        Assert.AreNotEqual(SurfaceBounds, damage, "a layout-driven repaint must not present the whole surface");
        AssertCovers(damage, labelRect, "the label that changed");

        Assert.AreEqual(
            SKColors.Red,
            PixelAt(surface, CentreX(labelRect), CentreY(labelRect)),
            "the label that changed is held red");

        Assert.AreNotEqual(
            SKColors.Red,
            PixelAt(surface, (int)WindowWidth - 1, (int)WindowHeight - 1),
            "a corner the pass never touched is content, not a full-surface flash");
    }

    /// <summary>A horizontal row of two auto-sized labels, in a scene of this class's size.</summary>
    private static (HeadlessScene Scene, Label Label, Label Sibling) BuildRow(string text)
    {
        // A horizontal stack stretches a child across the full height by default, which would make
        // the damage of every moved label the whole surface for a reason that is not about the pass.
        var label = new Label(text) { AutoSize = true, VerticalAlignment = Alignment.Near };
        var sibling = new Label("sibling") { AutoSize = true, VerticalAlignment = Alignment.Near };

        var row = new StackPanel
        {
            Dock = DockStyle.Fill,
            Orientation = StackOrientation.Horizontal,
            Spacing = 4f,
            Padding = Thickness.Empty,
            Border = Border.None,
            BackColor = PageColor,
        };

        row.Controls.Add(label);
        row.Controls.Add(sibling);

        return (HeadlessScene.Create(row, WindowWidth, WindowHeight), label, sibling);
    }

    /// <summary>An owner that hides its victim on the next pass it runs.</summary>
    private sealed class HidingPanel : Panel
    {
        public Control? Victim { get; set; }

        public bool HideOnNextLayout { get; set; }

        protected override void OnLayout()
        {
            base.OnLayout();

            if (!HideOnNextLayout)
            {
                return;
            }

            HideOnNextLayout = false;

            if (Victim is { } victim)
            {
                victim.Visible = false;
            }
        }
    }

    /// <summary>A container that moves its child on the next pass it runs.</summary>
    private sealed class MovingPanel : Panel
    {
        public Control? Dot { get; set; }

        public SKRect? MoveTo { get; set; }

        protected override void OnLayout()
        {
            base.OnLayout();

            if (MoveTo is not { } target || Dot is not { } dot)
            {
                return;
            }

            MoveTo = null;
            dot.SetArrangedBounds(target);
        }
    }

    /// <summary>A container that runs another control's pass from inside its own.</summary>
    private sealed class NestedPanel : Panel
    {
        public Control? Inner { get; set; }

        protected override void OnLayout()
        {
            base.OnLayout();
            Inner?.PerformLayout();
        }
    }

    /// <summary>A container that hands every child its current rectangle on each pass.</summary>
    /// <remarks>
    /// This is the shape the cost rule is about: a container arranging thousands of children. The
    /// rectangle is the one the child already has, so every write takes the unchanged-bounds path
    /// that must cost nothing.
    /// </remarks>
    private sealed class ArrangingPanel : Panel
    {
        public int Arranged { get; private set; }

        protected override void OnLayout()
        {
            base.OnLayout();

            foreach (Control child in Controls)
            {
                child.SetArrangedBounds(child.Bounds);
                Arranged++;
            }
        }
    }

    /// <summary>An owner that removes its victim on the next pass it runs.</summary>
    private sealed class RemovingPanel : Panel
    {
        public Control? Victim { get; set; }

        public bool RemoveOnNextLayout { get; set; }

        protected override void OnLayout()
        {
            base.OnLayout();

            if (!RemoveOnNextLayout)
            {
                return;
            }

            RemoveOnNextLayout = false;

            if (Victim is { } victim)
            {
                Victim = null;
                Controls.Remove(victim);
            }
        }
    }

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

    private static byte[] Pixels(SKSurface surface)
    {
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return bitmap.GetPixelSpan().ToArray();
    }

    private static SKBitmap Snapshot(SKSurface surface)
    {
        using var image = surface.Snapshot();
        return SKBitmap.FromImage(image);
    }

    /// <summary>
    /// Asserts that every pixel outside <paramref name="keep"/> still holds the value in
    /// <paramref name="reference"/>.
    /// </summary>
    private static void AssertOutsideUnchanged(SKSurface surface, SKBitmap reference, SKRectI keep, string what)
    {
        using var pixels = surface.PeekPixels();

        int changed = 0;
        SKColor first = default;
        int firstX = 0;
        int firstY = 0;

        for (int y = 0; y < reference.Height; y++)
        {
            for (int x = 0; x < reference.Width; x++)
            {
                if (keep.Contains(x, y))
                {
                    continue;
                }

                SKColor expected = reference.GetPixel(x, y);
                SKColor actual = pixels.GetPixelColor(x, y);

                if (expected == actual)
                {
                    continue;
                }

                if (changed++ == 0)
                {
                    first = actual;
                    firstX = x;
                    firstY = y;
                }
            }
        }

        Assert.AreEqual(
            0,
            changed,
            $"{what}: {changed} pixels outside the control's client rectangle {keep} changed; " +
            $"the first was ({firstX},{firstY}) {first}");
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
