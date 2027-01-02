using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// Six properties change what their control measures at, and a measurement only counts when a pass
/// from the top asks for it again - so each of these setters has to request one. Visibility is the
/// same rule through another door: every container skips an invisible child, so changing the flag
/// changes what the containers above hold and where their other children sit.
/// </summary>
/// <remarks>
/// <para>
/// The primitive and the rule for it arrived with <see cref="Control.Text"/>; these are the rest of
/// the setters that audit named. Every case starts from a tree that has already been laid out and
/// then changes exactly one property, because that is the shape of the bug: nothing else in the
/// application moves, so no unrelated event brings the pass the control needed and it keeps the
/// bounds it had.
/// </para>
/// <para>
/// The harness is a real host behind a real window, so a frame is a paint through the entry points a
/// backend calls. The deferred assertion before the paint is the bug itself, and the arrangement
/// after it is what a pass produced.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class SetterLayoutRequestTests : HeadlessTestBase
{
    private const string Narrow = "12:00";
    private const string Wide = "12:00:00";

    private const string Passage = "the quick brown fox jumps over the lazy dog";

    /// <summary>Narrower than <see cref="Passage"/> measures, so wrapping has to break it into lines.</summary>
    private const float PassageRoom = 90f;

    /// <summary>
    /// A label that was given a width of its own is drawn at that width, whatever its text asks for.
    /// Turning <see cref="Control.AutoSize"/> on hands the decision to the measurement, so the
    /// container above has to look at the label again before the label gets the room.
    /// </summary>
    [TestMethod]
    public void TurningAutoSizeOnFitsTheControlToWhatItMeasures()
    {
        using var font = TestFont.Pin();

        var label = new Label(Wide) { AutoSize = false, Bounds = new SKRect(0f, 0f, 20f, 20f) };
        var (scene, content) = BuildAutoSizedTree(label);

        using (scene)
        {
            float arranged = label.Bounds.Width;
            Assert.AreEqual(20f, arranged, 0.01f, "the label is drawn at the width it was given");

            label.AutoSize = true;

            Assert.AreEqual(arranged, label.Bounds.Width, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.IsTrue(
                label.Bounds.Width > arranged,
                $"the auto-sized label should take the width of \"{Wide}\", and its bounds are {label.Bounds}");
            Assert.AreEqual(label.DesiredSize.Width, label.Bounds.Width, 0.01f, "the pass arranged what it measured");
            Assert.AreEqual(label.Bounds.Width, content.Bounds.Width, 0.01f, "and the panel above it holds what it asked for");
        }
    }

    /// <summary>
    /// Padding is added back to the measured content, so a padded label is a wider label and the
    /// panel around it has to widen with it.
    /// </summary>
    [TestMethod]
    public void APaddingChangeWidensTheAutoSizedLabelAndItsParent()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var (scene, content) = BuildAutoSizedTree(label);

        using (scene)
        {
            float arranged = label.Bounds.Width;
            Assert.IsTrue(arranged > 0f, "the first pass sized the label to its text");

            label.Padding = new Thickness(12f, 0f, 12f, 0f);

            Assert.AreEqual(arranged, label.Bounds.Width, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.AreEqual(arranged + 24f, label.Bounds.Width, 0.01f, "the padding is inside the box the control asks for");
            Assert.AreEqual(label.DesiredSize.Width, label.Bounds.Width, 0.01f, "and the arrangement is that measurement");
            Assert.AreEqual(arranged + 24f, content.Bounds.Width, 0.01f, "the panel grew by the padding the label took");
        }
    }

    /// <summary>
    /// A trimmed line box is a shorter one, which is a height the label cannot answer until it is
    /// measured again at the room its parent gives it.
    /// </summary>
    [TestMethod]
    public void ATrimmedTextBoxShrinksTheLabelOnTheNextFrame()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var (scene, content) = BuildAutoSizedTree(label);

        using (scene)
        {
            float arranged = label.Bounds.Height;
            Assert.IsTrue(arranged > 0f, "the first pass sized the label to its line box");

            label.TextBoxSpec = "cap alphabetic";

            Assert.AreEqual(arranged, label.Bounds.Height, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.IsTrue(
                label.Bounds.Height < arranged,
                $"the trimmed box should be shorter than the {arranged} the full line box took, and its bounds are {label.Bounds}");
            Assert.AreEqual(label.DesiredSize.Height, label.Bounds.Height, 0.01f, "the pass arranged what it measured");
            Assert.AreEqual(label.Bounds.Height, content.Bounds.Height, 0.01f, "and the panel shrank with it");
        }
    }

    /// <summary>
    /// <see cref="Control.MinimumSize"/> is a floor <see cref="Control.Measure"/> applies, so a floor
    /// above the text's own width is a wider control once something measures it again.
    /// </summary>
    [TestMethod]
    public void AMinimumSizeRaisesTheMeasuredSizeOnTheNextFrame()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var (scene, content) = BuildAutoSizedTree(label);

        using (scene)
        {
            float arranged = label.Bounds.Width;
            var floor = new SKSize(arranged + 40f, 0f);

            label.MinimumSize = floor;

            Assert.AreEqual(arranged, label.Bounds.Width, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.AreEqual(floor.Width, label.Bounds.Width, 0.01f, "the label is at least as wide as its floor");
            Assert.AreEqual(floor.Width, label.DesiredSize.Width, 0.01f, "which is what it measured");
            Assert.AreEqual(floor.Width, content.Bounds.Width, 0.01f, "and the panel around it took the same room");
        }
    }

    /// <summary>
    /// <see cref="Control.MaximumSize"/> caps what <see cref="Control.Measure"/> answers, so a cap
    /// narrower than the text turns a label that fits its string into one that is clipped to the cap.
    /// </summary>
    [TestMethod]
    public void AMaximumSizeLowersTheMeasuredSizeOnTheNextFrame()
    {
        using var font = TestFont.Pin();

        var label = new Label(Wide);
        var (scene, content) = BuildAutoSizedTree(label);

        using (scene)
        {
            float arranged = label.Bounds.Width;
            var cap = new SKSize(MathF.Floor(arranged / 2f), 0f);
            Assert.IsTrue(cap.Width > 0f, "the cap has to be a real width for the case to mean anything");

            label.MaximumSize = cap;

            Assert.AreEqual(arranged, label.Bounds.Width, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.AreEqual(cap.Width, label.Bounds.Width, 0.01f, "the label was not given more than its cap");
            Assert.AreEqual(cap.Width, label.DesiredSize.Width, 0.01f, "which is what it measured");
            Assert.AreEqual(cap.Width, content.Bounds.Width, 0.01f, "and the panel came in with it");
        }
    }

    /// <summary>
    /// Wrapping is what a label is measured at, so turning it on in a window narrower than the text
    /// turns one line into several - a height nothing but a pass can arrange.
    /// </summary>
    [TestMethod]
    public void TurningWrapTextOnMakesTheLabelTallerAndNarrowerOnTheNextFrame()
    {
        using var font = TestFont.Pin();

        var label = new Label(Passage);
        var (scene, _) = BuildAutoSizedTree(label, PassageRoom, 300f);

        using (scene)
        {
            float arranged = label.Bounds.Height;
            Assert.IsTrue(arranged > 0f, "the first pass sized the label to one unwrapped line");
            Assert.IsTrue(label.Bounds.Width > PassageRoom, "and the line is wider than the room it was given");

            label.WrapText = true;

            Assert.AreEqual(arranged, label.Bounds.Height, 0.01f, "nothing is arranged until a frame is painted");

            scene.Paint();

            Assert.IsTrue(
                label.Bounds.Height > arranged,
                $"the wrapped text should take more than the {arranged} one line did, and its bounds are {label.Bounds}");
            Assert.IsTrue(
                label.Bounds.Width <= PassageRoom + 0.01f,
                $"and it now fits the {PassageRoom} it was given, and its bounds are {label.Bounds}");
            Assert.AreEqual(label.DesiredSize.Height, label.Bounds.Height, 0.01f, "the pass arranged what it measured");
        }
    }

    /// <summary>
    /// The other half of the rule: an assignment that leaves the value where it was is not a change,
    /// so it asks for neither a repaint nor a pass.
    /// </summary>
    /// <remarks>
    /// The repeats are of values the control was <em>given</em>, not only of the ones it was born
    /// with: a guard that recognised the defaults, or that compared the argument against something
    /// other than the value it stores, would pass the first half of this and fail the second. The
    /// two sizes are also asked for in their normalized forms - a negative floor is the empty floor,
    /// and a cap of zero is no limit - once the floor and the cap are the defaults again.
    /// </remarks>
    [TestMethod]
    public void AssignmentsThatRepeatTheValueTheControlHoldsAskForNothing()
    {
        using var font = TestFont.Pin();

        var label = new Label(Narrow);
        var (scene, _) = BuildAutoSizedTree(label);

        using (scene)
        {
            var padding = new Thickness(6f, 4f, 6f, 4f);
            var floor = new SKSize(40f, 0f);
            var cap = new SKSize(200f, 0f);
            const string Trimmed = "cap alphabetic";

            // The values the repeats below are about, none of which is what the label was born with.
            label.AutoSize = false;
            label.Padding = padding;
            label.TextBoxSpec = Trimmed;
            label.MinimumSize = floor;
            label.MaximumSize = cap;
            label.WrapText = true;

            scene.Paint();

            int passes = 0;
            using var subscription = UiHost.AddLayoutCompletedHandler(host =>
            {
                if (ReferenceEquals(host, scene.Host))
                {
                    passes++;
                }
            });

            var before = label.Bounds;

            label.AutoSize = false;
            label.Padding = padding;
            label.TextBoxSpec = Trimmed;
            label.MinimumSize = floor;
            label.MaximumSize = cap;
            label.WrapText = true;

            scene.Paint();

            Assert.AreEqual(0, passes, "every assignment was the value the control already held");
            Assert.AreEqual(before, label.Bounds, "so nothing moved");

            // The floor and the cap come off, which is a real change and the one pass it asks for.
            label.MinimumSize = SKSize.Empty;
            label.MaximumSize = SKSize.Empty;
            scene.Paint();

            var reset = label.Bounds;
            int afterReset = passes;
            Assert.IsTrue(afterReset >= 1, "removing the floor and the cap is a change that asks for a pass");

            // And now the assignments that only look different: -5 normalizes to the empty floor the
            // control holds, and a cap of 0 is the unlimited size it holds.
            label.MinimumSize = new SKSize(-5f, -5f);
            label.MaximumSize = new SKSize(0f, 0f);

            scene.Paint();

            Assert.AreEqual(afterReset, passes, "a negative floor is the empty floor, and zero is no limit");
            Assert.AreEqual(reset, label.Bounds, "so neither of them moved anything");
        }
    }

    /// <summary>
    /// Every container skips an invisible child, so a hidden control keeps whatever bounds the last
    /// pass that included it gave it. Showing it again has to ask for a pass: without one a control
    /// shown after the window was resized comes back at the size and place of the window before the
    /// resize, which is what a scroll hint docked to the bottom of the message stream did.
    /// </summary>
    [TestMethod]
    public void ShowingAHiddenDockedControlAfterAResizeDocksItToTheNewEdge()
    {
        using var font = TestFont.Pin();

        var hint = new Label("Currently scrolled to view older messages.") { Dock = DockStyle.Bottom, AutoSize = true };
        var host = new Panel { Padding = Thickness.Empty };
        host.Controls.Add(hint);

        using var scene = HeadlessScene.Create(host, 300f, 200f);

        var shown = hint.Bounds;
        Assert.AreEqual(300f, shown.Width, 0.01f, "the docked hint takes the width it was first shown at");
        Assert.AreEqual(200f, shown.Bottom, 0.01f, "and sits against the bottom of the window");

        hint.Visible = false;
        scene.Resize(500f, 260f);

        Assert.AreEqual(shown, hint.Bounds, "a hidden control is left out of the pass, so it keeps its bounds");

        hint.Visible = true;

        Assert.AreEqual(shown, hint.Bounds, "nothing is arranged until a frame is painted");

        scene.Paint();

        Assert.AreEqual(500f, hint.Bounds.Width, 0.01f, "the pass gives the shown control the new width");
        Assert.AreEqual(260f, hint.Bounds.Bottom, 0.01f, "and docks it to the new bottom edge");
    }

    /// <summary>
    /// A stack skips an invisible child, so hiding one takes its slot out of the run and showing it
    /// puts the slot back. Both changes have to ask for a pass, or the siblings keep the positions
    /// they had around the hidden child until something else forces a pass.
    /// </summary>
    [TestMethod]
    public void HidingAndShowingAChildInAStackReclaimsAndRestoresItsSlotOnTheNextFrame()
    {
        var stack = new StackPanel
        {
            Dock = DockStyle.Fill,
            Orientation = StackOrientation.Vertical,
            Padding = Thickness.Empty,
            Border = Border.None,
        };

        var first = new Panel { Height = 20f };
        var middle = new Panel { Height = 20f };
        var last = new Panel { Height = 20f };
        stack.Controls.Add(first);
        stack.Controls.Add(middle);
        stack.Controls.Add(last);

        using var scene = HeadlessScene.Create(stack, 200f, 100f);

        Assert.AreEqual(40f, last.Bounds.Top, 0.01f, "the third row sits below the two before it");

        middle.Visible = false;

        Assert.AreEqual(40f, last.Bounds.Top, 0.01f, "nothing is arranged until a frame is painted");

        scene.Paint();

        Assert.AreEqual(20f, last.Bounds.Top, 0.01f, "the pass closes the gap the hidden row left");
        Assert.AreEqual(0f, first.Bounds.Top, 0.01f, "and leaves the row above it where it was");

        middle.Visible = true;
        scene.Paint();

        Assert.AreEqual(40f, last.Bounds.Top, 0.01f, "the pass gives the row its slot back and pushes the one below it down");
        Assert.AreEqual(20f, middle.Bounds.Top, 0.01f, "and puts the row itself back between them");
    }

    /// <summary>
    /// A virtual-DOM render writes every property it declared, so the same visibility arrives on
    /// every render. An assignment that leaves the flag where it was is not a change and must not
    /// ask for a pass.
    /// </summary>
    [TestMethod]
    public void AssigningVisibilityTheControlAlreadyHasAsksForNothing()
    {
        var hint = new Label("hint") { Dock = DockStyle.Bottom, AutoSize = true };
        var host = new Panel { Padding = Thickness.Empty };
        host.Controls.Add(hint);

        using var scene = HeadlessScene.Create(host, 300f, 200f);
        hint.Visible = false;
        scene.Paint();

        int passes = 0;
        using var subscription = UiHost.AddLayoutCompletedHandler(completed =>
        {
            if (ReferenceEquals(completed, scene.Host))
            {
                passes++;
            }
        });

        hint.Visible = false;
        scene.Paint();

        Assert.AreEqual(0, passes, "assigning the visibility the control already holds asks for no pass");
    }

    /// <summary>An auto-sized control inside an auto-sized panel inside a docked root.</summary>
    private static (HeadlessScene Scene, Panel Content) BuildAutoSizedTree(
        Control child,
        float width = 600f,
        float height = 200f)
    {
        var content = new Panel { AutoSize = true, Padding = Thickness.Empty };
        content.Controls.Add(child);

        var root = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        root.Controls.Add(content);

        return (HeadlessScene.Create(root, width, height), content);
    }
}
