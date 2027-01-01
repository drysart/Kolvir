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
        panel.AddClickHandler((_, _) => clicks++);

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
        panel.AddClickHandler((_, _) => clicks++);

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
        panel.AddClickHandler((_, _) => clicks++);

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
        panel.AddClickHandler((_, _) => clicks++);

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
        panel.AddClickHandler((_, _) => clicks++);
        panel.AddDoubleClickHandler((_, _) => doubleClicks++);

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
        panel.AddClickHandler((_, _) => clicks++);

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
        button.AddClickHandler((_, _) => clicks++);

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
        tab.AddClickHandler((_, _) => clicks++);

        scene.ClickAt(new SKPoint(50f, 50f));

        Assert.AreEqual(1, clicks, "the press reached the container behind the decoration");
    }

    /// <summary>
    /// Click, double click and the press/release around them carry the pointer in the control's own
    /// coordinates, the button and modifiers, and the held-button set.
    /// </summary>
    [TestMethod]
    public void AClickCarriesThePointerButtonAndModifiersInTheControlsOwnCoordinates()
    {
        var child = new Panel { Bounds = new SKRect(40f, 30f, 140f, 90f), Padding = Thickness.Empty };
        var root = new Panel { Padding = Thickness.Empty };
        root.Controls.Add(child);
        using var scene = HeadlessScene.Create(root, 200f, 120f);

        MouseEventArgs? down = null;
        MouseEventArgs? up = null;
        MouseEventArgs? click = null;
        child.AddMouseDownHandler((_, e) => down = e);
        child.AddMouseUpHandler((_, e) => up = e);
        child.AddClickHandler((_, e) => click = e);

        var point = new SKPoint(60f, 50f);
        var modifiers = Modifiers.Shift | Modifiers.Control;
        scene.Host.ProcessMouseMove(point, modifiers);
        scene.Host.ProcessMouseDown(point, MouseButtons.Left, modifiers);
        scene.Host.ProcessMouseUp(point, MouseButtons.Left, modifiers);

        Assert.IsNotNull(down);
        Assert.IsNotNull(up);
        Assert.IsNotNull(click);

        Assert.AreEqual(20f, down.Location.X, 0.01f);
        Assert.AreEqual(20f, down.Location.Y, 0.01f);
        Assert.AreEqual(MouseButtons.Left, down.Button);
        Assert.AreEqual(MouseButtons.Left, down.Buttons);
        Assert.AreEqual(modifiers, down.Modifiers);

        Assert.AreEqual(20f, up.Location.X, 0.01f);
        Assert.AreEqual(20f, up.Location.Y, 0.01f);
        Assert.AreEqual(MouseButtons.Left, up.Button);
        Assert.AreEqual(MouseButtons.None, up.Buttons, "the released button is no longer held");
        Assert.AreEqual(modifiers, up.Modifiers);

        Assert.AreSame(child, click.Target);
        Assert.AreEqual(20f, click.Location.X, 0.01f);
        Assert.AreEqual(20f, click.Location.Y, 0.01f);
        Assert.AreEqual(MouseButtons.Left, click.Button);
        Assert.AreEqual(modifiers, click.Modifiers);
        Assert.AreEqual(1, click.ClickCount);
    }

    /// <summary>The double click receives the same pointer details, with the count that made it one.</summary>
    [TestMethod]
    public void ADoubleClickCarriesThePointerDetailsAndClickCount()
    {
        using var panel = new Panel { Padding = Thickness.Empty };
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        MouseEventArgs? click = null;
        MouseEventArgs? doubleClick = null;
        panel.AddClickHandler((_, e) => click = e);
        panel.AddDoubleClickHandler((_, e) => doubleClick = e);

        var point = new SKPoint(30f, 40f);
        scene.Host.ProcessMouseMove(point);
        scene.Host.ProcessMouseDown(point, MouseButtons.Left, Modifiers.Alt, clickCount: 2);
        scene.Host.ProcessMouseUp(point, MouseButtons.Left, Modifiers.Alt);

        Assert.IsNotNull(click);
        Assert.IsNotNull(doubleClick);
        Assert.AreEqual(2, click.ClickCount);
        Assert.AreEqual(2, doubleClick.ClickCount);
        Assert.AreEqual(point.X, doubleClick.Location.X, 0.01f);
        Assert.AreEqual(point.Y, doubleClick.Location.Y, 0.01f);
        Assert.AreEqual(MouseButtons.Left, doubleClick.Button);
        Assert.AreEqual(Modifiers.Alt, doubleClick.Modifiers);
        Assert.AreSame(panel, doubleClick.Target);
    }

    /// <summary>
    /// A non-left button down and up carry their own button in the event data, and release clears it.
    /// A right-click also completes the click gesture and names the right button.
    /// </summary>
    [TestMethod]
    public void ARightButtonPressAndReleaseCarryTheButtonAndRaiseTheClick()
    {
        using var panel = new Panel { Padding = Thickness.Empty };
        using var scene = HeadlessScene.Create(panel, 100f, 100f);

        MouseEventArgs? down = null;
        MouseEventArgs? up = null;
        MouseEventArgs? click = null;
        panel.AddMouseDownHandler((_, e) => down = e);
        panel.AddMouseUpHandler((_, e) => up = e);
        panel.AddClickHandler((_, e) => click = e);

        var point = new SKPoint(25f, 35f);
        scene.Host.ProcessMouseMove(point);
        scene.Host.ProcessMouseDown(point, MouseButtons.Right, Modifiers.Alt);
        scene.Host.ProcessMouseUp(point, MouseButtons.Right, Modifiers.Alt);

        Assert.IsNotNull(down);
        Assert.IsNotNull(up);
        Assert.IsNotNull(click);
        Assert.AreEqual(MouseButtons.Right, down.Button);
        Assert.AreEqual(MouseButtons.Right, down.Buttons);
        Assert.AreEqual(MouseButtons.Right, up.Button);
        Assert.AreEqual(MouseButtons.None, up.Buttons);
        Assert.AreEqual(MouseButtons.Right, click.Button);
        Assert.AreEqual(MouseButtons.None, click.Buttons);
        Assert.AreEqual(Modifiers.Alt, click.Modifiers);
        Assert.AreEqual(1, click.ClickCount);
    }

    /// <summary>A keyboard activation still supplies event data, with no pointer button involved.</summary>
    [TestMethod]
    public void AKeyboardClickReceivesEmptyPointerDataAimedAtTheControl()
    {
        var button = new Button("Go") { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(button, 200f, 80f);

        MouseEventArgs? click = null;
        button.AddClickHandler((_, e) => click = e);
        button.Focus();

        scene.TypeKey(Key.Space);

        Assert.IsNotNull(click);
        Assert.AreSame(button, click.Target);
        Assert.AreEqual(SKPoint.Empty, click.Location);
        Assert.AreEqual(MouseButtons.None, click.Button);
        Assert.AreEqual(MouseButtons.None, click.Buttons);
    }

    /// <summary>A panel that shows what a control does with <see cref="Control.CancelClick"/>.</summary>
    private sealed class CancellingPanel : Panel
    {
        public void Cancel() => CancelClick();
    }
}
