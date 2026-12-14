using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// Every control raises <see cref="Control.AddClickHandler"/> for a press and release that make a
/// click, not only the ones whose job is a button, so a node generator that offers a <c>Click</c> on
/// a tab or a card is not offering something that silently does nothing.
/// </summary>
/// <remarks>
/// The host decides whether the gesture qualifies, because it is what knows the press a release
/// belongs to and how far the pointer travelled: the platform counts the presses (its own double
/// click time and area), the host drops the count when the release came back somewhere else, and the
/// control only says whether the two points were in the part of it that acts.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class ClickGestureTests : HeadlessTestBase
{
    /// <summary>A panel is not a button, and clicks all the same.</summary>
    [TestMethod]
    public void APlainPanelRaisesAClickForAPressAndReleaseOnIt()
    {
        using var panel = new Panel();
        panel.BackColor = new SKColor(0x20, 0x20, 0x20);
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        int clicks = 0;
        panel.AddClickHandler(_ => clicks++);

        scene.ClickAt(new SKPoint(50f, 50f));

        Assert.AreEqual(1, clicks, "a press and its release on the same control is a click on it");
    }

    /// <summary>
    /// A release that came back somewhere far from the press is the end of a drag, not a click - the
    /// drag threshold is what tells the two apart, so a scrollbar thumb or a splitter does not click.
    /// </summary>
    [TestMethod]
    public void APressThePointerDraggedAwayFromRaisesNoClick()
    {
        using var panel = new Panel();
        panel.BackColor = new SKColor(0x20, 0x20, 0x20);
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        int clicks = 0;
        panel.AddClickHandler(_ => clicks++);

        var pressed = new SKPoint(20f, 50f);
        scene.Host.ProcessMouseMove(pressed);
        scene.Host.ProcessMouseDown(pressed, MouseButtons.Left, Modifiers.None);
        scene.Host.ProcessMouseMove(new SKPoint(70f, 50f));
        scene.Host.ProcessMouseUp(new SKPoint(70f, 50f), MouseButtons.Left, Modifiers.None);

        Assert.AreEqual(0, clicks, "the pointer travelled, so the release completed a drag");
    }

    /// <summary>The threshold is a distance, so a wobble inside it is still the click it started as.</summary>
    [TestMethod]
    public void APressThePointerBarelyMovedFromStillClicks()
    {
        using var panel = new Panel();
        panel.BackColor = new SKColor(0x20, 0x20, 0x20);
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        int clicks = 0;
        panel.AddClickHandler(_ => clicks++);

        var pressed = new SKPoint(50f, 50f);
        scene.Host.ProcessMouseMove(pressed);
        scene.Host.ProcessMouseDown(pressed, MouseButtons.Left, Modifiers.None);
        scene.Host.ProcessMouseUp(new SKPoint(51f, 52f), MouseButtons.Left, Modifiers.None);

        Assert.AreEqual(1, clicks, "a hand is not steady, and a click is still a click");
    }

    /// <summary>
    /// A press inside the control and a release just outside it is no click, however little the
    /// pointer travelled: the gesture has to be the control's at both ends.
    /// </summary>
    [TestMethod]
    public void AReleaseJustOutsideTheControlRaisesNoClick()
    {
        using var panel = new Panel();
        panel.BackColor = new SKColor(0x20, 0x20, 0x20);
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        int clicks = 0;
        panel.AddClickHandler(_ => clicks++);

        var pressed = new SKPoint(50f, 99f);
        scene.Host.ProcessMouseMove(pressed);
        scene.Host.ProcessMouseDown(pressed, MouseButtons.Left, Modifiers.None);
        scene.Host.ProcessMouseUp(new SKPoint(50f, 102f), MouseButtons.Left, Modifiers.None);

        Assert.AreEqual(0, clicks, "the release left the control, so it is not a click on it");
    }

    /// <summary>
    /// A second press the platform counted as the second of a pair raises the click again and then
    /// the double click, so a control can act on each without watching the clock itself.
    /// </summary>
    [TestMethod]
    public void ASecondClickOfAPairRaisesTheClickAndThenTheDoubleClick()
    {
        using var panel = new Panel();
        panel.BackColor = new SKColor(0x20, 0x20, 0x20);
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        int clicks = 0;
        int doubleClicks = 0;
        panel.AddClickHandler(_ => clicks++);
        panel.AddDoubleClickHandler(_ => doubleClicks++);

        var point = new SKPoint(50f, 50f);
        scene.ClickAt(point);
        scene.ClickAt(point, clickCount: 2);

        Assert.AreEqual(2, clicks, "a double click is two clicks");
        Assert.AreEqual(1, doubleClicks, "and one of them completed the pair");
    }

    /// <summary>
    /// A gesture that was abandoned - the control threw the press away, as a button does when the
    /// pointer leaves it - raises nothing even if the pointer finds its way back before the button
    /// comes up.
    /// </summary>
    [TestMethod]
    public void APressTheControlThrewAwayRaisesNoClickWhenThePointerReturns()
    {
        using var panel = new CancellingPanel();
        panel.BackColor = new SKColor(0x20, 0x20, 0x20);
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        int clicks = 0;
        panel.AddClickHandler(_ => clicks++);

        var pressed = new SKPoint(50f, 50f);
        scene.Host.ProcessMouseMove(pressed);
        scene.Host.ProcessMouseDown(pressed, MouseButtons.Left, Modifiers.None);

        panel.Cancel();

        scene.Host.ProcessMouseUp(pressed, MouseButtons.Left, Modifiers.None);

        Assert.AreEqual(0, clicks, "the press no longer means a click, whatever the release point");
    }

    /// <summary>
    /// A button raises one click per press, and only one: the gesture is the whole of what a button's
    /// click is, so nothing raises it a second time behind the gesture's back.
    /// </summary>
    [TestMethod]
    public void AButtonRaisesOneClickForOnePress()
    {
        var button = new Button("Save") { Dock = DockStyle.Top };

        using var scene = HeadlessScene.Create(button, 100f, 40f);

        int clicks = 0;
        button.AddClickHandler(_ => clicks++);

        scene.Click(button);

        Assert.AreEqual(1, clicks);
    }

    /// <summary>
    /// A toggle applies its state change through the same click, so a press that turns into a drag
    /// changes nothing - the release never became a click.
    /// </summary>
    [TestMethod]
    public void AToggleChangesNoStateForAPressThatWasDragged()
    {
        var toggle = new CheckBox("Enabled") { Dock = DockStyle.Top };

        using var scene = HeadlessScene.Create(toggle, 200f, 40f);

        var pressed = new SKPoint(20f, 20f);
        scene.Host.ProcessMouseMove(pressed);
        scene.Host.ProcessMouseDown(pressed, MouseButtons.Left, Modifiers.None);
        scene.Host.ProcessMouseUp(new SKPoint(180f, 20f), MouseButtons.Left, Modifiers.None);

        Assert.AreEqual(CheckState.Unchecked, toggle.CheckState, "a drag is not an activation");

        scene.Click(toggle);

        Assert.AreEqual(CheckState.Checked, toggle.CheckState, "and one press of the control is");
    }

    /// <summary>
    /// The click belongs to the control that was pressed, so an inert child painted over it cannot
    /// swallow it: a tab whose glyph is decoration says so with <see cref="Control.Inert"/>.
    /// </summary>
    [TestMethod]
    public void AClicksInertChildDoesNotTakeTheClickFromItsParent()
    {
        using var tab = new Panel();
        tab.BackColor = new SKColor(0x20, 0x20, 0x20);
        var glyph = new Panel { Inert = true, Dock = DockStyle.Fill };
        tab.Controls.Add(glyph);

        using var scene = HeadlessScene.Create(tab, 100f, 100f);

        int clicks = 0;
        tab.AddClickHandler(_ => clicks++);

        scene.ClickAt(new SKPoint(50f, 50f));

        Assert.AreEqual(1, clicks, "the press reached the container behind the decoration");
    }

    /// <summary>A panel that shows what a control does with <see cref="Control.CancelClick"/>.</summary>
    private sealed class CancellingPanel : Panel
    {
        public void Cancel() => CancelClick();
    }
}
