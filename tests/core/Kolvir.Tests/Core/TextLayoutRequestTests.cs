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

        float bounds = label.Bounds.Width;

        label.Text = Wide;
        scene.Paint();

        Assert.AreEqual(bounds, label.Bounds.Width, 0.01f, "the parent could not widen, so the label was not given more room");
        Assert.IsTrue(
            label.DesiredSize.Width > label.Bounds.Width,
            $"the layout measured {label.DesiredSize.Width} and arranged {label.Bounds.Width}: the text is clipped, and that is the parent's answer");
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
        var root = new Panel { Padding = Thickness.Empty };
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

    /// <summary>The width a label showing <paramref name="text"/> measures at, in the pinned face.</summary>
    private static float WidthOf(string text)
    {
        using var probe = new Label(text);
        return probe.Measure(new SKSize(600f, 200f)).Width;
    }
}
