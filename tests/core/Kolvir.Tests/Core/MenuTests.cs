using SkiaSharp;
using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The portable menu model: the rows a context menu holds, mnemonics, shortcuts, submenus, and what
/// a click on a row does.
/// </summary>
/// <remarks>
/// The presenter and the popup that draws a menu are a platform seam; what an application actually
/// builds and hands to that seam is this model, and it is the part with rules worth pinning.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class MenuTests : HeadlessTestBase
{
    [TestMethod]
    public void AContextMenuKeepsItsRowsInOrderAndSpellsASeparator()
    {
        var menu = new ContextMenu()
            .Add("Cut")
            .AddSeparator()
            .Add("Paste");

        Assert.AreEqual(3, menu.Items.Count);
        Assert.AreEqual("Cut", menu.Items[0].Text);
        Assert.IsTrue(menu.Items[1].IsSeparator, "the middle row is a separator");
        Assert.AreEqual("Paste", menu.Items[2].Text);
        Assert.IsFalse(menu.IsEmpty);
    }

    [TestMethod]
    public void InvokingARowRunsItsCommandOnce()
    {
        int runs = 0;
        var menu = new ContextMenu().Add("Delete", () => runs++);

        Assert.IsTrue(menu.Items[0].Invoke());
        Assert.AreEqual(1, runs);

        // A row that is switched off must not run anything, which is what a disabled menu row does.
        menu.Items[0].Enabled = false;
        Assert.IsFalse(menu.Items[0].Invoke());
        Assert.AreEqual(1, runs, "a disabled row should swallow the click");
    }

    [TestMethod]
    public void ARowWithSubItemsIsASubmenu()
    {
        var parent = new MenuItem("&Theme");
        parent.SubItems.Add(new MenuItem("&Dark"));
        parent.SubItems.Add(new MenuItem("&Light"));

        Assert.IsTrue(parent.HasSubMenu);
        Assert.AreEqual(2, parent.SubItems.Count);

        var leaf = new MenuItem("&Dark");
        Assert.IsFalse(leaf.HasSubMenu, "a plain row is not a submenu");
    }

    [TestMethod]
    public void AMnemonicIsTheAmpersandFollowedCharacter()
    {
        var item = new MenuItem("&Save");

        Assert.AreEqual('S', item.Mnemonic);
        Assert.AreEqual("Save", item.DisplayText, "the display text drops the ampersand");
    }

    [TestMethod]
    public void AShortcutRendersItsDisplayText()
    {
        var item = new MenuItem("&Save") { Shortcut = new Shortcut(Key.S, Modifiers.Control) };

        string expected = OperatingSystem.IsMacOS() ? "Cmd+S" : "Ctrl+S";
        Assert.AreEqual(expected, item.ShortcutDisplayText, "the accelerator modifier is spelled per platform");

        item.ShortcutText = "F5";
        Assert.AreEqual("F5", item.ShortcutDisplayText, "explicit text wins over the shortcut");
    }

    [TestMethod]
    public void AShortcutRequiresAKeyAndAModifier()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new Shortcut(Key.None));
        Assert.ThrowsExactly<ArgumentException>(() => new Shortcut(Key.A, Modifiers.None));
    }

    [TestMethod]
    public void InsertingPutsARowAtTheRequestedPosition()
    {
        var menu = new ContextMenu().Add("First").Add("Third");

        menu.Insert(1, new MenuItem("Second"));

        Assert.AreEqual("Second", menu.Items[1].Text);
        Assert.AreEqual(3, menu.Items.Count);

        menu.Clear();
        Assert.AreEqual(0, menu.Items.Count);
        Assert.IsTrue(menu.IsEmpty);
    }

    [TestMethod]
    public void AContextMenuOpeningHandlerSeesTheControlsMenuAndCanReplaceIt()
    {
        var button = new Button("Go") { Dock = DockStyle.Fill };
        button.ContextMenu = new ContextMenu().Add("Own row");

        using var scene = HeadlessScene.Create(button, 200f, 80f);
        ContextMenu? seen = null;
        ContextMenu? replacement = null;
        ContextMenuEventArgs? captured = null;

        using (button.AddContextMenuOpeningHandler(args =>
        {
            captured = args;
            seen = args.Menu;
            replacement = new ContextMenu().Add("Replaced");
            args.Menu = replacement;
        }))
        {
            scene.Host.ProcessContextMenu(new SKPoint(20f, 20f));
        }

        Assert.IsNotNull(seen, "the control's own menu should reach the handler");
        Assert.AreEqual("Own row", seen!.Items[0].Text);
        Assert.IsNotNull(captured);
        Assert.AreSame(replacement, captured!.Menu, "the handler's replacement is what the presenter shows");
    }

    [TestMethod]
    public void AContextMenuAsksTheControlFirstEvenWhenASelectionExists()
    {
        Clipboard.Current = null!;

        var label = new Label { Text = "One", Dock = DockStyle.Fill, Selectable = true };
        using var scene = HeadlessScene.Create(label, 200f, 80f);

        var host = scene.Host;
        host.Selection.Begin(new SelectionPosition(label, 0f), new SelectionPosition(label, 1f));
        Assert.IsFalse(host.Selection.IsEmpty, "the selection's Copy menu is a candidate here");

        var order = new List<string>();
        var presenter = new RecordingPresenter();

        try
        {
            using (label.AddContextMenuOpeningHandler(args =>
            {
                order.Add("control");
                args.Menu = new ContextMenu().Add("From the control");
            }))
            using (host.AddContextMenuOpeningHandler((_, _) => order.Add("application")))
            {
                Assert.IsTrue(host.ProcessContextMenu(scene.CenterOf(label)), "the control's menu is shown");
            }
        }
        finally
        {
            presenter.Dispose();
        }

        CollectionAssert.AreEqual(new[] { "control" }, order, "the control's turn ends the chain");
        Assert.AreEqual("From the control", presenter.Shown!.Items[0].Text);
    }

    [TestMethod]
    public void AContextMenuFallsToTheApplicationWhenTheControlHasNothing()
    {
        Clipboard.Current = null!;

        var label = new Label { Text = "One", Dock = DockStyle.Fill, Selectable = true };
        using var scene = HeadlessScene.Create(label, 200f, 80f);

        var host = scene.Host;
        host.Selection.Begin(new SelectionPosition(label, 0f), new SelectionPosition(label, 1f));

        ContextMenu? seenByApplication = null;
        var presenter = new RecordingPresenter();

        try
        {
            using (host.AddContextMenuOpeningHandler((_, args) =>
            {
                seenByApplication = args.Menu;
                args.Menu = new ContextMenu().Add("From the application");
            }))
            {
                Assert.IsTrue(host.ProcessContextMenu(scene.CenterOf(label)), "the application's menu is shown");
            }
        }
        finally
        {
            presenter.Dispose();
        }

        Assert.IsNull(seenByApplication, "the application hears the control's turn produce nothing");
        Assert.AreEqual("From the application", presenter.Shown!.Items[0].Text);
    }

    [TestMethod]
    public void AContextMenuFallsToTheSelectionsCopyWhenNothingNearerAnswers()
    {
        Clipboard.Current = null!;

        var label = new Label { Text = "One", Dock = DockStyle.Fill, Selectable = true };
        using var scene = HeadlessScene.Create(label, 200f, 80f);

        var host = scene.Host;
        host.Selection.Begin(new SelectionPosition(label, 0f), new SelectionPosition(label, 1f));

        using var presenter = new RecordingPresenter();

        Assert.IsTrue(host.ProcessContextMenu(scene.CenterOf(label)), "the selection's menu is shown");
        Assert.AreEqual(2, presenter.Shown!.Items.Count, "the host offers both copy flavours");
        Assert.AreEqual(
            UiHost.CopySelectionShortcut.DisplayText,
            presenter.Shown!.Items[0].ShortcutDisplayText,
            "and the first row is the shortcut Ctrl+C presses");
    }

    /// <summary>Keeps the menu a process-wide presenter was asked to show, and restores the one before it.</summary>
    private sealed class RecordingPresenter : IContextMenuPresenter, IDisposable
    {
        private readonly IContextMenuPresenter? _previous = ContextMenuPresenter.Current;

        public RecordingPresenter() => ContextMenuPresenter.Current = this;

        public ContextMenu? Shown { get; private set; }

        public void Show(ContextMenuRequest request) => Shown = request.Menu;

        public void Dispose() => ContextMenuPresenter.Current = _previous;
    }
}
