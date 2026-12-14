using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// A text change is a size change, and the size a control measures at is not its own to settle: the
/// setter can drop this control's remembered measurement and repaint it, but only a pass from the top
/// can give it the room the new string asks for.
/// </summary>
/// <remarks>
/// <para>
/// These pin the bug the primitive was added for. A status window whose time labels update every
/// second and nothing else ever changes never laid out again after startup - no resize, no added
/// control, no splitter drag - so the labels kept the width the first pass gave them and clipped for
/// as long as the application ran. It looked intermittent only because an unrelated event that forced
/// a pass fixed it, which is why every case here starts from a tree that has already been laid out.
/// </para>
/// <para>
/// The harness has a real host behind a real window, so "pump one frame" is a paint through the same
/// entry points a backend calls. Nothing here reaches into the layout: the assertions are about the
/// bounds a pass produced.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class TextLayoutRequestTests : HeadlessTestBase
{
    private const string Narrow = "12:00";
    private const string Wide = "12:00:00";

    /// <summary>The bug: a longer string on an auto-sized label has to make the label wider.</summary>
    [TestMethod]
    public void ALongerTextWidensAnAutoSizedLabelOnTheNextFrame()
    {
        using var font = TestFont.Pin();
        var (scene, label, content) = BuildAutoSizedTree(Narrow);

        using (scene)
        {
            float width = label.Bounds.Width;
            Assert.IsTrue(width > 0f, "the first pass sized the label to its text");

            label.Text = Wide;

            // Deferred on purpose, and this is the state the bug left the label in for the rest of
            // the application's life: the text is the new one and the box is still the old one.
            Assert.AreEqual(width, label.Bounds.Width, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.IsTrue(
                label.Bounds.Width > width,
                $"the label should have grown from {width} for \"{Wide}\", and its bounds are {label.Bounds}");
            Assert.AreEqual(
                label.Bounds.Width,
                content.Bounds.Width,
                0.01f,
                "the auto-sized panel above it holds exactly what the label asked for");
        }
    }

    /// <summary>Shrinking is the same rule in the other direction.</summary>
    [TestMethod]
    public void AShorterTextNarrowsAnAutoSizedLabelOnTheNextFrame()
    {
        using var font = TestFont.Pin();
        var (scene, label, content) = BuildAutoSizedTree(Wide);

        using (scene)
        {
            float width = label.Bounds.Width;

            label.Text = Narrow;
            scene.Paint();

            Assert.IsTrue(
                label.Bounds.Width < width,
                $"the label should have shrunk from {width} for \"{Narrow}\", and its bounds are {label.Bounds}");
            Assert.AreEqual(
                label.Bounds.Width,
                content.Bounds.Width,
                0.01f,
                "the panel shrinks with it rather than keeping the room it had");
        }
    }

    /// <summary>
    /// A pass is asked for whatever the text says, so the case that must not move is the one where the
    /// new string needs the width the old one did.
    /// </summary>
    [TestMethod]
    public void ATextChangeThatKeepsTheRequiredWidthMovesNothing()
    {
        using var font = TestFont.Pin();

        const string First = "abc";
        const string Second = "cba";

        // The same glyphs in another order add up to the same width, and asking is the only way to
        // know that of a real face rather than assuming it: a pair that is equal at one size and in
        // one font is not equal in another, and a fixture that quietly stops being the case it claims
        // is worse than no fixture.
        Assert.AreEqual(
            WidthOf(First),
            WidthOf(Second),
            0.01f,
            $"\"{First}\" and \"{Second}\" have to measure the same for this case to mean anything");

        var (scene, label, content) = BuildAutoSizedTree(First);

        using (scene)
        {
            var before = label.Bounds;

            label.Text = Second;
            scene.Paint();

            Assert.AreEqual(before, label.Bounds, "the width the text needs did not change, so neither did the bounds");
            Assert.AreEqual(before.Width, content.Bounds.Width, 0.01f, "and the panel around it did not move either");
        }
    }

    /// <summary>
    /// A parent that is not allowed to widen still clips, and the fix is not a promise that it will
    /// not: the pass measures the label, learns it wants more room, and hands it the box it has.
    /// </summary>
    /// <remarks>
    /// This case used to assert the opposite - that the label kept its old box - and that was true
    /// only because nothing had arranged it: the pass stopped at the panel, whose capped box did not
    /// change, so the label was left at the width the first text had. A cap decides the panel's
    /// width, and the panel is what clips; the label under it is arranged at what it measures.
    /// </remarks>
    [TestMethod]
    public void AFixedWidthParentStillClipsTheLongerText()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var content = new Panel
        {
            AutoSize = true,
            // Narrower than the text already measures, so the panel is at its cap before the text
            // changes and a longer string cannot move it.
            MaximumSize = new SKSize(10f, 1000f),
            Padding = Thickness.Empty,
        };

        content.Controls.Add(label);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(content);

        using var scene = HeadlessScene.Create(root, 600f, 200f);

        Assert.AreEqual(10f, content.Bounds.Width, 0.01f, "the cap already decides the panel's width");

        label.Text = Wide;
        scene.Paint();

        Assert.AreEqual(10f, content.Bounds.Width, 0.01f, "a capped parent stays at its cap");

        float needed = WidthOf(Wide);
        Assert.AreEqual(
            needed,
            label.Bounds.Width,
            0.01f,
            "the label is arranged at the width it measures, and the panel is what clips it");
        Assert.IsTrue(
            label.Bounds.Width > content.Bounds.Width,
            $"the label is {label.Bounds.Width} wide under a {content.Bounds.Width} wide panel, so the panel's clip is the limit rather than the label's box");
    }

    /// <summary>
    /// A docked container is handed the same rectangle whatever its content wants, so a pass that only
    /// followed rectangles never reached the label inside it.
    /// </summary>
    [TestMethod]
    public void ADockedAutoSizedPanelArrangesItsLabelAgainWhenTheTextGrows()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var strip = new Panel { AutoSize = true, Dock = DockStyle.Top, Padding = Thickness.Empty };
        strip.Controls.Add(label);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(strip);

        using var scene = HeadlessScene.Create(root, 600f, 200f);

        float width = label.Bounds.Width;
        float stripWidth = strip.Bounds.Width;
        float stripHeight = strip.Bounds.Height;

        label.Text = Wide;
        scene.Paint();

        AssertTheLabelGrew(label, width);
        Assert.AreEqual(stripWidth, strip.Bounds.Width, 0.01f, "the docked strip is pinned to the parent's width, before and after");
        Assert.AreEqual(stripHeight, strip.Bounds.Height, 0.01f, "and the text is the same height, so its box did not move at all");
    }

    /// <summary>A docked table keeps its parent's width, so its cells have to be arranged again too.</summary>
    [TestMethod]
    public void ADockedAutoSizedTableArrangesItsLabelAgainWhenTheTextGrows()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var table = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        table.ColumnStyles.Add(ColumnStyle.AutoSize());
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Add(label, 0, 0);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(table);

        using var scene = HeadlessScene.Create(root, 600f, 200f);

        float width = label.Bounds.Width;
        float tableWidth = table.Bounds.Width;
        float tableHeight = table.Bounds.Height;

        label.Text = Wide;
        scene.Paint();

        AssertTheLabelGrew(label, width);
        Assert.AreEqual(tableWidth, table.Bounds.Width, 0.01f, "the docked table kept its box, so nothing above it asked for another arrangement");
        Assert.AreEqual(tableHeight, table.Bounds.Height, 0.01f, "and its height did not move either");
    }

    /// <summary>
    /// The same table with an auto-sized panel in the cell: two containers between the labelled
    /// control and the rectangle that never changed.
    /// </summary>
    [TestMethod]
    public void ADockedAutoSizedTableArrangesALabelInsideAPanelInItsCell()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var cell = new Panel { AutoSize = true, Padding = Thickness.Empty };
        cell.Controls.Add(label);

        var table = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        table.ColumnStyles.Add(ColumnStyle.AutoSize());
        table.RowStyles.Add(RowStyle.AutoSize());
        table.Add(cell, 0, 0);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(table);

        using var scene = HeadlessScene.Create(root, 600f, 200f);

        float width = label.Bounds.Width;
        float cellWidth = cell.Bounds.Width;
        float tableWidth = table.Bounds.Width;
        float tableHeight = table.Bounds.Height;

        label.Text = Wide;
        scene.Paint();

        AssertTheLabelGrew(label, width);
        Assert.IsTrue(cell.Bounds.Width > cellWidth, $"the panel in the cell grew from {cellWidth} and its bounds are {cell.Bounds.Width}");
        Assert.AreEqual(tableWidth, table.Bounds.Width, 0.01f, "the docked table kept its box");
        Assert.AreEqual(tableHeight, table.Bounds.Height, 0.01f, "and its height did not move");
    }

    /// <summary>Two auto-sized panels between the label and the docked one it sits in.</summary>
    [TestMethod]
    public void TwoNestedAutoSizedPanelsBothGrowUnderADockedStrip()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var inner = new Panel { AutoSize = true, Padding = Thickness.Empty };
        inner.Controls.Add(label);

        var strip = new Panel { AutoSize = true, Dock = DockStyle.Top, Padding = Thickness.Empty };
        strip.Controls.Add(inner);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(strip);

        using var scene = HeadlessScene.Create(root, 600f, 200f);

        float width = label.Bounds.Width;
        float innerWidth = inner.Bounds.Width;
        float stripWidth = strip.Bounds.Width;
        float stripHeight = strip.Bounds.Height;

        label.Text = Wide;
        scene.Paint();

        AssertTheLabelGrew(label, width);
        Assert.IsTrue(inner.Bounds.Width > innerWidth, $"the inner panel grew from {innerWidth} and its bounds are {inner.Bounds.Width}");
        Assert.AreEqual(stripWidth, strip.Bounds.Width, 0.01f, "the docked strip kept its box");
        Assert.AreEqual(stripHeight, strip.Bounds.Height, 0.01f, "and its height did not move");
    }

    /// <summary>
    /// The rule is bounded: arranging on an unchanged box is not permission to move, and a frame that
    /// arranges settles in one pass instead of asking for another.
    /// </summary>
    [TestMethod]
    public void ADockedStripLeavesAnUnchangedChildAloneAndSettlesInOnePass()
    {
        using var font = TestFont.Pin();

        var untouched = new Label(Narrow);
        var changed = new Label(Narrow) { Left = 200f };

        var strip = new Panel { AutoSize = true, Dock = DockStyle.Top, Padding = Thickness.Empty };
        strip.Controls.Add(untouched);
        strip.Controls.Add(changed);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(strip);

        using var scene = HeadlessScene.Create(root, 600f, 200f);

        var untouchedBounds = untouched.Bounds;
        var changedBounds = changed.Bounds;

        int passes = 0;
        using var subscription = UiHost.AddLayoutCompletedHandler(host =>
        {
            if (ReferenceEquals(host, scene.Host))
            {
                passes++;
            }
        });

        changed.Text = Wide;
        scene.Paint();

        Assert.AreEqual(untouchedBounds, untouched.Bounds, "nothing about the other child changed, so the pass left it where it was");
        Assert.IsTrue(changed.Bounds.Width > changedBounds.Width, $"the changed child grew from {changedBounds.Width} and its bounds are {changed.Bounds.Width}");
        Assert.AreEqual(1, passes, "the frame runs one pass, however many containers it arranges");

        scene.Paint();

        Assert.AreEqual(1, passes, "and an unchanged frame asks for nothing: the arrangement settled");
        Assert.AreEqual(untouchedBounds, untouched.Bounds, "still nothing for the untouched child to answer");
    }

    /// <summary>
    /// A control that assigns its own bounds from inside its own arrangement is the one case where
    /// arranging on an unchanged box would call back into the pass that is already running.
    /// </summary>
    [TestMethod]
    public void AControlThatArrangesItselfDoesNotReenterItsOwnLayout()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var self = new SelfArrangingPanel { Padding = Thickness.Empty };
        self.Controls.Add(label);

        using var scene = HeadlessScene.Create(self, 600f, 200f);

        int before = self.LayoutPasses;

        label.Text = Wide;
        scene.Paint();

        Assert.IsTrue(
            label.Bounds.Width > 0f,
            "the child is arranged, so the pass did reach the panel's own arrangement");
        Assert.AreEqual(
            before + 1,
            self.LayoutPasses,
            "one pass for the frame: the assignment from inside the arrangement does not start another");
    }

    /// <summary>
    /// With no host there is no frame, so there is nothing to defer to and nothing on screen to be
    /// wrong in. The assignment must not throw, and the control's own measurement has to be the new
    /// one, because that is what the pass that arrives with the window will ask for.
    /// </summary>
    [TestMethod]
    public void WithoutAHostTheTextIsMeasuredAndNothingIsArranged()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);

        // A rectangle, but no host: the panel has room, so adding the child arranges it, and there
        // is still no frame for the text assignment to be deferred to.
        var root = new Panel { Padding = Thickness.Empty, Bounds = new SKRect(0f, 0f, 600f, 200f) };
        root.Controls.Add(label);

        // Adding the child laid the panel out once, so the label has the room the first text asked
        // for. What the case is about is what happens to it afterwards.
        float arranged = label.Bounds.Width;
        Assert.IsTrue(arranged > 0f, "the panel arranged the label when it was added");

        label.Text = Wide;

        Assert.AreEqual(
            WidthOf(Wide),
            label.Measure(new SKSize(600f, 200f)).Width,
            0.01f,
            "the control answers for the new text itself, which is the measurement the attach will arrange");
        Assert.AreEqual(
            arranged,
            label.Bounds.Width,
            0.01f,
            "no host means no frame to defer to, so nothing has arranged it again");
    }

    /// <summary>
    /// The setter already returns early for the text it holds, so the second assignment asks for
    /// nothing: no repaint, and no pass.
    /// </summary>
    [TestMethod]
    public void AssigningTheSameTextAgainAsksForNothing()
    {
        using var font = TestFont.Pin();
        var (scene, label, _) = BuildAutoSizedTree(Narrow);

        using (scene)
        {
            int passes = 0;
            using var subscription = UiHost.AddLayoutCompletedHandler(host =>
            {
                if (ReferenceEquals(host, scene.Host))
                {
                    passes++;
                }
            });

            label.Text = Wide;
            scene.Paint();

            Assert.AreEqual(1, passes, "a text change asks for one pass, and the frame that follows runs it");

            label.Text = Wide;
            scene.Paint();

            Assert.AreEqual(1, passes, "the same text is not a change, so the setter returns before asking");
        }
    }

    /// <summary>
    /// One pass per painted frame rather than one per change, which is what makes this affordable for
    /// a text box that fires once per keystroke.
    /// </summary>
    [TestMethod]
    public void EveryTextChangeBeforeAFrameCostsOnePass()
    {
        using var font = TestFont.Pin();
        var (scene, label, _) = BuildAutoSizedTree(Narrow);

        using (scene)
        {
            int passes = 0;
            using var subscription = UiHost.AddLayoutCompletedHandler(host =>
            {
                if (ReferenceEquals(host, scene.Host))
                {
                    passes++;
                }
            });

            label.Text = "1";
            label.Text = "12";
            label.Text = Wide;

            Assert.AreEqual(0, passes, "no frame has been painted, so no pass has run");

            scene.Paint();

            Assert.AreEqual(1, passes, "three changes and one frame are one pass");
            Assert.AreEqual(
                WidthOf(Wide),
                label.Bounds.Width,
                0.01f,
                "the single pass sees the last text, not the first one it was asked about");
        }
    }

    /// <summary>
    /// A label that was given a size is not fitted to its text, so a text change is a repaint of its
    /// own rectangle and nothing else: no pass, and no surface-wide damage.
    /// </summary>
    /// <remarks>
    /// This is the animated pages' readout: a fixed box printing a position twenty times a second.
    /// Asking for a pass on every text change made each tick rebuild the whole window, which is what
    /// the debug paint showed on those pages.
    /// </remarks>
    [TestMethod]
    public void AFixedSizeLabelTextChangeAsksForNoPass()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow)
        {
            AutoSize = false,
            Bounds = new SKRect(10f, 10f, 130f, 30f),
        };

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(label);

        using var scene = HeadlessScene.Create(root, 240f, 80f);
        scene.Host.PartialUpdates = true;
        scene.Paint();

        int passes = 0;
        using var subscription = UiHost.AddLayoutCompletedHandler(host =>
        {
            if (ReferenceEquals(host, scene.Host))
            {
                passes++;
            }
        });

        label.Text = Wide;

        SKPoint origin = label.GetPositionInHost();
        var labelRect = new SKRectI(
            (int)MathF.Floor(origin.X),
            (int)MathF.Floor(origin.Y),
            (int)MathF.Ceiling(origin.X + label.Width),
            (int)MathF.Ceiling(origin.Y + label.Height));

        Assert.AreEqual(0, passes, "a label with a size of its own asks for no pass");
        Assert.AreEqual(
            labelRect,
            scene.Host.PendingUpdateBounds,
            "the damage is the label's rectangle, not the surface");

        scene.Paint();

        Assert.AreEqual(0, passes, "and the frame that follows runs none");
        Assert.AreEqual(
            labelRect,
            scene.Host.LastFrameArea,
            "so that frame - and the debug flash over it - covers the label and nothing else");
    }

    /// <summary>
    /// A control with no size of its own can still be given one by a container that measures it, so
    /// its text change keeps asking for the pass.
    /// </summary>
    /// <remarks>
    /// The conservative half of the rule: the setter can tell that a control sizes itself to its
    /// content, and that it has a size of its own, but not what an arbitrary container does with a
    /// child that has neither. Asking for the pass there costs a frame nobody needed; not asking
    /// costs a clipped control that never grows.
    /// </remarks>
    [TestMethod]
    public void AControlWithNoSizeOfItsOwnStillAsksForAPass()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow) { AutoSize = false };

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(label);

        using var scene = HeadlessScene.Create(root, 240f, 80f);
        scene.Paint();

        int passes = 0;
        using var subscription = UiHost.AddLayoutCompletedHandler(host =>
        {
            if (ReferenceEquals(host, scene.Host))
            {
                passes++;
            }
        });

        label.Text = Wide;
        scene.Paint();

        Assert.AreEqual(1, passes, "a control that may be fitted by its container still asks");
    }

    /// <summary>
    /// An auto-sized label inside an auto-sized panel inside a docked root: the shape every page of
    /// the sample uses for a strip whose content grows.
    /// </summary>
    private static (HeadlessScene Scene, Label Label, Panel Content) BuildAutoSizedTree(string text)
    {
        var label = new Label(text);
        var content = new Panel { AutoSize = true, Padding = Thickness.Empty };
        content.Controls.Add(label);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(content);

        return (HeadlessScene.Create(root, 600f, 200f), label, content);
    }

    /// <summary>
    /// The label ends up at the width it measures, and that width is more than it had.
    /// </summary>
    /// <remarks>
    /// Both halves matter: a container that arranges its children again is what gets the label to
    /// its measurement, and the growth is what makes the case about a text change rather than about
    /// any arrangement at all.
    /// </remarks>
    private static void AssertTheLabelGrew(Label label, float width)
    {
        Assert.IsTrue(width > 0f, "the first pass sized the label to its text");

        float needed = WidthOf(label.Text);

        Assert.AreEqual(
            needed,
            label.Bounds.Width,
            0.01f,
            $"the label is arranged at the {needed} it measures, not at the {width} it was given before");
        Assert.IsTrue(
            label.Bounds.Width > width,
            $"the label should have grown from {width} and its bounds are {label.Bounds}");
    }

    /// <summary>The width a label showing <paramref name="text"/> measures at, in the pinned face.</summary>
    private static float WidthOf(string text)
    {
        using var probe = new Label(text);
        return probe.Measure(new SKSize(600f, 200f)).Width;
    }

    /// <summary>
    /// A panel that decides its own rectangle from inside its own arrangement, the way a popup's
    /// dismiss catcher fills its host. Assigning the box it already holds is the shape that would
    /// otherwise call back into the pass that is running.
    /// </summary>
    private sealed class SelfArrangingPanel : Panel
    {
        public int LayoutPasses { get; private set; }

        protected override void OnLayout()
        {
            LayoutPasses++;

            base.OnLayout();

            Bounds = Bounds;
        }
    }
}


