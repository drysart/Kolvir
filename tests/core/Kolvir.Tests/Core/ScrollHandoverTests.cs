using SkiaSharp;
using Kolvir;
using Kolvir.Multiline;
using Kolvir.Undo;

namespace Kolvir.Tests;

/// <summary>
/// The hand-over: what a scroll says about itself, and what happens when a subscriber takes the
/// painted position so it can move it a frame later.
/// </summary>
/// <remarks>
/// <para>
/// The subscriber here is a recorder, not the animations feature: the seam has to work for anything
/// that can answer the question, and the feature is one answer rather than the definition. Every test
/// therefore drives a real container through its own input or public API and asserts the request the
/// container raised - the cause, the clamped target, and whether the paint moved.
/// </para>
/// <para>
/// A handler that declines is the important default: with one subscribed and saying no, every path
/// must land exactly where it landed before the seam existed, which is what lets the cause assertions
/// below be about the cause and nothing else.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Headless")]
public sealed class ScrollHandoverTests : HeadlessTestBase
{
    private static readonly SKColor Red = new(0xF2, 0x2F, 0x6F);
    private static readonly SKColor Blue = new(0x2F, 0x6F, 0x8F);

    // ---- The cause of every call site in the document's table, one assertion each. ----

    [TestMethod]
    public void APanelWheelReportsWheel()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Band(300f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel);

        scene.WindowBackend.SimulateMouseWheel(new SKPoint(50f, 50f), -48f);

        Assert.AreEqual(1, recorder.Count, "one wheel turn is one request");
        Assert.AreEqual(ScrollCause.Wheel, recorder.Last.Cause);
    }

    [TestMethod]
    public void AListsWheelReportsWheel()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);

        var recorder = Record(list);

        scene.WindowBackend.SimulateMouseWheel(scene.CenterOf(list), -48f);

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(ScrollCause.Wheel, recorder.Last.Cause);
    }

    [TestMethod]
    public void AListsArrowKeyReportsKey()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);
        list.Focus();

        var recorder = Record(list);

        Assert.IsTrue(scene.Host.ProcessKeyDown(Key.End), "the list should take End");

        Assert.IsTrue(recorder.Count > 0, "moving the lead row to the end scrolls it into view");
        Assert.AreEqual(ScrollCause.Key, recorder.Last.Cause, "a key that scrolls the view is Key");
        Assert.IsFalse(
            recorder.Requests.Any(request => request.Cause != ScrollCause.Key),
            "and the selection's own EnsureVisible must not report something else");
    }

    [TestMethod]
    public void AListsTypeAheadReportsKey()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);
        list.Focus();

        var recorder = Record(list);

        // From the bottom of the list, a digit lands on a row near the top, so the lead row moves
        // into view and the view has to follow it.
        list.ScrollTo(0f, 700f);
        recorder.Clear();

        scene.Host.ProcessTextInput("1");

        Assert.IsTrue(recorder.Count > 0, "typing a digit moves the lead row to the row starting with it");
        Assert.AreEqual(ScrollCause.Key, recorder.Last.Cause, "type-ahead moves the lead row, which is a key path");
    }

    [TestMethod]
    public void AVirtualListEnsureVisibleReportsProgrammatic()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);

        var recorder = Record(list);

        list.EnsureVisible(30);

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Last.Cause);
        Assert.AreEqual(
            list.VerticalOffset,
            recorder.Last.VerticalOffset,
            0.01f,
            "the request carries the already-clamped target the container assigned");
    }

    [TestMethod]
    public void AListPointerSelectionReportsProgrammatic()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);

        var recorder = Record(list);

        // A click on a row that is off screen would need a scroll; click near the bottom edge of the
        // viewport after scrolling so SelectSingle's EnsureVisible has something to do.
        list.ScrollTo(0f, 100f);
        recorder.Clear();

        var rows = list.RowsRect;
        scene.ClickAt(new SKPoint(rows.Left + 10f, rows.Bottom - 2f));

        Assert.IsTrue(recorder.Count > 0, "a click on the last visible row keeps it in view");
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Last.Cause, "a pointer selection is not the user scrolling");
    }

    [TestMethod]
    public void AListTopIndexAssignmentReportsProgrammatic()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);

        var recorder = Record(list);

        list.TopIndex = 20;

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Last.Cause, "an assignment is not an input path");
    }

    [TestMethod]
    public void AVirtualListScrollToReportsProgrammatic()
    {
        var list = new BandedList(40) { Dock = DockStyle.Fill, ItemHeight = 20f };

        using var scene = HeadlessScene.Create(list, 200f, 100f);

        var recorder = Record(list);

        list.ScrollTo(0f, 100f);
        list.ScrollBy(0f, 20f);

        Assert.AreEqual(2, recorder.Count);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Requests[0].Cause);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Requests[1].Cause);
    }

    [TestMethod]
    public void APanelScrollControlIntoViewReportsProgrammatic()
    {
        var panel = Scrolling();
        var top = Solid(Red);
        top.Bounds = new SKRect(0f, 0f, 50f, 50f);
        var bottom = Solid(Blue);
        bottom.Bounds = new SKRect(0f, 250f, 50f, 300f);
        panel.Controls.Add(top);
        panel.Controls.Add(bottom);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel);

        panel.ScrollControlIntoView(bottom);

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Last.Cause);
    }

    [TestMethod]
    public void APanelScrollToReportsProgrammatic()
    {
        // The same call an anchor restore makes, which is why the anchors need no cause of their own.
        var panel = Scrolling();
        panel.Controls.Add(new Band(300f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel);

        panel.ScrollTo(0f, 100f);
        panel.ScrollBy(0f, 20f);

        Assert.AreEqual(2, recorder.Count);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Requests[0].Cause);
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Requests[1].Cause);
    }

    [TestMethod]
    public void ATextBoxWheelReportsWheel()
    {
        using var scene = Box(Document(60), out var box);

        var recorder = Record(box);

        scene.WindowBackend.SimulateMouseWheel(scene.CenterOf(box), -48f);

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(ScrollCause.Wheel, recorder.Last.Cause);
    }

    [TestMethod]
    public void ATextBoxCaretFollowReportsCaret()
    {
        using var scene = Box(Document(60), out var box);

        var recorder = Record(box);

        box.CaretIndex = box.Text.Length;

        Assert.IsTrue(recorder.Count > 0, "the caret moved to the end, so the view has to follow it");
        Assert.AreEqual(ScrollCause.Caret, recorder.Last.Cause, "a scroll that keeps the caret on screen is the caret's");
        Assert.IsFalse(
            recorder.Requests.Any(request => request.Cause == ScrollCause.Key),
            "a text box must never claim a key scrolled it");
    }

    [TestMethod]
    public void ATextBoxPageTurnReportsCaret()
    {
        using var scene = Box(Document(60), out var box);

        var recorder = Record(box);

        scene.Key(Key.PageDown);

        Assert.IsTrue(recorder.Count > 0, "a page turn moves the caret a page and the view with it");
        Assert.AreEqual(ScrollCause.Caret, recorder.Last.Cause, "the view moved because the caret did");
        Assert.IsFalse(
            recorder.Requests.Any(request => request.Cause is ScrollCause.Key or ScrollCause.Wheel),
            "a text box's keyboard scrolling is never the view's own");
    }

    [TestMethod]
    public void ATextBoxUndoRestoreReportsProgrammatic()
    {
        using var scene = Box(Document(60), out var box, undo: true);

        var recorder = Record(box);

        box.CaretIndex = box.Text.Length;
        float bottom = box.VerticalOffset;
        Assert.IsTrue(bottom > 0f, "sixty lines do not fit the viewport");

        // Leave the caret where it is and scroll the view away from it, then edit: the entry records
        // the view it was made at, which is no longer where the caret sits.
        ((IScrollHost)box).ScrollTo(0f, 0f, ScrollCause.Programmatic);
        scene.Host.ProcessTextInput("\nlast");

        recorder.Clear();

        Assert.IsTrue(box.Undo(), "the edit should be undoable");

        Assert.IsTrue(recorder.Count > 0, "undo puts the view back where the edit was made");
        Assert.AreEqual(ScrollCause.Programmatic, recorder.Last.Cause, "a recorded position is restored by the box, not by an input");
    }

    [TestMethod]
    public void AThumbDragReportsThumb()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Band(300f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel);

        var bar = panel.VerticalScrollBar;
        Assert.IsNotNull(bar, "the content overflows, so there is a bar");

        var origin = bar!.GetPositionInHost();
        var start = new SKPoint(origin.X + bar.ThumbRect.MidX, origin.Y + bar.ThumbRect.MidY);

        scene.Host.ProcessMouseMove(start);
        scene.Host.ProcessMouseDown(start);
        scene.Host.ProcessMouseMove(new SKPoint(start.X, start.Y + 20f));
        scene.Host.ProcessMouseUp(new SKPoint(start.X, start.Y + 20f));

        Assert.IsTrue(recorder.Count > 0, "dragging the thumb scrolls the panel");
        Assert.AreEqual(ScrollCause.Thumb, recorder.Last.Cause);
        Assert.IsTrue(
            recorder.Requests.All(request => request.Cause == ScrollCause.Thumb),
            "every frame of a drag is the user's thumb, not a programmatic scroll");
    }

    [TestMethod]
    public void AnExplicitScrollToKeepsItsCause()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Band(300f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel);

        // No container produces this one: it is what a caller passes when the movement is the
        // request. Core passes it through without looking at it.
        ((IScrollHost)panel).ScrollTo(0f, 150f, ScrollCause.Explicit);

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(ScrollCause.Explicit, recorder.Last.Cause);
        Assert.AreEqual(150f, recorder.Last.VerticalOffset, 0.01f);
    }

    [TestMethod]
    public void ASingleLineBoxIsNotAScrollHost()
    {
        using var scene = Box(string.Empty, out var box, multiline: false);

        Assert.AreEqual(ScrollCause.None, ((IScrollHost)box).UserScrollCauses, "a single-line field has no scroll position");

        // And the subscription it hands out is a no-op rather than a failure, so a caller does not
        // have to know which kind of box it was given.
        using var subscription = ((IScrollHost)box).AddScrollRequestedHandler(_ => true);

        Assert.AreEqual(ScrollCause.None, ((IScrollHost)box).UserScrollCauses);
    }

    // ---- The hand-over. ----

    [TestMethod]
    public void ATakenDisplayLeavesThePaintWhereItWasUntilItIsReleased()
    {
        var top = Solid(Red);
        top.Bounds = new SKRect(0f, 0f, 50f, 50f);
        var bottom = Solid(Blue);
        bottom.Bounds = new SKRect(0f, 250f, 50f, 300f);

        var panel = Scrolling();
        panel.Controls.Add(top);
        panel.Controls.Add(bottom);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        int layouts = 0;
        using var layoutSubscription = UiHost.AddLayoutCompletedHandler(_ => layouts++);

        var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f, "the assigned offset moved and the container accepted it");
        Assert.AreEqual(0f, panel.DisplayVerticalOffset, 0.01f, "while the paint stayed where it was");
        Assert.AreEqual(Red, scene.PixelAt(25, 25), "and the top band is still what is painted");
        Assert.AreEqual(0, layouts, "a taken request raises no layout notification of its own");

        // A frame moves the paint and the bar together, which is what one instant scroll does today.
        panel.SetDisplayOffset(0f, 200f);

        Assert.AreEqual(200f, panel.DisplayVerticalOffset, 0.01f);
        Assert.AreEqual(Blue, scene.PixelAt(25, 75), "the frame is what moved the paint");
        Assert.AreEqual(200f, panel.VerticalScrollBar!.Value, 0.5f, "and the thumb followed it");

        // A release snaps the paint onto the assigned pair.
        panel.SetDisplayOffset(0f, 100f);
        Assert.AreEqual(100f, panel.DisplayVerticalOffset, 0.01f);

        panel.ReleaseDisplay();

        Assert.AreEqual(200f, panel.DisplayVerticalOffset, 0.01f, "a release snaps the display onto the target");
        Assert.AreEqual(Blue, scene.PixelAt(25, 75), "and the paint is where the target is");
    }

    [TestMethod]
    public void AReleaseLandsExactlyOnTheAssignedPairAndRaisesOneNotification()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        using var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 200f);

        // The last frame of a glide can stop a few thousandths of a pixel short of the target, and the
        // frame dedup is entitled to drop that write. The release that follows it has no next frame to
        // correct it, so it is not: it writes the assigned pair exactly and announces the settle.
        panel.SetDisplayOffset(0f, 199.995f);
        Assert.AreEqual(199.995f, panel.DisplayVerticalOffset, "the near-miss frame moved the paint");

        int layouts = 0;
        using var layoutSubscription = UiHost.AddLayoutCompletedHandler(_ => layouts++);

        panel.ReleaseDisplay();

        Assert.AreEqual(
            200f,
            panel.DisplayVerticalOffset,
            "a release lands the displayed pair exactly on the assigned one, not within a hundredth of it");
        Assert.AreEqual(panel.VerticalOffset, panel.DisplayVerticalOffset, "and the two agree bit-for-bit");
        Assert.AreEqual(-200f, content.GetPositionIn(panel).Y, "the paint followed the snap exactly");
        Assert.AreEqual(1, layouts, "and the settle raised exactly one layout-completed notification");

        // A release with nothing left to move is not a movement, so it announces nothing.
        panel.ReleaseDisplay();
        Assert.AreEqual(1, layouts, "a second release with the paint already on the target raises nothing");
    }

    [TestMethod]
    public void ADeclinedRequestSnaps()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel, take: false);

        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(1, recorder.Count);
        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f);
        Assert.AreEqual(200f, panel.DisplayVerticalOffset, 0.01f, "a decline behaves exactly as no subscriber at all");
        Assert.AreEqual(-200f, content.GetPositionIn(panel).Y, 0.01f, "the child paints at the target");
    }

    [TestMethod]
    public void ADeclineWhileTheDisplayIsHeldIsACancelThatSnaps()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 200f);
        panel.SetDisplayOffset(0f, 120f);

        Assert.AreEqual(120f, panel.DisplayVerticalOffset, 0.01f, "mid-glide");

        recorder.Take = false;
        panel.ScrollTo(0f, 150f);

        Assert.AreEqual(2, recorder.Count, "the second request is raised even though the display is held");
        Assert.AreEqual(150f, panel.VerticalOffset, 0.01f, "the target is what the caller asked for");
        Assert.AreEqual(150f, panel.DisplayVerticalOffset, 0.01f, "and a cancel snaps the paint to it in the same call");
        Assert.AreEqual(-150f, content.GetPositionIn(panel).Y, 0.01f);
    }

    [TestMethod]
    public void ASecondRequestMidGlideRetargetsRatherThanSnapping()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 150f);
        panel.SetDisplayOffset(0f, 60f);

        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(2, recorder.Count);
        Assert.AreEqual(200f, panel.VerticalOffset, 0.01f, "the assigned target is the second one");
        Assert.AreEqual(60f, panel.DisplayVerticalOffset, 0.01f, "and the paint stays where the glide put it");
        Assert.AreEqual(-60f, content.GetPositionIn(panel).Y, 0.01f, "which is where the retarget eases from");
    }

    [TestMethod]
    public void AScrollToTheAssignedOffsetStillReachesTheHandlerWhileTheDisplayIsHeld()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Band(300f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 200f);
        panel.SetDisplayOffset(0f, 80f);

        // The early return used to hide this: the target is exactly the assigned one, and ScrollTo
        // is still a request while the display is held, because it is how a caller cancels.
        recorder.Take = false;
        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(2, recorder.Count, "the same target is still raised while the display is owned");
        Assert.AreEqual(200f, panel.DisplayVerticalOffset, 0.01f, "and declining it snaps the paint");

        // With nothing held, the same repeat is the no-op it always was.
        panel.ScrollTo(0f, 200f);

        Assert.AreEqual(2, recorder.Count, "a repeat with nothing held still raises nothing");
    }

    [TestMethod]
    public void ALaterSubscriberReplacesTheEarlierOne()
    {
        var panel = Scrolling();
        panel.Controls.Add(new Band(300f));

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var first = Record(panel);
        var second = Record(panel);

        panel.ScrollTo(0f, 100f);

        Assert.AreEqual(0, first.Count, "there is one handler, and the last one installed wins");
        Assert.AreEqual(1, second.Count);
    }

    [TestMethod]
    public void ALayoutPassTakesNoDisplayAndAnAnchorRestoreLandsOnTheTarget()
    {
        var content = new Band(800f);

        var panel = Scrolling();
        panel.ScrollAnchor = new BottomScrollAnchor();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        panel.ScrollTo(0f, panel.ScrollExtent.Height);
        Assert.AreEqual(700f, panel.VerticalOffset, 0.5f, "the content is eight rows in a one-row viewport");

        var recorder = Record(panel, take: true);

        content.Bounds = new SKRect(0f, 0f, 100f, 400f);
        panel.PerformLayout();

        Assert.AreEqual(0, recorder.Count, "a layout pass hands nothing over, anchor restore included");
        Assert.AreEqual(300f, panel.VerticalOffset, 0.5f, "the anchor restore landed on the new end");
        Assert.AreEqual(
            300f,
            panel.DisplayVerticalOffset,
            0.01f,
            "and the displayed pair followed the assigned one in the same pass");
    }

    [TestMethod]
    public void ALayoutPassThatShrinksTheRangeClampsTheDisplayedPairWithASubscriberPresent()
    {
        var content = new Band(300f);

        var panel = Scrolling();
        panel.Controls.Add(content);

        using var scene = HeadlessScene.Create(panel, 200f, 100f);

        var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 200f);
        panel.SetDisplayOffset(0f, 150f);

        content.Bounds = new SKRect(0f, 0f, 100f, 150f);
        panel.PerformLayout();

        Assert.AreEqual(1, recorder.Count, "the clamp raises no request");
        Assert.AreEqual(50f, panel.VerticalOffset, 0.01f, "the assigned pair is clamped into the new range");
        Assert.AreEqual(50f, panel.DisplayVerticalOffset, 0.01f, "and the displayed pair with it");
    }

    [TestMethod]
    public void AHostDisposedMidFlightIsReleasedAndHoldsNothing()
    {
        var root = new Panel { Padding = Thickness.Empty };
        var panel = Scrolling();
        panel.Dock = DockStyle.Fill;
        panel.Controls.Add(new Band(300f));
        root.Controls.Add(panel);

        using var scene = HeadlessScene.Create(root, 200f, 100f);

        var recorder = Record(panel, take: true);

        panel.ScrollTo(0f, 200f);
        panel.SetDisplayOffset(0f, 80f);

        Assert.AreEqual(80f, panel.DisplayVerticalOffset, 0.01f, "mid-flight");

        int released = 0;
        panel.AddDisposingHandler(_ =>
        {
            released++;
            panel.ReleaseDisplay();
        });

        panel.Dispose();

        Assert.AreEqual(1, released, "the holder is told the host is going away");
        Assert.AreEqual(
            panel.VerticalOffset,
            panel.DisplayVerticalOffset,
            0.01f,
            "and the release left the paint on the target, with nothing owned");
        Assert.AreEqual(1, recorder.Count, "and no frame arrived after the release");
    }

    // ---- Helpers. ----

    private static Recorder Record(IScrollHost host, bool take = false)
    {
        var recorder = new Recorder { Take = take };
        recorder.Subscription = host.AddScrollRequestedHandler(recorder.Handle);
        return recorder;
    }

    /// <summary>A stand-in for whatever subscribes: it records every request and answers as told.</summary>
    private sealed class Recorder : IDisposable
    {
        private readonly List<ScrollRequest> _requests = [];

        public IDisposable? Subscription { get; set; }

        /// <summary>Whether the handler claims the display.</summary>
        public bool Take { get; set; }

        public IReadOnlyList<ScrollRequest> Requests => _requests;

        public int Count => _requests.Count;

        public ScrollRequest Last => _requests[^1];

        public void Clear() => _requests.Clear();

        public bool Handle(ScrollRequest request)
        {
            _requests.Add(request);
            return Take;
        }

        public void Dispose() => Subscription?.Dispose();
    }

    private static Panel Scrolling() => new()
    {
        Padding = Thickness.Empty,
        VerticalScroll = ScrollStyle.Automatic,
    };

    private static Control Solid(SKColor color) => new()
    {
        BackColor = color,
    };

    private static string Document(int lines) =>
        string.Join('\n', Enumerable.Range(1, lines).Select(line => $"line {line} of a long document"));

    /// <summary>One focused multi-line field filling a window too short to show the whole document.</summary>
    private static HeadlessScene Box(string text, out TextBox box, bool multiline = true, bool undo = false)
    {
        box = new TextBox(text) { Dock = DockStyle.Fill };

        if (multiline)
        {
            box.Multiline = true;
        }

        box.UndoEnabled = undo;

        var scene = HeadlessScene.Create(box, 320f, 60f);
        box.Focus();
        return scene;
    }

    /// <summary>A band as wide as the content area and as tall as it was built.</summary>
    private sealed class Band : Control
    {
        public Band(float height) => Bounds = new SKRect(0f, 0f, 100f, height);
    }

    /// <summary>A list whose rows are all one height, so a row can be named by its index.</summary>
    private sealed class BandedList : VirtualList
    {
        private readonly int _count;

        public BandedList(int count) => _count = count;

        public override int ItemCount => _count;

        public override string GetItemText(int index) => index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public override object? GetItem(int index) => index;

        protected override float MeasureItemWidth() => 100f;

        protected override void OnDrawItem(SKCanvas canvas, int index, SKRect bounds, DrawItemState state, SKColor textColor) =>
            Painter.Fill(canvas, bounds, new SKColor((byte)(32 + (index * 6)), 0, 0));
    }
}
