using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// The bubble pass of the input route: a key press or release aimed at the focused control is
/// offered to that control and then to each of its ancestors, so a container sees the keys of the
/// control it holds without taking the focus for itself.
/// </summary>
/// <remarks>
/// The route has one path and two passes over it. These tests pin that the capture handlers run
/// root first and the bubble handlers target first, that the existing <see cref="Control.OnKeyDown"/>
/// and <see cref="Control.OnKeyUp"/> handling still runs exactly once and only at the control the key
/// was aimed at, and that stopping propagation in the capture pass skips that handling. The pointer
/// events that will travel the same path are not here yet.
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class InputRoutingTests : HeadlessTestBase
{
    [TestMethod]
    public void AHandlerOnAnAncestorSeesTheKeyItsFocusedChildSaw()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var seen = new List<string>();
        panel.AddInputBubbleHandler((_, e) =>
        {
            var key = (KeyEventArgs)e;
            seen.Add($"{key.Key} on {(e.Target == child ? "the child" : "somewhere else")}");
        });

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "A on the child" },
            seen,
            "the panel hears the key the child received, and the event names the child as its target");
    }

    [TestMethod]
    public void AReleaseTravelsTheSamePathAsThePress()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var seen = new List<Key>();
        panel.AddInputBubbleHandler((_, e) => seen.Add(((KeyEventArgs)e).Key));

        scene.TypeKey(Key.A);

        CollectionAssert.AreEqual(
            new[] { Key.A, Key.A },
            seen.ToArray(),
            "both halves of a keystroke reach the container, so a key pressed in a child can be released in it");
        CollectionAssert.AreEqual(
            new[] { "down A", "up A" },
            child.Events.ToArray(),
            "and the child still runs its own press and release handling");
    }

    [TestMethod]
    public void TheTargetsOwnHandlingStillRunsAndStillClaimsTheKey()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        Assert.IsTrue(
            scene.Host.ProcessKeyDown(Key.A),
            "a key the control claimed is reported to the platform as consumed");

        scene.KeyUp(Key.A);

        CollectionAssert.AreEqual(
            new[] { "down A", "up A" },
            child.Events.ToArray(),
            "the override that handled keys before the route existed still handles them");
    }

    [TestMethod]
    public void BubbleHandlersRunBeforeTheControlsOwnHandling()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var seen = new List<string>();
        child.AddInputBubbleHandler((_, _) => seen.Add("bubble handler"));
        child.AddKeyDownHandler((_, _) => seen.Add("key down handler"));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "bubble handler", "key down handler" },
            seen.ToArray(),
            "the bubble handler sees the key before the control acts on it, which is what lets a handler suppress it");
        CollectionAssert.AreEqual(
            new[] { "down A" },
            child.Events.ToArray(),
            "and the control's own handling runs after both handlers");
    }

    [TestMethod]
    public void PreventDefaultSkipsTheTargetsOwnHandlingAndTheWalkCarriesOn()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);
        child.AddInputBubbleHandler((_, e) => e.PreventDefault());

        var consumed = scene.Host.ProcessKeyDown(Key.A);

        Assert.AreEqual(0, child.Events.Count, "nothing acts on the key at the target");
        Assert.AreEqual(1, onPanel, "and the containers above still see it");
        Assert.IsFalse(consumed, "an event nobody claimed is left to the platform");
    }

    [TestMethod]
    public void AControlThatOverridesOnInputBubbleWithoutCallingBaseLosesItsOwnHandling()
    {
        var child = new SwallowingBubble { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        scene.Key(Key.A);

        Assert.AreEqual(
            0,
            child.Downs,
            "an override that skips base suppresses the legacy dispatch, the same way every other override hides what its base does");
    }

    [TestMethod]
    public void ADisabledControlRaisesItsHandlersAndDoesNotActOnTheKey()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        // Disabling a control that holds the focus clears it, so the host has no target to aim a
        // key at; what is left to check is the rule the route itself relies on - the handlers run
        // and the legacy virtual, which is where the enabled gate lives, does not.
        child.Enabled = false;
        Assert.IsNull(scene.Host.FocusedControl, "disabling the focused control gives up the focus");

        var onChild = 0;
        child.AddInputBubbleHandler((_, _) => onChild++);

        var e = new KeyEventArgs(Key.A) { Target = child, Kind = InputEventKind.KeyPress };
        child.RaiseInputBubble(e);

        Assert.AreEqual(1, onChild, "a disabled control is still on the route and its handlers still run");
        Assert.AreEqual(0, child.Events.Count, "but its own handling does not");
    }

    [TestMethod]
    public void ThePathIsRootFirstAndTheBubblePassWalksItBackwards()
    {
        var inner = new KeyLog { Dock = DockStyle.Fill };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var outer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        middle.Controls.Add(inner);
        outer.Controls.Add(middle);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        inner.Focus();

        CollectionAssert.AreEqual(
            new Control[] { outer, middle, inner },
            inner.BuildInputPath(),
            "the path runs from the root down to the target");

        var order = new List<Control>();
        outer.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));
        middle.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));
        inner.AddInputBubbleHandler((sender, _) => order.Add((Control)sender));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new Control[] { inner, middle, outer },
            order,
            "and the bubble pass visits the target first, then each ancestor, in the reverse of the path");
    }

    [TestMethod]
    public void AKeyTheTargetClaimsDoesNotReachItsAncestors()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);

        scene.Key(Key.A);

        Assert.AreEqual(0, onPanel, "an event the target claimed stops at the target, which is what stopPropagation means");
    }

    [TestMethod]
    public void ACaptureHandlerOnAnAncestorSeesTheKeyBeforeItsFocusedChildDoes()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        var middle = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        var outer = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        middle.Controls.Add(child);
        outer.Controls.Add(middle);
        using var scene = HeadlessScene.Create(outer, 200f, 120f);

        child.Focus();

        var order = new List<string>();
        outer.AddInputCaptureHandler((_, _) => order.Add("outer capture"));
        middle.AddInputCaptureHandler((_, _) => order.Add("middle capture"));
        child.AddInputCaptureHandler((_, _) => order.Add("child capture"));
        child.AddInputBubbleHandler((_, _) => order.Add("child bubble"));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "outer capture", "middle capture", "child capture", "child bubble" },
            order.ToArray(),
            "the capture pass runs from the root down to the target before the bubble pass starts");
        CollectionAssert.AreEqual(
            new[] { "down A" },
            child.Events.ToArray(),
            "and the key still reaches the child's own handling");
    }

    [TestMethod]
    public void StopPropagationInTheCapturePassSkipsTheTargetsOwnHandling()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanelBubble = 0;
        panel.AddInputBubbleHandler((_, _) => onPanelBubble++);
        panel.AddInputCaptureHandler((_, e) => e.StopPropagation());

        var consumed = scene.Host.ProcessKeyDown(Key.A);

        Assert.AreEqual(
            0,
            child.Events.Count,
            "a key stopped in the capture pass never reaches the target's own handling");
        Assert.AreEqual(0, onPanelBubble, "and the bubble pass does not run at all");
        Assert.IsTrue(consumed, "the capture pass claimed the key");
    }

    [TestMethod]
    public void TheTargetCanStopItsOwnCaptureVisitAndNeverReachItsKeyDown()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        child.AddInputCaptureHandler((_, e) => e.StopPropagation());

        var consumed = scene.Host.ProcessKeyDown(Key.A);

        Assert.IsTrue(consumed, "the target claimed the key on its capture visit");
        Assert.AreEqual(
            0,
            child.Events.Count,
            "a control that stops propagation in its own capture visit never reaches its own key handling");
    }

    [TestMethod]
    public void TheTargetIsVisitedByBothPassesAndIsCapturingTellsThemApart()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var visits = new List<string>();
        child.AddInputCaptureHandler((_, e) => visits.Add($"capture {e.IsCapturing}"));
        child.AddInputBubbleHandler((_, e) => visits.Add($"bubble {e.IsCapturing}"));

        scene.Key(Key.A);

        CollectionAssert.AreEqual(
            new[] { "capture True", "bubble False" },
            visits.ToArray(),
            "the target sees the event on both passes, and IsCapturing says which visit it is in");
    }

    [TestMethod]
    public void ADisabledMenuItemsShortcutFallsThroughToTheFocusedControl()
    {
        var saved = 0;
        var save = new MenuItem("&Save", () => saved++)
        {
            Shortcut = new Shortcut(Key.S, Modifiers.Control),
            Enabled = false,
        };
        var bar = new MenuBar(new Menu("&File", save));
        var box = new TextBox { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(box, 200f, 80f);

        scene.Window.MenuBar = bar;
        scene.Host.PerformLayout();
        box.Focus();

        var seen = new List<Key>();
        box.AddKeyDownHandler((_, e) => seen.Add(e.Key));

        var consumed = scene.Host.ProcessKeyDown(Key.S, Modifiers.Control);

        Assert.IsFalse(consumed, "a disabled item does not claim its shortcut");
        Assert.AreEqual(0, saved, "and its command does not run");
        CollectionAssert.AreEqual(
            new[] { Key.S },
            seen.ToArray(),
            "the key reaches the focused control instead of vanishing");
    }

    [TestMethod]
    public void AltFMnemonicOpensTheMenuWithoutTheFocusedTextBoxSeeingTheKey()
    {
        var bar = new MenuBar(new Menu("&File", new MenuItem("&Save")));
        var box = new TextBox { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(box, 200f, 80f);

        scene.Window.MenuBar = bar;
        scene.Host.PerformLayout();
        box.Focus();

        var seen = new List<Key>();
        box.AddInputCaptureHandler((_, e) => seen.Add(((KeyEventArgs)e).Key));
        box.AddKeyDownHandler((_, e) => seen.Add(e.Key));

        Assert.IsTrue(scene.Host.ProcessKeyDown(Key.F, Modifiers.Alt), "the mnemonic claims the key");

        Assert.IsNotNull(scene.Host.MenuBar, "the window has an in-window bar");
        Assert.IsTrue(scene.Host.MenuBar!.IsMenuOpen, "and Alt+F opens the File menu");
        Assert.AreEqual(0, seen.Count, "the text box sees the key on neither pass");
    }

    [TestMethod]
    public void TheSecondPressOfAHeldKeyIsMarkedAsARepeat()
    {
        var child = new KeyLog { Dock = DockStyle.Fill, ClaimKeys = true };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        scene.Key(Key.A);
        scene.Key(Key.A, isRepeat: true);
        scene.Key(Key.A, isRepeat: true);
        scene.KeyUp(Key.A);

        CollectionAssert.AreEqual(
            new[] { false, true, true },
            child.PressRepeats,
            "the first press is not a repeat and every press of the held key after it is");
        CollectionAssert.AreEqual(
            new[] { "down A", "down A", "down A", "up A" },
            child.Events,
            "repeats travel the chain as ordinary presses rather than being filtered out of it");
    }

    [TestMethod]
    public void BothPassesSeeTheRepeatFlag()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var seen = new List<string>();
        child.AddInputCaptureHandler((_, e) => seen.Add($"capture {((KeyEventArgs)e).IsRepeat}"));
        child.AddInputBubbleHandler((_, e) => seen.Add($"bubble {((KeyEventArgs)e).IsRepeat}"));

        scene.Key(Key.Backspace);
        scene.Key(Key.Backspace, isRepeat: true);

        CollectionAssert.AreEqual(
            new[]
            {
                "capture False",
                "bubble False",
                "capture True",
                "bubble True",
            },
            seen,
            "a capture handler that ignores repeats and one that acts on them both read the same flag");
    }

    [TestMethod]
    public void ASinkIsToldWhichPressesAreRepeats()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();

        var sink = new RepeatRecordingSink();
        using var registration = scene.Host.AddInputSink(sink);

        scene.Key(Key.Escape);
        scene.Key(Key.Escape, isRepeat: true);

        CollectionAssert.AreEqual(
            new[] { false, true },
            sink.Repeats,
            "the first tier receives every press and can tell the user's from the platform's");
        Assert.AreEqual(0, child.Events.Count, "the sink took both presses");
    }

    [TestMethod]
    public void PreventDefaultExpressesAReadOnlyFieldWithoutClaimingTheKey()
    {
        var box = new TextBox { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(box);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        box.Focus();
        scene.Type("ab");
        Assert.AreEqual("ab", box.Text, "the field has something to delete");

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);

        // The read-only state, expressed where it belongs: nothing at the target acts, and nothing is
        // claimed either, so the containers above still see the key.
        box.AddInputBubbleHandler((_, e) => e.PreventDefault());

        var consumed = scene.Host.ProcessKeyDown(Key.Backspace);

        Assert.AreEqual("ab", box.Text, "the field did not act on the key");
        Assert.AreEqual(1, onPanel, "and the containers above still see it");
        Assert.IsFalse(
            consumed,
            "a key nobody claimed is not reported as consumed, which is what a Handled that lied about acting would do");
    }

    [TestMethod]
    public void AControlCanExpressItsReadOnlyStateFromItsOwnCaptureVisit()
    {
        var child = new ReadOnlyFromCapture { Dock = DockStyle.Fill };
        var panel = new Panel { Dock = DockStyle.Fill, Padding = Thickness.Empty };
        panel.Controls.Add(child);
        using var scene = HeadlessScene.Create(panel, 200f, 80f);

        child.Focus();

        var onPanel = 0;
        panel.AddInputBubbleHandler((_, _) => onPanel++);

        var consumed = scene.Host.ProcessKeyDown(Key.Backspace);

        Assert.AreEqual(
            0,
            child.Downs,
            "the control skips its own handling without claiming the key, so nothing above it is told a lie");
        Assert.AreEqual(1, onPanel, "and the container above still sees the key");
        Assert.IsFalse(consumed, "the key is declined rather than claimed");
    }

    [TestMethod]
    public void TheTextFollowsHandledRatherThanDefaultPrevented()
    {
        var child = new KeyLog { Dock = DockStyle.Fill };
        using var scene = HeadlessScene.Create(child, 200f, 80f);

        child.Focus();
        child.AddInputBubbleHandler((_, e) => e.PreventDefault());

        Assert.IsFalse(
            scene.Host.ProcessKeyDown(Key.A),
            "a key the tree declined to act on but did not claim is left to the platform, so its character still arrives");

        child.AddInputBubbleHandler((_, e) => e.StopPropagation());

        Assert.IsTrue(
            scene.Host.ProcessKeyDown(Key.A),
            "a key the tree claimed is reported as consumed, which is what stops the text and the composition that would follow");
    }

    /// <summary>A control that records the key handling it receives, and can claim every key.</summary>
    private sealed class KeyLog : Control
    {
        public List<string> Events { get; } = [];

        /// <summary>The repeat flag of each press this control handled, in order.</summary>
        public List<bool> PressRepeats { get; } = [];

        public bool ClaimKeys { get; set; }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            Events.Add($"down {e.Key}");
            PressRepeats.Add(e.IsRepeat);

            if (ClaimKeys)
            {
                e.Handled = true;
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            Events.Add($"up {e.Key}");
        }
    }

    /// <summary>A sink that takes every press and records whether it was a repeat.</summary>
    private sealed class RepeatRecordingSink : IInputSink
    {
        /// <summary>The repeat flag of each press this sink was offered, in order.</summary>
        public List<bool> Repeats { get; } = [];

        public bool ProcessKeyDown(Key key, Modifiers modifiers, bool isRepeat)
        {
            Repeats.Add(isRepeat);
            return true;
        }

        public bool ProcessTextInput(string text) => true;
    }

    /// <summary>
    /// A control whose read-only state is expressed the way D2 says it should be: it declines to act
    /// on the key from its own capture visit and claims nothing.
    /// </summary>
    private sealed class ReadOnlyFromCapture : Control
    {
        public int Downs { get; private set; }

        protected override void OnInputCapture(InputEventArgs e)
        {
            base.OnInputCapture(e);

            if (ReferenceEquals(e.Target, this))
            {
                e.PreventDefault();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e) => Downs++;
    }

    /// <summary>A control that takes the bubble pass for itself without calling base.</summary>
    private sealed class SwallowingBubble : Control
    {
        public int Downs { get; private set; }

        protected override void OnInputBubble(InputEventArgs e)
        {
        }

        protected override void OnKeyDown(KeyEventArgs e) => Downs++;
    }
}
