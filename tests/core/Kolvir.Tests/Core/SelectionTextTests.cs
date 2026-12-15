using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// What a control contributes to the clipboard for a selection slice, and how an
/// <see cref="Control.AddSelectionTextHandler"/> handler can supply that text without subclassing
/// the control to override <see cref="Control.GetSelectionText"/>.
/// </summary>
[TestClass]
[TestCategory("Core")]
public sealed class SelectionTextTests : HeadlessTestBase
{
    [TestMethod]
    public void AControlWithoutTextCanSupplySelectionTextThroughAHandler()
    {
        using var control = new Control { SelectionStyle = SelectionStyle.Whole };

        control.AddSelectionTextHandler((sender, args) =>
        {
            Assert.AreSame(control, sender);
            Assert.AreEqual(0, args.Start);
            Assert.AreEqual(1, args.Length);
            Assert.AreEqual(string.Empty, args.Text, "the control has no Text to start from");
            args.Text = "copied by handler";
        });

        Assert.AreEqual("copied by handler", control.GetSelectionText(0, 1));
    }

    [TestMethod]
    public void AHandlerSeesTheDefaultSliceAndCanTransformIt()
    {
        using var control = new Control
        {
            Text = "abcdef",
            SelectionStyle = SelectionStyle.Partial,
        };

        int seenStart = -1;
        int seenLength = -1;
        string? seenText = null;

        control.AddSelectionTextHandler((_, args) =>
        {
            seenStart = args.Start;
            seenLength = args.Length;
            seenText = args.Text;
            args.Text = args.Text.ToUpperInvariant();
        });

        Assert.AreEqual("CDE", control.GetSelectionText(2, 3));
        Assert.AreEqual(2, seenStart);
        Assert.AreEqual(3, seenLength);
        Assert.AreEqual("cde", seenText, "the handler starts with the control's own slice");
    }

    [TestMethod]
    public void RemovingTheHandlerRestoresTheControlsOwnText()
    {
        using var control = new Control
        {
            Text = "abcdef",
            SelectionStyle = SelectionStyle.Partial,
        };

        Action<object, SelectionTextEventArgs> handler = (_, args) => args.Text = "custom";

        using (control.AddSelectionTextHandler(handler))
        {
            Assert.AreEqual("custom", control.GetSelectionText(1, 2));
        }

        Assert.AreEqual("bc", control.GetSelectionText(1, 2), "disposing the token removes the handler");

        control.AddSelectionTextHandler(handler);
        control.RemoveSelectionTextHandler(handler);
        Assert.AreEqual("bc", control.GetSelectionText(1, 2), "explicit removal removes it too");
    }

    [TestMethod]
    public void HandlersRunInOrderAndSeeThePreviousText()
    {
        using var control = new Control { Text = "base", SelectionStyle = SelectionStyle.Whole };
        var seen = new List<string>();

        control.AddSelectionTextHandler((_, args) =>
        {
            seen.Add(args.Text);
            args.Text += "-one";
        });
        control.AddSelectionTextHandler((_, args) =>
        {
            seen.Add(args.Text);
            args.Text += "-two";
        });

        Assert.AreEqual("base-one-two", control.GetSelectionText(0, 1));
        CollectionAssert.AreEqual(new[] { "base", "base-one" }, seen);
    }

    [TestMethod]
    public void AHandlerCanContributeNothing()
    {
        using var control = new Control { Text = "hidden", SelectionStyle = SelectionStyle.Whole };
        control.AddSelectionTextHandler((_, args) => args.Text = string.Empty);

        Assert.AreEqual(string.Empty, control.GetSelectionText(0, 1));
    }

    [TestMethod]
    public void TheHostCopyUsesTheTextASelectionTextHandlerSupplied()
    {
        Clipboard.Current = null!;

        var control = new Control
        {
            Text = "original",
            Dock = DockStyle.Fill,
            Selectable = true,
            SelectionStyle = SelectionStyle.Whole,
        };
        control.AddSelectionTextHandler((_, args) => args.Text = "from handler");

        using var scene = HeadlessScene.Create(control, 200f, 80f);
        scene.Host.Selection.Begin(new SelectionPosition(control, 0f), new SelectionPosition(control, 1f));

        Assert.IsTrue(scene.Host.CopySelection(), "the host copy should find the selected control");
        Assert.AreEqual("from handler", Clipboard.GetText(), "the host copies the handler's text");
    }

    [TestMethod]
    public void AddingOrRemovingANullHandlerIsRefused()
    {
        using var control = new Control();

        Assert.ThrowsExactly<ArgumentNullException>(() => control.AddSelectionTextHandler(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => control.RemoveSelectionTextHandler(null!));
    }
}
