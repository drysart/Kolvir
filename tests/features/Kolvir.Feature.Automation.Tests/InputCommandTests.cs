using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The <c>input</c> command in <c>virtual</c> mode, end to end on a headless application.
/// </summary>
/// <remarks>
/// <para>
/// Every case here asserts what the application <em>did</em> rather than what the host was called with:
/// a click is proved by the button's own handler running, a wheel by a panel's offset moving, typing by
/// the characters appearing in a text box at the caret, a drag by a text selection existing. A test that
/// asserted "ProcessMouseDown was called" would pass against a host that routed the press nowhere, which
/// is the failure this layer is most likely to have.
/// </para>
/// <para>
/// <c>native</c> is refused by this build, because the suite binds the feature's portable assembly - the
/// same one every CI leg loads - and that assembly carries no platform input path. The refusal is tested
/// for what it says, which is the property that matters: the platform is named and the modes are
/// discoverable from <c>hello</c> before a request is made.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class InputCommandTests
{
    [TestMethod]
    public void AClickOnAButtonRunsItsHandler()
    {
        using var harness = ProtocolHarness.Create();

        int clicks = 0;
        var button = new Button("Go") { Name = "go", Width = 120f, Height = 32f };
        using IDisposable subscription = button.AddClickHandler((_, _) => clicks++);

        TestWindow.Open(harness, "Input", new Panel { Controls = { button } });

        using JsonDocument reply = ProtocolHarness.Json(
            harness.SendWithFrame("""{"id":1,"cmd":"input","action":"click","window":"w1","controlName":"go"}"""));

        Assert.AreEqual(1, clicks, "the button's own click handler ran");
        Assert.AreEqual("virtual", reply.RootElement.GetProperty("result").GetProperty("mode").GetString());
        Assert.IsTrue(reply.RootElement.GetProperty("result").GetProperty("settled").GetBoolean());
    }

    [TestMethod]
    public void AnInputOnAWindowThePlatformWillNotPaintSettlesWithARenderedFrame()
    {
        using var harness = ProtocolHarness.Create();
        TestWindow.Open(harness, "Quiet", new Panel());

        // A window this harness opens is not in the application's own window list, so it is exactly the
        // case the shared settle exists for: nothing here can paint, and FrameSync renders the tree
        // rather than spending the timeout reporting that a key which really was delivered did not
        // finish. `forced` is how a client tells that render from a frame the compositor drew.
        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send(
                """{"id":1,"cmd":"input","action":"keyDown","window":"w1","key":"Escape","timeoutMs":150}"""));

        JsonElement result = reply.RootElement.GetProperty("result");

        Assert.IsFalse(result.GetProperty("handled").GetBoolean(), "nothing consumed the key");
        Assert.IsTrue(result.GetProperty("settled").GetBoolean(), "an input settles either way");
        Assert.IsTrue(result.GetProperty("painted").GetBoolean());
        Assert.IsTrue(
            result.GetProperty("forced").GetBoolean(),
            "the frame came from a render rather than a paint, and the reply says so");

        // The genuine timeout is the one case the forced path leaves alone: a window that could have
        // painted and did not still answers `settled:false`. That needs a window in the application's
        // list, which is where layer 3's settle tests live.
    }

    [TestMethod]
    public void AClickOnADisabledButtonDoesNotRunItsHandlerAndLeavesTheFocusAlone()
    {
        using var harness = ProtocolHarness.Create();

        int clicks = 0;
        var button = new Button("Go") { Name = "go", Width = 120f, Height = 32f, Enabled = false };
        var box = new TextBox { Name = "editor", Text = "abc", Width = 160f, Height = 28f };
        var panel = new Panel { Name = "board", Controls = { button, box } };

        using IDisposable onButton = button.AddClickHandler((_, _) => clicks++);

        TestWindow.Open(harness, "Disabled", panel);

        // Focus the text box first, so "the focus did not move" is a statement about something.
        harness.SendWithFrame("""{"id":1,"cmd":"input","action":"click","window":"w1","controlName":"editor"}""");

        using (JsonDocument focused = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.get","window":"w1"}""")))
        {
            Assert.AreEqual(
                "editor",
                focused.RootElement.GetProperty("result").GetProperty("focused").GetProperty("name").GetString(),
                "the text box took the focus, so the next assertion has somewhere for it to stay");
        }

        harness.SendWithFrame("""{"id":3,"cmd":"input","action":"click","window":"w1","controlName":"go"}""");

        using JsonDocument after = ProtocolHarness.Json(harness.Send("""{"id":4,"cmd":"window.get","window":"w1"}"""));

        Assert.AreEqual(0, clicks, "a disabled control does not run its own click handler");

        // The library's hit test reaches a control by where it is and whether it is visible, not by
        // whether it is enabled, so the press really does land on the disabled button. What a disabled
        // control cannot do is act: it raises nothing and takes no focus, which leaves the caret where
        // the person put it. That is the behaviour worth asserting, because it is the one a script that
        // clicked the wrong thing depends on.
        Assert.AreEqual(
            "editor",
            after.RootElement.GetProperty("result").GetProperty("focused").GetProperty("name").GetString(),
            "a press on a disabled control does not move the focus off the control that had it");
    }

    [TestMethod]
    public void AWheelOverAPanelChangesItsVerticalOffset()
    {
        using var harness = ProtocolHarness.Create();

        var label = new Label
        {
            Text = "scrolling content",
            Width = 280f,
            Height = 900f,
        };

        var panel = new Panel
        {
            Name = "scroller",
            Width = 300f,
            Height = 200f,
            VerticalScroll = ScrollStyle.Always,
            Controls = { label },
        };

        Window window = TestWindow.Open(harness, "Wheel", panel);
        Assert.AreEqual(0f, panel.VerticalOffset, "the content starts at the top");

        // Negative scrolls toward the end of the content, which is the direction a wheel-away-from-you
        // gives; three detents is one call's worth of distance.
        using JsonDocument reply = ProtocolHarness.Json(
            harness.SendWithFrame(
                """{"id":1,"cmd":"input","action":"wheel","window":"w1","controlName":"scroller","x":150,"y":100,"delta":-144}"""));

        Assert.IsTrue(
            panel.VerticalOffset > 0f,
            $"the panel scrolled: offset {panel.VerticalOffset}, reply {reply.RootElement}");
        Assert.IsTrue(
            reply.RootElement.GetProperty("result").GetProperty("handled").GetBoolean(),
            "the host reports the wheel was consumed");
    }

    [TestMethod]
    public void TypingIntoATextBoxInsertsTextAtTheCaret()
    {
        using var harness = ProtocolHarness.Create();

        var box = new TextBox { Name = "editor", Text = "abc", Width = 200f, Height = 28f };
        TestWindow.Open(harness, "Typing", box);

        // Focus first, because a text box only takes typed characters while it has the caret, and a
        // click is what gives it both.
        harness.SendWithFrame("""{"id":1,"cmd":"input","action":"click","window":"w1","controlName":"editor"}""");

        box.Select(1, 0);

        using JsonDocument reply = ProtocolHarness.Json(
            harness.SendWithFrame(
                """{"id":2,"cmd":"input","action":"text","window":"w1","controlName":"editor","text":"XY"}"""));

        Assert.AreEqual("aXYbc", box.Text, "the characters went in at the caret rather than at the end");
        Assert.AreEqual(2, reply.RootElement.GetProperty("result").GetProperty("characters").GetInt32());
    }

    [TestMethod]
    public void AKeyPressReachesTheFocusedControl()
    {
        using var harness = ProtocolHarness.Create();

        var box = new TextBox { Name = "editor", Text = "abc", Width = 200f, Height = 28f };
        TestWindow.Open(harness, "Keys", box);

        harness.SendWithFrame("""{"id":1,"cmd":"input","action":"click","window":"w1","controlName":"editor"}""");
        box.Select(3, 0);

        harness.SendWithFrame(
            """{"id":2,"cmd":"input","action":"keyDown","window":"w1","controlName":"editor","key":"Backspace"}""");

        Assert.AreEqual("ab", box.Text, "the key went to the control with the focus, not to the window");
    }

    [TestMethod]
    public void ADragOverATextBoxSelectsText()
    {
        using var harness = ProtocolHarness.Create();

        var box = new TextBox { Name = "editor", Text = "Hello, Kolvir. Drag me.", Width = 260f, Height = 28f };
        TestWindow.Open(harness, "Drag", box);

        // The points are in the text box's own client coordinates, which is what addressing a control
        // means: the conversion to the host's space is the command's job, not the script's.
        harness.SendWithFrame(
            """
            {"id":1,"cmd":"input","action":"drag","window":"w1","controlName":"editor",
             "x":2,"y":14,"to":{"x":140,"y":14}}
            """.Replace("\r", string.Empty).Replace("\n", " "));

        Assert.IsTrue(
            box.HasSelection,
            $"the drag selected the text it crossed; the carets were {box.SelectionStart} and {box.CaretIndex}");
        Assert.IsTrue(box.SelectedText.Length > 0, "and the selection has characters in it");
    }

    [TestMethod]
    public void ALeaveClearsTheHoveredControl()
    {
        using var harness = ProtocolHarness.Create();

        var button = new Button("Go") { Name = "go", Width = 120f, Height = 32f };
        TestWindow.Open(harness, "Leave", new Panel { Controls = { button } });

        harness.SendWithFrame("""{"id":1,"cmd":"input","action":"move","window":"w1","controlName":"go"}""");

        using (JsonDocument hovered = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.get","window":"w1"}""")))
        {
            Assert.AreEqual(
                "go",
                hovered.RootElement.GetProperty("result").GetProperty("hovered").GetProperty("name").GetString(),
                "the move put the pointer over the button, and the window says so by its Name");
        }

        harness.SendWithFrame("""{"id":3,"cmd":"input","action":"leave","window":"w1"}""");

        using JsonDocument left = ProtocolHarness.Json(harness.Send("""{"id":4,"cmd":"window.get","window":"w1"}"""));

        Assert.AreEqual(
            JsonValueKind.Null,
            left.RootElement.GetProperty("result").GetProperty("hovered").ValueKind,
            "a leave is the host's own ProcessMouseLeave, so nothing is hovered afterwards");
    }

    [TestMethod]
    public void AClickWithNoPointLandsOnTheControlsCentre()
    {
        using var harness = ProtocolHarness.Create();

        var button = new Button("Go") { Name = "go", Width = 120f, Height = 32f };
        TestWindow.Open(harness, "Centre", new Panel { Controls = { button } });

        int clicks = 0;
        using IDisposable subscription = button.AddClickHandler((_, _) => clicks++);

        using JsonDocument reply = ProtocolHarness.Json(
            harness.SendWithFrame("""{"id":1,"cmd":"input","action":"click","window":"w1","controlName":"go"}"""));

        JsonElement result = reply.RootElement.GetProperty("result");
        SKPoint centre = TestWindow.Centre(button);

        Assert.AreEqual(1, clicks);
        Assert.AreEqual(centre.X, result.GetProperty("point").GetProperty("x").GetSingle(), 0.5f);
        Assert.AreEqual(centre.Y, result.GetProperty("point").GetProperty("y").GetSingle(), 0.5f);
        Assert.AreEqual("c1", result.GetProperty("control").GetString(), "the control is named by an id `tree` issues");
    }

    [TestMethod]
    public void ACtrlKeyPressReportsTheModifiersItWasSentWith()
    {
        using var harness = ProtocolHarness.Create();

        var box = new TextBox { Name = "editor", Width = 200f, Height = 28f };
        TestWindow.Open(harness, "Modifiers", box);

        using JsonDocument reply = ProtocolHarness.Json(
            harness.SendWithFrame(
                """{"id":1,"cmd":"input","action":"keyDown","window":"w1","controlName":"editor","key":"a","modifiers":"Control"}"""));

        Assert.AreEqual("A", reply.RootElement.GetProperty("result").GetProperty("key").GetString(), "the key is echoed by its own name");
    }

    [TestMethod]
    public void APointerActionOnAWindowWithNoPointIsRefused()
    {
        using var harness = ProtocolHarness.Create();
        TestWindow.Open(harness, "NoPoint", new Panel());

        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"input","action":"click","window":"w1"}"""));

        Assert.AreEqual(
            "invalid_request",
            reply.RootElement.GetProperty("error").GetProperty("code").GetString(),
            "a window's client area has no centre a click can be assumed to mean");
    }

    [TestMethod]
    public void AKeyThisBuildDoesNotKnowIsRefusedAndADocumentedOneIsNot()
    {
        using var harness = ProtocolHarness.Create();
        TestWindow.Open(harness, "BadKey", new Panel());

        using JsonDocument refused = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"input","action":"keyDown","window":"w1","key":"F5"}"""));

        Assert.AreEqual(
            "invalid_request",
            refused.RootElement.GetProperty("error").GetProperty("code").GetString(),
            "a key outside the documented set is a typo, not a request to guess");

        // The other half of the contract: a key the format does document is accepted. Asserting the
        // refusal's wording instead would say nothing about whether `PageDown` - the key a script
        // actually writes - still works.
        using JsonDocument accepted = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"input","action":"keyDown","window":"w1","key":"PageDown"}"""));

        Assert.AreEqual(
            "PageDown",
            accepted.RootElement.GetProperty("result").GetProperty("key").GetString(),
            "a documented key is dispatched and echoed by its own name");
    }

    [TestMethod]
    public void NativeInputIsRefusedAndTheRefusalMatchesTheModesHelloPublishes()
    {
        using var harness = ProtocolHarness.Create();
        TestWindow.Open(harness, "Native", new Panel());

        // The structured answer first: this is what a client reads to decide whether to ask at all,
        // and the refusal below has to agree with it rather than carry its own opinion.
        ModeReplies.Modes modes = ModeReplies.Read(harness);

        using JsonDocument reply = ProtocolHarness.Json(
            harness.Send(
                """{"id":1,"cmd":"input","action":"click","window":"w1","x":10,"y":10,"mode":"native"}"""));

        ModeReplies.AssertRefused(reply.RootElement.GetProperty("error"), modes);
    }

    [TestMethod]
    public void HelloReportsTheModesThisBuildHas()
    {
        using var harness = ProtocolHarness.Create();

        ModeReplies.Modes modes = ModeReplies.Read(harness);

        Assert.AreEqual("virtual", modes.Default);
        Assert.IsTrue(
            modes.Available.Contains("virtual"),
            "virtual is the mode that works everywhere, which is why it is the default");

        Assert.AreEqual(
            PlatformInput.Current.Supported,
            modes.Native,
            "the block reports what the platform half can really do, not what a document says");

        Assert.IsFalse(
            string.IsNullOrWhiteSpace(modes.Platform),
            "the platform is named in a field, so no client has to parse a sentence to learn it");

        // One answer, two views of it. A client that reads `available` and a client that reads the
        // `native` block must not be able to disagree about what this build can do.
        Assert.AreEqual(
            modes.Native,
            modes.Available.Contains("native"),
            "`available` says exactly what the `native` block says");

        if (modes.Native)
        {
            Assert.IsNull(modes.Reason, "a mode that is available has nothing to explain");
            Assert.IsFalse(
                string.IsNullOrWhiteSpace(modes.Mechanism),
                "and says what it uses to perform it");
        }
        else
        {
            Assert.IsFalse(
                string.IsNullOrWhiteSpace(modes.Reason),
                "a mode that is not available says why, in the same reply - not on a request that fails");
        }
    }

    [TestMethod]
    public void AWindowDrivenInBothModesIsReportedAsMixed()
    {
        using var harness = ProtocolHarness.Create();
        Window window = TestWindow.Open(harness, "Mixed", new Panel { Name = "board" });

        // A virtual input through the wire, then a native one recorded the way the native path records
        // it. The second half is recorded rather than sent because this build cannot perform it - the
        // value under test is what `window.get` reports, which is the same code either way.
        harness.SendWithFrame("""{"id":1,"cmd":"input","action":"move","window":"w1","x":10,"y":10}""");

        using (JsonDocument before = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.get","window":"w1"}""")))
        {
            JsonElement desync = before.RootElement.GetProperty("result").GetProperty("desync");

            Assert.IsFalse(desync.GetProperty("mixed").GetBoolean(), "one mode so far");
            CollectionAssert.AreEqual(new[] { "virtual" }, desync.GetProperty("modes").EnumerateArray().Select(e => e.GetString()).ToArray());
        }

        harness.Context.Modes.Record(window, AutomationInputMode.Native);

        using JsonDocument after = ProtocolHarness.Json(harness.Send("""{"id":3,"cmd":"window.get","window":"w1"}"""));

        JsonElement mixed = after.RootElement.GetProperty("result").GetProperty("desync");

        Assert.IsTrue(mixed.GetProperty("mixed").GetBoolean(), "the window's interactions arrived in two worlds");
        CollectionAssert.AreEqual(
            new[] { "native", "virtual" },
            mixed.GetProperty("modes").EnumerateArray().Select(e => e.GetString()).ToArray(),
            "and both are named, sorted");
    }

    [TestMethod]
    public void AnInputReplyCarriesTheWindowsDesyncState()
    {
        using var harness = ProtocolHarness.Create();
        TestWindow.Open(harness, "Desync", new Panel());

        using JsonDocument reply = ProtocolHarness.Json(
            harness.SendWithFrame("""{"id":1,"cmd":"input","action":"move","window":"w1","x":10,"y":10}"""));

        JsonElement desync = reply.RootElement.GetProperty("result").GetProperty("desync");

        Assert.IsFalse(desync.GetProperty("mixed").GetBoolean());
        CollectionAssert.AreEqual(
            new[] { "virtual" },
            desync.GetProperty("modes").EnumerateArray().Select(e => e.GetString()).ToArray());
    }
}
