using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// How a multi-control selection joins its copy pieces: inline controls concatenate, while a
/// <see cref="SelectionStyle.Block"/> control separates from its adjacent selected controls with
/// the selection separator.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class SelectionJoinTests : HeadlessTestBase
{
    [TestMethod]
    public void InlineControlsConcatenateWithoutSeparator()
    {
        var (scene, controls) = CreateWholeControls("Hello", " world", "!");
        using (scene)
        {
            SelectAll(scene, controls);

            Assert.AreEqual(
                "Hello world!",
                scene.Host.Selection.GetText(),
                "inline controls are not separated automatically");
            Assert.IsFalse(
                controls[0].SelectionStyle.HasFlag(SelectionStyle.Block),
                "the default style is inline");
        }
    }

    [TestMethod]
    public void ABlockControlSeparatesFromInlineNeighboursOnBothSides()
    {
        var (scene, controls) = CreateWholeControls(
            ("A", SelectionStyle.Inline),
            ("B", SelectionStyle.Block),
            ("C", SelectionStyle.Inline));
        using (scene)
        {
            SelectAll(scene, controls);

            Assert.AreEqual("A\nB\nC", scene.Host.Selection.GetText());
        }
    }

    [TestMethod]
    public void AdjacentBlockControlsHaveASingleSeparatorBetweenThem()
    {
        var (scene, controls) = CreateWholeControls(
            ("One", SelectionStyle.Block),
            ("Two", SelectionStyle.Block),
            ("Three", SelectionStyle.Block));
        using (scene)
        {
            SelectAll(scene, controls);

            Assert.AreEqual(
                "One\nTwo\nThree",
                scene.Host.Selection.GetText(),
                "two blocks must not each contribute their own newline to the same boundary");
        }
    }

    [TestMethod]
    public void ABlockControlAtTheSelectionEdgeHasNoLeadingOrTrailingSeparator()
    {
        var (scene, controls) = CreateWholeControls(("Only", SelectionStyle.Block));
        using (scene)
        {
            SelectAll(scene, controls);

            Assert.AreEqual("Only", scene.Host.Selection.GetText());
        }
    }

    [TestMethod]
    public void PartialBlockControlsStillSelectByCharacterAndJoinAsBlocks()
    {
        var panel = new Panel { Dock = DockStyle.Fill };
        var one = new Control
        {
            Text = "abcd",
            Dock = DockStyle.Top,
            Selectable = true,
            SelectionStyle = SelectionStyle.Partial | SelectionStyle.Block,
        };
        var two = new Control
        {
            Text = "efgh",
            Dock = DockStyle.Top,
            Selectable = true,
            SelectionStyle = SelectionStyle.Partial | SelectionStyle.Block,
        };
        panel.Controls.Add(one);
        panel.Controls.Add(two);

        using var scene = HeadlessScene.Create(panel, 300f, 200f);
        Assert.AreEqual(4, one.SelectionUnitCount, "the Partial flag still selects by character");
        Assert.AreEqual(4, two.SelectionUnitCount);

        scene.Host.Selection.Begin(new SelectionPosition(one, 1f), new SelectionPosition(two, 3f));

        Assert.AreEqual(2, scene.Host.Selection.Ranges.Count);
        Assert.AreEqual("bcd\nefg", scene.Host.Selection.GetText());
    }

    [TestMethod]
    public void BlockBoundariesUseTheSeparatorForBothPlainTextAndHtml()
    {
        var (scene, controls) = CreateWholeControls(
            ("A", SelectionStyle.Inline),
            ("B", SelectionStyle.Block),
            ("C", SelectionStyle.Block),
            ("D", SelectionStyle.Inline));
        using (scene)
        {
            SelectAll(scene, controls);

            Assert.AreEqual("A | B | C | D", scene.Host.Selection.GetText(" | "));
            Assert.AreEqual("A<br>B<br>C<br>D", scene.Host.Selection.GetHtml());
        }
    }

    private static (HeadlessScene Scene, Control[] Controls) CreateWholeControls(
        params (string Text, SelectionStyle Style)[] specs)
    {
        var panel = new Panel { Dock = DockStyle.Fill };
        var controls = new Control[specs.Length];

        for (int i = 0; i < specs.Length; i++)
        {
            controls[i] = new Control
            {
                Text = specs[i].Text,
                Dock = DockStyle.Top,
                Selectable = true,
                SelectionStyle = specs[i].Style,
            };
            panel.Controls.Add(controls[i]);
        }

        return (HeadlessScene.Create(panel, 300f, 200f), controls);
    }

    private static (HeadlessScene Scene, Control[] Controls) CreateWholeControls(params string[] texts)
    {
        var specs = new (string Text, SelectionStyle Style)[texts.Length];
        for (int i = 0; i < texts.Length; i++)
        {
            specs[i] = (texts[i], SelectionStyle.Whole | SelectionStyle.Inline);
        }

        return CreateWholeControls(specs);
    }

    private static void SelectAll(HeadlessScene scene, Control[] controls)
    {
        scene.Host.Selection.Begin(
            new SelectionPosition(controls[0], 0f),
            new SelectionPosition(controls[^1], 1f));
    }
}
