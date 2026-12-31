using Kolvir;

namespace Kolvir.Tests;

[TestClass]
[TestCategory("Headless")]
public sealed class ToolTipExtensionsTests
{
    [TestMethod]
    public void AWindowCreatesItsToolTipOnFirstReadAndKeepsIt()
    {
        using var scene = HeadlessScene.Create();

        var first = scene.Window.ToolTip;
        var second = scene.Window.ToolTip;

        Assert.IsNotNull(first);
        Assert.AreSame(first, second);
    }

    [TestMethod]
    public void DisposingAWindowDisposesItsToolTip()
    {
        using var scene = HeadlessScene.Create();
        var toolTip = scene.Window.ToolTip;

        scene.Window.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => toolTip.SetToolTip(new Button(), "A tip"));
    }

    [TestMethod]
    public void ToolTipTextAppliesUpdatesAndClearsOnTheWindowsToolTip()
    {
        var button = new Button("Go");
        using var scene = HeadlessScene.Create(button);

        Assert.IsNull(button.ToolTipText, "the text starts unset");
        Assert.IsNull(scene.Window.ToolTip.GetToolTip(button), "and the window has no tip for it");

        button.ToolTipText = "A tip";
        Assert.AreEqual("A tip", button.ToolTipText);
        Assert.AreEqual("A tip", scene.Window.ToolTip.GetToolTip(button));

        button.ToolTipText = "Another tip";
        Assert.AreEqual("Another tip", button.ToolTipText);
        Assert.AreEqual("Another tip", scene.Window.ToolTip.GetToolTip(button));

        button.ToolTipText = null;
        Assert.IsNull(button.ToolTipText);
        Assert.IsNull(scene.Window.ToolTip.GetToolTip(button));
    }

    [TestMethod]
    public void ToolTipTextSetBeforeJoiningAWindowIsAppliedWhenItDoes()
    {
        var button = new Button("Go") { ToolTipText = "A tip" };

        using var scene = HeadlessScene.Create(button);

        Assert.AreEqual("A tip", scene.Window.ToolTip.GetToolTip(button));

        scene.Window.Content = null;
        Assert.IsNull(scene.Window.ToolTip.GetToolTip(button), "leaving the window removes the tip");
    }

    [TestMethod]
    public void ToolTipTextFollowsAControlInAndOutOfAWindow()
    {
        var button = new Button("Go") { ToolTipText = "A tip" };
        var panel = new Panel();
        panel.Controls.Add(button);

        using var scene = HeadlessScene.Create(panel);

        Assert.AreEqual("A tip", scene.Window.ToolTip.GetToolTip(button));

        panel.Controls.Remove(button);
        Assert.IsNull(scene.Window.ToolTip.GetToolTip(button), "the tip goes with the control");

        panel.Controls.Add(button);
        Assert.AreEqual("A tip", scene.Window.ToolTip.GetToolTip(button), "and comes back with it");
    }
}
