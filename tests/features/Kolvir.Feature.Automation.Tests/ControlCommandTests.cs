using System.Runtime.CompilerServices;
using System.Text.Json;
using Kolvir.Feature.Automation.Generated;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The control layer: the tree, generated property access, events, and <c>wait</c>.
/// </summary>
/// <remarks>
/// <para>
/// These drive real generated accessors over real controls on the headless backend. What is asserted
/// is mostly that the generator's output is right - that dispatch picks the most derived accessor, that
/// an inherited property answers through a derived one, that a <c>new</c> declaration hides the member
/// it replaces, that a type outside the set still answers with the <c>Control</c> floor - because those
/// are the decisions that fail silently when they are wrong.
/// </para>
/// <para>
/// Nothing here sleeps in place of a condition. The one command that waits, <c>set</c>, is given the
/// frame it is waiting for by the harness, which is the same thing an application's paint does.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class ControlCommandTests
{
    [TestMethod]
    public void TreeDescribesTheWindowsControlTreeWithIdsAndBothRectangles()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "root", Bounds = new SKRect(0f, 0f, 400f, 300f) };
        var label = new Label("Hello") { Name = "greeting", Bounds = new SKRect(10f, 20f, 60f, 30f) };
        panel.Controls.Add(label);
        Open("Tree", panel);

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"tree","windowTitle":"Tree","depth":2}"""));

        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("w1", result.GetProperty("window").GetString());
        Assert.AreEqual(2, result.GetProperty("depth").GetInt32());
        Assert.AreEqual(2, result.GetProperty("nodes").GetInt32());
        Assert.IsFalse(result.GetProperty("truncated").GetBoolean());

        JsonElement root = result.GetProperty("root");
        Assert.AreEqual("c1", root.GetProperty("id").GetString(), "the first control sighted is c1");
        Assert.AreEqual("root", root.GetProperty("name").GetString());
        Assert.AreEqual("Kolvir.Panel", root.GetProperty("type").GetString());
        Assert.AreEqual(1, root.GetProperty("childCount").GetInt32());
        Assert.IsTrue(root.GetProperty("visible").GetBoolean());
        Assert.IsTrue(root.GetProperty("enabled").GetBoolean());
        Assert.IsFalse(root.GetProperty("inert").GetBoolean());

        // Both rectangles are reported because they answer different questions: parentBounds is what
        // the control stores, bounds is where it is in the window. The root has no parent, so the two
        // agree - and the child's window position is the root's plus its own parent-relative one.
        Assert.AreEqual(0d, root.GetProperty("parentBounds").GetProperty("x").GetDouble());
        Assert.AreEqual(
            root.GetProperty("parentBounds").GetProperty("width").GetDouble(),
            root.GetProperty("bounds").GetProperty("width").GetDouble(),
            "the root's two rectangles describe the same box");

        double rootX = root.GetProperty("bounds").GetProperty("x").GetDouble();
        double rootY = root.GetProperty("bounds").GetProperty("y").GetDouble();

        JsonElement child = root.GetProperty("children")[0];
        Assert.AreEqual("c2", child.GetProperty("id").GetString());
        Assert.AreEqual("greeting", child.GetProperty("name").GetString());
        Assert.AreEqual("Kolvir.Label", child.GetProperty("type").GetString());
        Assert.AreEqual(0, child.GetProperty("childCount").GetInt32());
        Assert.AreEqual(10d, child.GetProperty("parentBounds").GetProperty("x").GetDouble());
        Assert.AreEqual(20d, child.GetProperty("parentBounds").GetProperty("y").GetDouble());
        Assert.AreEqual(rootX + 10d, child.GetProperty("bounds").GetProperty("x").GetDouble(), "the child's position in the window");
        Assert.AreEqual(rootY + 20d, child.GetProperty("bounds").GetProperty("y").GetDouble());

        Assert.AreEqual("c1", harness.Controls.IdOf(panel), "the same control keeps the same id");
    }

    [TestMethod]
    public void IdsAreNeverReused()
    {
        using ProtocolHarness harness = Create();
        var first = new Panel { Name = "first" };
        var second = new Panel { Name = "second" };
        first.Controls.Add(second);
        Open("Ids", first);

        using (JsonDocument tree = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"tree","windowTitle":"Ids","depth":1}""")))
        {
            Assert.AreEqual("c1", tree.RootElement.GetProperty("result").GetProperty("root").GetProperty("id").GetString());
        }

        first.Controls.Remove(second);
        Assert.AreEqual(2, harness.Controls.Issued);

        // A fresh control gets the next number, whatever has gone before it. Reusing an id is how a
        // stale handle would quietly come to mean something else.
        Assert.AreEqual("c3", harness.Controls.IdOf(new Panel { Name = "third" }));
    }

    [TestMethod]
    public void DispatchPicksTheMostDerivedAccessorRatherThanTheControlFloor()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "dispatch" };
        Open("Dispatch", panel);

        Assert.AreEqual(
            "Kolvir.Panel",
            ControlAccessors.All.For(panel).TypeName,
            "a Panel is described as a Panel, not as a Control");
        Assert.AreEqual(
            "Kolvir.Control",
            ControlAccessors.All.For(new Control()).TypeName,
            "and the floor still answers for a bare Control");

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"control.props","windowTitle":"Dispatch","controlName":"dispatch","action":"list"}"""));

        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("Kolvir.Panel", result.GetProperty("type").GetString());
        Assert.AreEqual("Kolvir.Panel", result.GetProperty("accessor").GetString());
        Assert.IsTrue(result.GetProperty("covered").GetBoolean());

        JsonElement properties = result.GetProperty("properties");
        Assert.IsTrue(properties.GetArrayLength() > 0, "the descriptor table is the generated one");
        Assert.IsTrue(Find(properties, "Text") is not null, "an inherited property is in the derived table");
        CollectionAssert.Contains(
            result.GetProperty("events").EnumerateArray().Select(element => element.GetString()).ToArray(),
            "click");
    }

    [TestMethod]
    public void AnInheritedPropertyIsSetThroughTheDerivedAccessor()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "inherited" };
        Open("Inherited", panel);

        string response = harness.SendWithFrame(
            """{"id":1,"cmd":"control.props","windowTitle":"Inherited","controlName":"inherited","action":"set","property":"Text","value":"changed","timeoutMs":5000}""");

        using JsonDocument document = ProtocolHarness.Json(response);
        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("Text", result.GetProperty("property").GetString());
        Assert.AreEqual("changed", result.GetProperty("value").GetString());
        Assert.IsTrue(result.GetProperty("frame").GetInt64() >= 1, "the reply names the frame it settled at");
        Assert.AreEqual("changed", panel.Text, "Text is declared on Control and written through the Panel accessor");
    }

    [TestMethod]
    public void ANewDeclarationHidesTheBaseMemberItReplaces()
    {
        using ProtocolHarness harness = Create();
        var derived = new ShadowDerived { Name = "shadow" };
        Open("Shadow", derived);

        string response = harness.SendWithFrame(
            """{"id":1,"cmd":"control.props","windowTitle":"Shadow","controlName":"shadow","action":"set","property":"Shadow","value":"set through the derived member","timeoutMs":5000}""");

        using (JsonDocument document = ProtocolHarness.Json(response))
        {
            Assert.AreEqual(
                "set through the derived member",
                document.RootElement.GetProperty("result").GetProperty("value").GetString());
        }

        Assert.AreEqual("set through the derived member", derived.Shadow, "the derived member is the one written");
        Assert.AreEqual("base", ((ShadowBase)derived).Shadow, "the hidden base member keeps its own value");
    }

    [TestMethod]
    public void AnUncoveredTypeAnswersWithTheControlFloorAndSaysSo()
    {
        using ProtocolHarness harness = Create();

        // Private, so the generator cannot name it and does not cover it - the same rule that leaves a
        // non-public type in another assembly out. It is the only way a suite that also wants the
        // covered controls can hold one the set does not know.
        var hidden = new HiddenControl { Name = "hidden", Text = "still reachable" };
        Open("Floor", hidden);

        Assert.AreEqual(
            "Kolvir.Control",
            ControlAccessors.All.For(hidden).TypeName,
            "an uncovered type falls through to the floor");

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"control.props","windowTitle":"Floor","controlName":"hidden","action":"list"}""")))
        {
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.AreEqual("Kolvir.Control", result.GetProperty("accessor").GetString());
            Assert.IsFalse(result.GetProperty("covered").GetBoolean(), "the reply says the type is not covered");
            Assert.IsTrue(Find(result.GetProperty("properties"), "Text") is not null, "and still answers with the Control surface");
        }

        using JsonDocument read = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"control.props","windowTitle":"Floor","controlName":"hidden","action":"get","names":["Text"]}"""));

        Assert.AreEqual(
            "still reachable",
            read.RootElement.GetProperty("result").GetProperty("values").GetProperty("Text").GetString(),
            "the floor reads real values, not placeholders");
    }

    [TestMethod]
    public void EveryValueFamilyHasAGeneratedConversion()
    {
        using ProtocolHarness harness = Create();

        // A child rather than the window's own root: a settle renders, and a render lays out, which
        // re-bounds the root to the client area. The rectangle assertions below are about what the
        // write put there, so they belong on a control layout does not own.
        var root = new Panel { Name = "root" };
        var panel = new Panel { Name = "values" };
        root.Controls.Add(panel);
        Open("Values", root);
        string id = ChildId(harness, "Values", "values");

        // A boolean.
        Set(harness, id, "AutoSize", "true");
        Assert.IsTrue(panel.AutoSize);

        // A number.
        Set(harness, id, "Opacity", "0.25");
        Assert.AreEqual(0.25f, panel.Opacity);

        // A string.
        Set(harness, id, "Text", "\"written\"");
        Assert.AreEqual("written", panel.Text);

        // An enum by name, then by number.
        Set(harness, id, "Dock", "\"Fill\"");
        Assert.AreEqual(DockStyle.Fill, panel.Dock);
        Set(harness, id, "Dock", "1");
        Assert.AreEqual(DockStyle.Top, panel.Dock);

        // A colour inside a union, which is the union case in the same assertion.
        Set(harness, id, "BackColor", """{"case":"SKColor","value":{"r":255,"g":0,"b":0,"a":255}}""");
        Assert.IsTrue(panel.BackColor.TryGetValue<SKColor>(out SKColor colour));
        Assert.AreEqual(new SKColor(255, 0, 0, 255), colour);

        // The union's inherited case, written the way the protocol spells it.
        Set(harness, id, "BackColor", "\"inherit\"");
        Assert.IsTrue(panel.BackColor.TryGetValue<InheritedValue>(out _), "\"inherit\" selects the InheritedValue case");

        // Geometry needs the control out of the layout's hands first: a settle now renders, a render
        // lays out, and a docked or auto-sizing control has its bounds recomputed every time. What is
        // asserted below is what the write put there, so the layout is told to leave it alone.
        Set(harness, id, "AutoSize", "false");
        Set(harness, id, "Dock", "\"None\"");

        // A size, a point and a rectangle. The rectangle comes first because assigning Bounds resets
        // Location, and then the point moves the rectangle without resizing it.
        Set(harness, id, "MinimumSize", """{"width":10,"height":20}""");
        Assert.AreEqual(new SKSize(10f, 20f), panel.MinimumSize);
        Set(harness, id, "Bounds", """{"x":0,"y":0,"width":50,"height":60}""");
        Assert.AreEqual(new SKRect(0f, 0f, 50f, 60f), panel.Bounds);
        Set(harness, id, "Location", """{"x":5,"y":6}""");
        Assert.AreEqual(new SKPoint(5f, 6f), panel.Location);
        Assert.AreEqual(new SKRect(5f, 6f, 55f, 66f), panel.Bounds, "moving keeps the size");

        // A nullable, present and absent.
        Set(harness, id, "LineHeight", "12.5");
        Assert.AreEqual(12.5f, panel.LineHeight);
        Set(harness, id, "LineHeight", "null");
        Assert.IsNull(panel.LineHeight);

        // And what a read reports for each of them.
        using JsonDocument read = ProtocolHarness.Json(
            harness.Send($$"""{"id":9,"cmd":"control.props","control":"{{id}}","action":"get","names":["AutoSize","Opacity","Dock","BackColor","MinimumSize","Location","Bounds","LineHeight"]}"""));

        JsonElement values = read.RootElement.GetProperty("result").GetProperty("values");
        Assert.IsFalse(values.GetProperty("AutoSize").GetBoolean(), "the last boolean written, read back");
        Assert.AreEqual(0.25d, values.GetProperty("Opacity").GetDouble());
        Assert.AreEqual("None", values.GetProperty("Dock").GetString(), "an enum is written by name");
        Assert.AreEqual("InheritedValue", values.GetProperty("BackColor").GetProperty("case").GetString());
        Assert.AreEqual(10d, values.GetProperty("MinimumSize").GetProperty("width").GetDouble());
        Assert.AreEqual(5d, values.GetProperty("Location").GetProperty("x").GetDouble());
        Assert.AreEqual(5d, values.GetProperty("Bounds").GetProperty("x").GetDouble());
        Assert.AreEqual(60d, values.GetProperty("Bounds").GetProperty("height").GetDouble());
        Assert.AreEqual(JsonValueKind.Null, values.GetProperty("LineHeight").ValueKind);
    }

    [TestMethod]
    public void AnUnsupportedTypeIsReportedOnReadAndRefusedOnWrite()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "unsupported", Tag = "not a JSON value" };
        Open("Unsupported", panel);

        using (JsonDocument list = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"control.props","windowTitle":"Unsupported","controlName":"unsupported","action":"list"}""")))
        {
            JsonElement descriptor = Find(list.RootElement.GetProperty("result").GetProperty("properties"), "Tag")!.Value;
            Assert.AreEqual("unsupported", descriptor.GetProperty("kind").GetString(), "Tag is in the unsupported set");
        }

        using (JsonDocument read = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"control.props","windowTitle":"Unsupported","controlName":"unsupported","action":"get","names":["Tag"]}""")))
        {
            JsonElement tag = read.RootElement.GetProperty("result").GetProperty("values").GetProperty("Tag");
            Assert.AreEqual("object?", tag.GetProperty("$unsupported").GetString(), "a read reports the type rather than guessing");
        }

        using (JsonDocument write = ProtocolHarness.Json(
            harness.Send("""{"id":3,"cmd":"control.props","windowTitle":"Unsupported","controlName":"unsupported","action":"set","property":"Tag","value":"anything"}""")))
        {
            Assert.AreEqual(
                AutomationErrorCodes.UnsupportedValue,
                write.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        Assert.AreEqual("not a JSON value", panel.Tag, "the refused write changed nothing");
    }

    [TestMethod]
    public void AnUnknownPropertyAndAnUnknownControlAreAnsweredCleanly()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "known" };
        Open("Unknown", panel);

        using (JsonDocument unknownProperty = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"control.props","windowTitle":"Unknown","controlName":"known","action":"get","names":["NotAProperty"]}""")))
        {
            Assert.AreEqual(
                AutomationErrorCodes.UnknownProperty,
                unknownProperty.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using (JsonDocument unknownControl = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"control.props","control":"c999","action":"list"}""")))
        {
            Assert.AreEqual(
                AutomationErrorCodes.UnknownControl,
                unknownControl.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using (JsonDocument readOnly = ProtocolHarness.Json(
            harness.Send("""{"id":3,"cmd":"control.props","windowTitle":"Unknown","controlName":"known","action":"set","property":"Bottom","value":1}""")))
        {
            Assert.AreEqual(
                AutomationErrorCodes.PropertyNotWritable,
                readOnly.RootElement.GetProperty("error").GetProperty("code").GetString(),
                "a property with no public setter is refused with its own code");
        }
    }

    [TestMethod]
    public void ASetAgainstAWindowThatCannotPaintSettlesWithARenderedFrame()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "unpainted" };
        Open("Unpainted", panel);

        // Nothing here records a frame and a headless window can never be shown, so no frame is coming.
        // The settle renders instead of waiting, which is what makes "write it, then read it" work
        // against a minimised window - and the reply says it was rendered rather than painted.
        JsonElement result = SetAndReadBack(harness, "Text", "\"written\"", timeoutMs: 2000);

        Assert.AreEqual("written", result.GetProperty("value").GetString());
        Assert.IsTrue(result.GetProperty("forced").GetBoolean(), "the frame came from a render");
        Assert.IsTrue(result.GetProperty("painted").GetBoolean());
        Assert.AreEqual("written", panel.Text);
    }

    [TestMethod]
    public void ASetAgainstAMinimisedWindowSettlesAndTheValueReadsBack()
    {
        // The case a script actually writes, on the shape it actually runs in: a real loop on its own
        // thread, a real socket, a window that was shown and is now minimised so the platform will
        // never paint it. The write has to come back settled rather than as a timeout, and the value
        // has to be there afterwards.
        var box = new TextBox { Name = "field" };
        using RunningHarness harness = RunningHarness.Start(
            () => new Window("Minimised", box),
            accessors: ControlAccessors.All);

        using RawAutomationClient client = harness.Connect();
        _ = client.Send("""{"id":1,"cmd":"hello"}""");

        string id;

        using (JsonDocument tree = ProtocolHarness.Json(
            client.Send("""{"id":2,"cmd":"tree","windowTitle":"Minimised","depth":1}""")))
        {
            id = tree.RootElement.GetProperty("result").GetProperty("root").GetProperty("id").GetString()!;
        }

        using (JsonDocument set = ProtocolHarness.Json(
            client.Send($$"""{"id":3,"cmd":"control.props","control":"{{id}}","action":"set","property":"Text","value":"typed while minimised","timeoutMs":5000}""")))
        {
            JsonElement result = set.RootElement.GetProperty("result");

            Assert.AreEqual("typed while minimised", result.GetProperty("value").GetString());
            Assert.IsTrue(
                result.GetProperty("forced").GetBoolean(),
                "the window cannot paint, so the settle rendered rather than waiting");
            Assert.IsTrue(result.GetProperty("frame").GetInt64() >= 0);
        }

        using (JsonDocument read = ProtocolHarness.Json(
            client.Send($$"""{"id":4,"cmd":"control.props","control":"{{id}}","action":"get","names":["Text"]}""")))
        {
            Assert.AreEqual(
                "typed while minimised",
                read.RootElement.GetProperty("result").GetProperty("values").GetProperty("Text").GetString(),
                "and the value reads back afterwards");
        }

        Assert.AreEqual("typed while minimised", box.Text);
    }

    [TestMethod]
    public void FocusIsAnActionAndReportsTheFrameItSettledAt()
    {
        using ProtocolHarness harness = Create();
        var box = new TextBox { Name = "field" };
        Open("Focus", box);

        string response = harness.SendWithFrame(
            """{"id":1,"cmd":"control.action","windowTitle":"Focus","controlName":"field","action":"focus","timeoutMs":5000}""");

        using JsonDocument document = ProtocolHarness.Json(response);
        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("focus", result.GetProperty("action").GetString());
        Assert.IsTrue(result.GetProperty("focused").GetBoolean());
        Assert.IsTrue(result.GetProperty("frame").GetInt64() >= 1);
        Assert.IsTrue(box.IsFocused);
    }

    [TestMethod]
    public void SubscribeThenDisconnectRemovesTheSubscriptionFromTheControl()
    {
        using var harness = ServerHarness.Start(accessors: ControlAccessors.All);

        var probe = new ProbeControl { Name = "probe" };
        var window = new Window("Socket", probe) { ClientSize = new SKSize(320f, 240f) };
        window.Show();

        using RawAutomationClient client = RawAutomationClient.Connect(harness.Port);
        _ = client.Send("""{"id":1,"cmd":"hello"}""");

        string id;

        using (JsonDocument tree = ProtocolHarness.Json(
            client.Send("""{"id":2,"cmd":"tree","windowTitle":"Socket","depth":1}""")))
        {
            id = tree.RootElement.GetProperty("result").GetProperty("root").GetProperty("id").GetString()!;

            using JsonDocument subscribe = ProtocolHarness.Json(
                client.Send($$"""{"id":3,"cmd":"events.subscribe","control":"{{id}}","event":"probe"}"""));

            Assert.IsTrue(subscribe.RootElement.GetProperty("result").GetProperty("subscribed").GetBoolean());
            Assert.AreEqual(1, subscribe.RootElement.GetProperty("result").GetProperty("subscriptions").GetInt32());

            Assert.AreEqual(
                "s1",
                subscribe.RootElement.GetProperty("result").GetProperty("subscriptionId").GetString(),
                "no id was asked for, so the first generated one is reported back");
        }

        using (JsonDocument second = ProtocolHarness.Json(
            client.Send($$"""{"id":4,"cmd":"events.subscribe","control":"{{id}}","event":"probe","subscriptionId":"second"}""")))
        {
            Assert.AreEqual(2, second.RootElement.GetProperty("result").GetProperty("subscriptions").GetInt32());
        }

        Assert.AreEqual(2, probe.HandlerCount, "the control really has two handlers attached");

        client.Dispose();

        // The observable is the control's own handler count, not a log line: a subscription that
        // outlived its connection would still be a handler the control has to invoke. Both of them go,
        // because a connection carries all of its subscriptions out with it.
        Eventually.True(
            () => probe.HandlerCount == 0,
            "every subscription was removed when the connection ended, leaving the control with no handler");

        probe.RaiseProbe();
    }

    [TestMethod]
    public void ExplicitUnsubscribeEndsTheSubscriptionItNames()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        Open("Unsubscribe", probe);
        string id = RootId(harness, "Unsubscribe");

        using (JsonDocument subscribe = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"events.subscribe","control":"{{id}}","event":"probe"}""")))
        {
            Assert.IsTrue(subscribe.RootElement.GetProperty("result").GetProperty("subscribed").GetBoolean());
        }

        Assert.AreEqual(1, probe.HandlerCount);

        // The id is the only thing that names a subscription: a control and an event can carry
        // several, so (control, event) is not an address.
        using (JsonDocument unsubscribe = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"events.unsubscribe","subscriptionId":"s1"}""")))
        {
            JsonElement result = unsubscribe.RootElement.GetProperty("result");
            Assert.IsTrue(result.GetProperty("unsubscribed").GetBoolean());
            Assert.AreEqual(0, result.GetProperty("subscriptions").GetInt32());
            Assert.AreEqual(id, result.GetProperty("control").GetString(), "the reply says what ended");
            Assert.AreEqual("probe", result.GetProperty("event").GetString());
        }

        Assert.AreEqual(0, probe.HandlerCount, "the handler came off the control");
    }

    [TestMethod]
    public void UnsubscribeWithAnUnknownIdIsAnError()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        Open("Unknown", probe);

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"events.unsubscribe","subscriptionId":"s99"}"""));

        Assert.AreEqual(
            "unknown_subscription",
            document.RootElement.GetProperty("error").GetProperty("code").GetString(),
            "an id that names nothing is a fact the client needs, not a silent success");

        // And the form that used to exist is gone: a control and an event do not name one subscription.
        using JsonDocument byPair = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"events.unsubscribe","control":"c1","event":"probe"}"""));

        Assert.AreEqual(
            "invalid_request",
            byPair.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public void ARemovedAndReAddedControlKeepsItsSubscriptionAndItsId()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        var panel = new Panel { Name = "root" };
        panel.Controls.Add(probe);
        Open("Leaving", panel);

        ControlAccessor accessor = ControlAccessors.All.For(probe);
        string subscriptionId = harness.Events!.Subscribe(accessor, probe, "probe", subscriptionId: null);

        Assert.AreEqual(1, probe.HandlerCount);
        Assert.AreEqual(1, harness.Events.SubscriptionCount);

        probe.RaiseProbe();
        Assert.AreEqual(subscriptionId, TakeNotification(harness).GetProperty("subscriptionId").GetString());

        // Removing the control from the tree does not end anything: the subscription, its handler and
        // the strong reference that keeps the control alive all stay. What stops is delivery - a
        // detached control has no window to report against.
        panel.Controls.Remove(probe);

        Assert.AreEqual(1, probe.HandlerCount, "leaving the tree did not remove the handler");
        Assert.AreEqual(1, harness.Events.SubscriptionCount, "and did not end the subscription");

        probe.RaiseProbe();
        Assert.IsFalse(harness.Outbox!.TryTake(out _), "a detached control reports nothing");

        // Put it back, and the same subscription - by the same id - picks up where it left off.
        panel.Controls.Add(probe);
        probe.RaiseProbe();

        JsonElement resumed = TakeNotification(harness);
        Assert.AreEqual(subscriptionId, resumed.GetProperty("subscriptionId").GetString());
        Assert.AreEqual("probe", resumed.GetProperty("event").GetString());
        Assert.AreEqual(1, harness.Events.SubscriptionCount);
    }

    [TestMethod]
    public void TwoSubscriptionsOnOneControlEventBothFireWithTheirOwnIds()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        Open("Twice", probe);

        ControlAccessor accessor = ControlAccessors.All.For(probe);
        string first = harness.Events!.Subscribe(accessor, probe, "probe", subscriptionId: null);
        string second = harness.Events.Subscribe(accessor, probe, "probe", subscriptionId: "mine");

        Assert.AreNotEqual(first, second);
        Assert.AreEqual(2, probe.HandlerCount, "each subscription is its own handler");
        Assert.AreEqual(2, harness.Events.SubscriptionCount);

        probe.RaiseProbe();

        JsonElement one = TakeNotification(harness);
        JsonElement two = TakeNotification(harness);

        CollectionAssert.AreEquivalent(
            new[] { first, second },
            new[] { one.GetProperty("subscriptionId").GetString(), two.GetProperty("subscriptionId").GetString() },
            "both fired, and each notification says which subscription it belongs to");

        // And unsubscribing one leaves the other alone.
        harness.Events.Unsubscribe(first);

        Assert.AreEqual(1, probe.HandlerCount);
        Assert.AreEqual(1, harness.Events.SubscriptionCount);

        probe.RaiseProbe();

        JsonElement survivor = TakeNotification(harness);
        Assert.AreEqual("mine", survivor.GetProperty("subscriptionId").GetString(), "only the survivor fired");
        Assert.IsFalse(harness.Outbox!.TryTake(out _), "and it fired once, not twice");
    }

    [TestMethod]
    public void AClientChosenIdThatIsAlreadyLiveIsRefusedRatherThanReplacingTheSubscription()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        Open("Duplicate", probe);
        string id = RootId(harness, "Duplicate");

        using (JsonDocument first = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"events.subscribe","control":"{{id}}","event":"probe","subscriptionId":"mine"}""")))
        {
            Assert.AreEqual("mine", first.RootElement.GetProperty("result").GetProperty("subscriptionId").GetString());
        }

        using JsonDocument duplicate = ProtocolHarness.Json(
            harness.Send($$"""{"id":2,"cmd":"events.subscribe","control":"{{id}}","event":"probe","subscriptionId":"mine"}"""));

        Assert.AreEqual(
            "duplicate_subscription",
            duplicate.RootElement.GetProperty("error").GetProperty("code").GetString());

        // The refused one changed nothing: one handler, one subscription, and it still fires.
        Assert.AreEqual(1, probe.HandlerCount);
        Assert.AreEqual(1, harness.Events!.SubscriptionCount);

        probe.RaiseProbe();
        JsonElement notification = TakeNotification(harness);
        Assert.AreEqual("mine", notification.GetProperty("subscriptionId").GetString());

        harness.Events.Unsubscribe("mine");
        Assert.AreEqual(0, probe.HandlerCount);
    }

    [TestMethod]
    public void AGeneratedIdStepsPastAnIdTheClientChose()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        Open("Namespace", probe);

        ControlAccessor accessor = ControlAccessors.All.For(probe);

        // The client took the name the generator would have used first. The generator must not collide
        // with it, and must not reuse the id after the client's subscription ends either.
        string chosen = harness.Events!.Subscribe(accessor, probe, "probe", subscriptionId: "s1");
        string generated = harness.Events.Subscribe(accessor, probe, "probe", subscriptionId: null);

        Assert.AreEqual("s1", chosen);
        Assert.AreEqual("s2", generated, "the generated id stepped past the client's");

        harness.Events.Unsubscribe(chosen);
        Assert.AreEqual(
            "s3",
            harness.Events.Subscribe(accessor, probe, "probe", subscriptionId: null),
            "the counter only goes up, so no generated id is ever handed out twice");
    }

    [TestMethod]
    public void AMoveBurstIsCoalescedToOneNotificationPerFrame()
    {
        using ProtocolHarness harness = Create();
        var probe = new MoveProbeControl { Name = "mover" };
        Open("Coalescing", probe);

        ControlAccessor accessor = ControlAccessors.All.For(probe);
        CollectionAssert.Contains(
            accessor.Events.ToArray(),
            "mouseMove",
            "the derived mouseMove pair is the one the generator reports");

        harness.Events!.Subscribe(accessor, probe, "mouseMove", subscriptionId: null);
        Assert.AreEqual(1, probe.MoveHandlerCount);

        for (int index = 0; index < 200; index++)
        {
            probe.RaiseMove(index, index);
        }

        harness.Events.Flush();

        Assert.IsTrue(harness.Outbox!.TryTake(out byte[]? first), "the burst produced a notification");
        using (JsonDocument document = JsonDocument.Parse(first!))
        {
            JsonElement data = document.RootElement.GetProperty("data");
            Assert.AreEqual("control", document.RootElement.GetProperty("event").GetString());
            Assert.AreEqual("mouseMove", data.GetProperty("event").GetString());
            Assert.AreEqual("c1", data.GetProperty("control").GetString());
            Assert.AreEqual("s1", data.GetProperty("subscriptionId").GetString());
            Assert.AreEqual(
                199d,
                data.GetProperty("args").GetProperty("location").GetProperty("x").GetDouble(),
                "the latest position wins");
        }

        Assert.IsFalse(harness.Outbox.TryTake(out _), "a burst inside one frame produced exactly one notification");

        // More moves inside the same frame are still one-per-frame: there is nothing new to report.
        probe.RaiseMove(500, 500);
        harness.Events.Flush();
        Assert.IsFalse(harness.Outbox.TryTake(out _), "the frame has already reported a move");

        // The next frame reports again, once, with the latest position.
        harness.Frames.RecordFrame();
        probe.RaiseMove(700, 700);
        harness.Events.Flush();

        Assert.IsTrue(harness.Outbox.TryTake(out byte[]? second), "the next frame reports the latest position");
        Assert.IsFalse(harness.Outbox.TryTake(out _), "and only once");

        using (JsonDocument document = JsonDocument.Parse(second!))
        {
            Assert.AreEqual(
                700d,
                document.RootElement.GetProperty("data").GetProperty("args").GetProperty("location").GetProperty("x").GetDouble());
        }
    }

    [TestMethod]
    public void CoalescingIsPerSubscriptionSoASecondSubscriberIsNotSwallowedByTheFirst()
    {
        using ProtocolHarness harness = Create();
        var probe = new MoveProbeControl { Name = "mover" };
        Open("TwoMovers", probe);

        ControlAccessor accessor = ControlAccessors.All.For(probe);
        harness.Events!.Subscribe(accessor, probe, "mouseMove", subscriptionId: null);
        harness.Events.Subscribe(accessor, probe, "mouseMove", subscriptionId: "second");

        for (int index = 0; index < 50; index++)
        {
            probe.RaiseMove(index, index);
        }

        harness.Events.Flush();

        JsonElement one = TakeNotification(harness);
        JsonElement two = TakeNotification(harness);

        CollectionAssert.AreEquivalent(
            new[] { "s1", "second" },
            new[] { one.GetProperty("subscriptionId").GetString(), two.GetProperty("subscriptionId").GetString() },
            "coalescing across subscriptions would silently drop one client's interest");

        Assert.IsFalse(harness.Outbox!.TryTake(out _), "each subscription reports once per frame, not more");
    }

    [TestMethod]
    public void ADetachedControlAnswersForPropertiesAndRefusesWhatNeedsAWindow()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe", Text = "still here" };
        var panel = new Panel { Name = "root" };
        panel.Controls.Add(probe);
        Open("Detaching", panel);

        string id = ChildId(harness, "Detaching", "probe");
        panel.Controls.Remove(probe);

        // The id still resolves - the server is holding the object - so `get` answers, and `list`
        // describes the type. `unknown_control` here would be a lie.
        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"control.props","control":"{{id}}","action":"get","names":["Text"]}""")))
        {
            Assert.AreEqual("still here", document.RootElement.GetProperty("result").GetProperty("values").GetProperty("Text").GetString());
        }

        // What needs a window answers precisely: a tree has positions in window coordinates, focus
        // needs a host, and a write's frame needs something to paint.
        AssertError(
            harness.Send($$"""{"id":2,"cmd":"tree","control":"{{id}}"}"""),
            "control_detached");

        AssertError(
            harness.Send($$"""{"id":3,"cmd":"control.action","control":"{{id}}","action":"focus"}"""),
            "control_detached");

        AssertError(
            harness.Send($$"""{"id":4,"cmd":"control.props","control":"{{id}}","action":"set","property":"Text","value":"x"}"""),
            "control_detached");

        // And it is not in any tree, so nothing lists it.
        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":5,"cmd":"tree","windowTitle":"Detaching","depth":2}""")))
        {
            Assert.AreEqual(1, document.RootElement.GetProperty("result").GetProperty("nodes").GetInt32());
        }
    }

    [TestMethod]
    public void ADetachedControlStillUnsubscribesByItsSubscriptionId()
    {
        using ProtocolHarness harness = Create();
        var probe = new ProbeControl { Name = "probe" };
        var panel = new Panel { Name = "root" };
        panel.Controls.Add(probe);
        Open("Gone", panel);

        ControlAccessor accessor = ControlAccessors.All.For(probe);
        harness.Events!.Subscribe(accessor, probe, "probe", subscriptionId: null);
        panel.Controls.Remove(probe);

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"events.unsubscribe","subscriptionId":"s1"}""")))
        {
            Assert.IsTrue(document.RootElement.GetProperty("result").GetProperty("unsubscribed").GetBoolean());
        }

        Assert.AreEqual(0, probe.HandlerCount, "the handler came off the control it no longer shares a window with");
        Assert.AreEqual(0, harness.Events.SubscriptionCount);
    }

    [TestMethod]
    public void ACollectedControlRetiresItsSubscriptionAndSaysSoOnTheNextRequest()
    {
        using ProtocolHarness harness = Create();

        string subscriptionId = SubscribeToACollectableControl(harness);

        // The subscription exists while the control it names does not: the only strong reference died
        // with the helper below, and the subscription holds a weak one by design. A request is what
        // makes the connection sweep - the reliable half of collection detection, which needs no
        // finalizer to have run.
        Assert.AreEqual(1, harness.Events!.SubscriptionCount);

        ForceCollection();

        harness.Send("""{"id":1,"cmd":"ping"}""");

        JsonElement ended = TakeSubscriptionEnded(harness);
        Assert.AreEqual(subscriptionId, ended.GetProperty("subscriptionId").GetString());
        Assert.AreEqual("control_collected", ended.GetProperty("reason").GetString());
        Assert.IsFalse(ended.TryGetProperty("control", out _), "the message is about the subscription, not the control");

        Assert.AreEqual(0, harness.Events.SubscriptionCount, "the subscription was retired");

        // The id is gone with it: ids are never reused, so this is a permanent answer rather than a
        // hint that something else now holds the number.
        AssertError(
            harness.Send($$"""{"id":2,"cmd":"events.unsubscribe","subscriptionId":"{{subscriptionId}}"}"""),
            "unknown_subscription");
    }

    [TestMethod]
    public void ACollectedControlThatStopsANameResolvingIsUnknownRatherThanSilentlyRetargeted()
    {
        using ProtocolHarness harness = Create();

        string id = SubscribeToACollectableControl(harness);
        ForceCollection();
        harness.Send("""{"id":1,"cmd":"ping"}""");

        // The registry pruned the dead entry in the same sweep, so the id names nothing - and because
        // the counter only goes up, it never will again.
        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":10,"cmd":"control.props","control":"{{id}}","action":"list"}"""));

        Assert.AreEqual(
            "unknown_control",
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public void TheTrackerFinalizerAnnouncesACollectedControlToAClientThatHasGoneQuiet()
    {
        using ProtocolHarness harness = Create();

        string subscriptionId = SubscribeToACollectableControl(harness);

        // No request is sent after this point, so the sweep cannot be what notices. This is the
        // best-effort half: a finalizer on the tracker the control's ConditionalWeakTable entry held.
        // It is timing-dependent by nature, so the assertion is a bounded wait rather than a sleep, and
        // the deterministic half lives in the test above.
        ForceCollection();

        JsonElement? ended = null;
        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // The pause between polls is a wait on the deadline's own handle: the finalizer is what the
        // test is waiting for, and the deadline is a hang guard rather than a threshold.
        while (!timeoutSource.IsCancellationRequested && ended is null)
        {
            if (harness.Outbox!.TryTake(out byte[]? line))
            {
                using JsonDocument document = JsonDocument.Parse(line!);

                if (document.RootElement.GetProperty("event").GetString() == "subscriptionEnded")
                {
                    ended = document.RootElement.GetProperty("data").Clone();
                }
            }
            else
            {
                timeoutSource.Token.WaitHandle.WaitOne(10);
            }
        }

        Assert.IsTrue(ended.HasValue, "the finalizer reported the collection without a request being sent");
        Assert.AreEqual(subscriptionId, ended!.Value.GetProperty("subscriptionId").GetString());
        Assert.AreEqual("control_collected", ended.Value.GetProperty("reason").GetString());
    }

    /// <summary>
    /// Subscribes to a control that nothing else holds, and lets it die.
    /// </summary>
    /// <returns>The subscription id.</returns>
    /// <remarks>
    /// The control is created in a method of its own and never returned, so once this frame is gone the
    /// only reference to it is the subscription's, and that one is weak by design.
    /// <c>NoInlining</c> keeps the JIT from extending the local's life into the caller's frame, which is
    /// what would otherwise keep the control alive through the caller's collection.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string SubscribeToACollectableControl(ProtocolHarness harness)
    {
        var probe = new ProbeControl { Name = "doomed" };
        ControlAccessor accessor = ControlAccessors.All.For(probe);

        return harness.Events!.Subscribe(accessor, probe, "probe", subscriptionId: null);
    }

    private static void ForceCollection()
    {
        for (int round = 0; round < 3; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        GC.Collect();
    }

    [TestMethod]
    public void WaitSucceedsWhenThePredicateHolds()
    {
        using ProtocolHarness harness = Create();

        Task<string?> waiting = Task.Run(
            () => harness.Send("""{"id":1,"cmd":"wait","frame":2,"timeoutMs":5000}"""));

        Assert.IsTrue(
            ProtocolHarness.RecordFramesUntilCompleted(waiting, harness.Frames.RecordFrame, ProtocolHarness.CommandDeadline),
            "the wait did not answer");

        using JsonDocument document = ProtocolHarness.Json(waiting.Result);
        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("frame", result.GetProperty("predicate").GetString());
        Assert.IsTrue(result.GetProperty("satisfied").GetBoolean());
        Assert.IsTrue(result.GetProperty("value").GetInt64() >= 2);
    }

    [TestMethod]
    public void WaitReturnsTheFinalReadingWhenItTimesOut()
    {
        using ProtocolHarness harness = Create();
        var panel = new Panel { Name = "waiting", Text = "not yet" };
        Open("Waiting", panel);

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"wait","windowTitle":"Waiting","controlName":"waiting","property":"Text","equals":"never","timeoutMs":40}""")))
        {
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.AreEqual("property", result.GetProperty("predicate").GetString());
            Assert.IsFalse(result.GetProperty("satisfied").GetBoolean(), "a timeout is an answer, not an error");
            Assert.AreEqual("not yet", result.GetProperty("value").GetString(), "and it carries what the value actually was");
        }

        using (JsonDocument frame = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"wait","frame":99,"timeoutMs":20}""")))
        {
            Assert.IsFalse(frame.RootElement.GetProperty("result").GetProperty("satisfied").GetBoolean());
            Assert.AreEqual(0, frame.RootElement.GetProperty("result").GetProperty("value").GetInt64());
        }
    }

    [TestMethod]
    public void WaitCanWatchAWindowStateAndAControlsPresence()
    {
        using ProtocolHarness harness = Create();
        Window window = Open("Stateful", new Panel());
        string id = RootId(harness, "Stateful");

        Task<string?> waiting = Task.Run(
            () => harness.Send("""{"id":1,"cmd":"wait","windowTitle":"Stateful","state":"minimized","timeoutMs":5000}"""));

        window.State = WindowState.Minimized;
        Assert.IsTrue(waiting.Wait(TimeSpan.FromSeconds(10)), "the wait answered");

        using (JsonDocument document = ProtocolHarness.Json(waiting.Result))
        {
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.IsTrue(result.GetProperty("satisfied").GetBoolean());
            Assert.AreEqual("minimized", result.GetProperty("value").GetString());
        }

        using (JsonDocument exists = ProtocolHarness.Json(
            harness.Send($$"""{"id":2,"cmd":"wait","control":"{{id}}","exists":true,"timeoutMs":1000}""")))
        {
            Assert.IsTrue(exists.RootElement.GetProperty("result").GetProperty("satisfied").GetBoolean());
            Assert.IsTrue(exists.RootElement.GetProperty("result").GetProperty("value").GetBoolean());
        }

        using (JsonDocument gone = ProtocolHarness.Json(
            harness.Send("""{"id":3,"cmd":"wait","control":"c999","exists":false,"timeoutMs":1000}""")))
        {
            Assert.IsTrue(gone.RootElement.GetProperty("result").GetProperty("satisfied").GetBoolean());
            Assert.IsFalse(gone.RootElement.GetProperty("result").GetProperty("value").GetBoolean());
        }
    }

    [TestMethod]
    public void HelloReportsThatGeneratedAccessorsAreAttachedAndHowManyTypesTheyCover()
    {
        using ProtocolHarness harness = Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));
        JsonElement accessors = document.RootElement.GetProperty("result").GetProperty("accessors");

        Assert.IsTrue(accessors.GetProperty("attached").GetBoolean());
        Assert.AreEqual(ControlAccessors.All.CoveredTypeCount, accessors.GetProperty("types").GetInt32());
        Assert.IsTrue(
            accessors.GetProperty("types").GetInt32() > 1,
            "the set covers the library's controls as well as the floor");
    }

    [TestMethod]
    public void HelloReportsThatNoAccessorsAreAttachedWhenTheApplicationPassedNone()
    {
        using ProtocolHarness harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));
        JsonElement accessors = document.RootElement.GetProperty("result").GetProperty("accessors");

        Assert.IsFalse(accessors.GetProperty("attached").GetBoolean());
        Assert.AreEqual(0, accessors.GetProperty("types").GetInt32());
        Assert.IsTrue(accessors.TryGetProperty("reason", out _), "and says why property access is unavailable");
    }

    [TestMethod]
    public void APropertyCommandWithoutAccessorsAnswersNoAccessorsRatherThanThrowing()
    {
        using ProtocolHarness harness = ProtocolHarness.Create();
        var panel = new Panel { Name = "unreachable" };
        Open("Bare", panel);

        using (JsonDocument props = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"control.props","windowTitle":"Bare","controlName":"unreachable","action":"list"}""")))
        {
            Assert.AreEqual(
                AutomationErrorCodes.NoAccessors,
                props.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using (JsonDocument events = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"events.subscribe","windowTitle":"Bare","controlName":"unreachable","event":"click"}""")))
        {
            Assert.AreEqual(
                AutomationErrorCodes.NoAccessors,
                events.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [TestMethod]
    public void TheCapabilityListIsStillTheCommandTable()
    {
        using ProtocolHarness harness = Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));
        string[] capabilities = document.RootElement
            .GetProperty("result")
            .GetProperty("capabilities")
            .EnumerateArray()
            .Select(element => element.GetString()!)
            .ToArray();

        CollectionAssert.AreEqual(harness.Registry.Names.ToArray(), capabilities);

        foreach (string expected in new[] { "tree", "control.props", "control.action", "events.subscribe", "events.unsubscribe", "wait" })
        {
            CollectionAssert.Contains(capabilities, expected);
        }
    }


    private static ProtocolHarness Create() => ProtocolHarness.Create(accessors: ControlAccessors.All);

    /// <summary>
    /// Takes one queued notification and answers its <c>data</c> object.
    /// </summary>
    /// <remarks>
    /// Cloned out of the document because the document is disposed at the end of this method, and a
    /// <see cref="JsonElement"/> does not outlive it.
    /// </remarks>
    private static JsonElement TakeNotification(ProtocolHarness harness)
    {
        Assert.IsTrue(harness.Outbox!.TryTake(out byte[]? line), "a notification was expected");

        using JsonDocument document = JsonDocument.Parse(line!);
        Assert.AreEqual("control", document.RootElement.GetProperty("event").GetString());

        return document.RootElement.GetProperty("data").Clone();
    }

    /// <summary>
    /// Takes one <c>subscriptionEnded</c> notification and answers its <c>data</c> object.
    /// </summary>
    /// <remarks>
    /// A separate reader from <see cref="TakeNotification"/> on purpose: the two envelopes carry
    /// different things, and a test that accepted either would not be asserting the shape the protocol
    /// states.
    /// </remarks>
    private static JsonElement TakeSubscriptionEnded(ProtocolHarness harness)
    {
        Assert.IsTrue(harness.Outbox!.TryTake(out byte[]? line), "a subscription-end notification was expected");

        using JsonDocument document = JsonDocument.Parse(line!);
        Assert.AreEqual(
            "subscriptionEnded",
            document.RootElement.GetProperty("event").GetString(),
            "the message is about the subscription, so it has its own envelope");

        return document.RootElement.GetProperty("data").Clone();
    }

    private static void AssertError(string? response, string code)
    {
        using JsonDocument document = ProtocolHarness.Json(response);

        Assert.IsTrue(
            document.RootElement.TryGetProperty("error", out JsonElement error),
            $"expected {code}, and got {response}");

        Assert.AreEqual(code, error.GetProperty("code").GetString(), response);
    }

    private static Window Open(string title, Control? content = null)
    {
        var window = new Window(title, content) { ClientSize = new SKSize(400f, 300f) };
        window.Show();
        return window;
    }

    private static string RootId(ProtocolHarness harness, string windowTitle)
    {
        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"tree","windowTitle":"{{windowTitle}}","depth":0}"""));

        return document.RootElement.GetProperty("result").GetProperty("root").GetProperty("id").GetString()!;
    }

    /// <summary>The id of the control of that name, one level under the window's root.</summary>
    private static string ChildId(ProtocolHarness harness, string windowTitle, string name)
    {
        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":1,"cmd":"tree","windowTitle":"{{windowTitle}}","depth":2}"""));

        foreach (JsonElement child in document.RootElement
            .GetProperty("result")
            .GetProperty("root")
            .GetProperty("children")
            .EnumerateArray())
        {
            if (child.GetProperty("name").GetString() == name)
            {
                return child.GetProperty("id").GetString()!;
            }
        }

        throw new AssertFailedException($"No control of \"{name}\" under the window \"{windowTitle}\".");
    }

    private static void Set(ProtocolHarness harness, string controlId, string property, string json)
    {
        string request =
            $$"""{"id":1,"cmd":"control.props","control":"{{controlId}}","action":"set","property":"{{property}}","value":{{json}},"timeoutMs":5000}""";

        string response = harness.SendWithFrame(request);

        using JsonDocument document = ProtocolHarness.Json(response);
        Assert.IsTrue(
            document.RootElement.TryGetProperty("result", out _),
            $"setting {property} failed: {response}");
    }

    /// <summary>Sets a property by name in a window and answers the reply's <c>result</c>.</summary>
    private static JsonElement SetAndReadBack(
        ProtocolHarness harness,
        string property,
        string json,
        int timeoutMs,
        string? controlId = null)
    {
        string target = controlId is null
            ? """ "windowTitle":"Unpainted","controlName":"unpainted" """
            : $$""" "control":"{{controlId}}" """;

        string request =
            $$"""{"id":1,"cmd":"control.props",{{target}},"action":"set","property":"{{property}}","value":{{json}},"timeoutMs":{{timeoutMs}}}""";

        using JsonDocument document = ProtocolHarness.Json(harness.Send(request));
        Assert.IsTrue(
            document.RootElement.TryGetProperty("result", out JsonElement result),
            $"setting {property} failed: {request}");

        return result.Clone();
    }

    private static JsonElement? Find(JsonElement descriptors, string name)
    {
        foreach (JsonElement descriptor in descriptors.EnumerateArray())
        {
            if (descriptor.GetProperty("name").GetString() == name)
            {
                return descriptor;
            }
        }

        return null;
    }

    /// <summary>
    /// A control the generator cannot name, and therefore does not cover.
    /// </summary>
    /// <remarks>
    /// Private nesting is what makes it unreachable from generated code, which is the same rule the
    /// catalog applies to a non-public type in another assembly.
    /// </remarks>
    private sealed class HiddenControl : Control;
}
