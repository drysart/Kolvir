using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The window layer: listing, describing, subwindows, the menu bar and the actions.
/// </summary>
/// <remarks>
/// <para>
/// These drive a real <see cref="AutomationSession"/> against real <see cref="Window"/> objects on the
/// headless backend, which is the same application model a desktop uses with a backend that needs no
/// display. The windows are registered by <see cref="Window.Show"/> and are laid out, so every read a
/// command makes is a read of a window that really exists - what they are not is <em>shown</em>, which
/// only happens inside <see cref="Application.Run"/>, and
/// <see cref="HeadlessDemoAutomationTests"/> is where a loop and a shown window are.
/// </para>
/// <para>
/// The ids are the point of most of these cases. A listing issues them, they survive another window
/// opening, and they stop resolving when their window closes - so a script that held one learns it is
/// stale rather than driving whatever window took its place.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class WindowCommandTests
{
    [TestMethod]
    public void WindowListReportsEveryTopLevelWindowWithItsOwner()
    {
        using var harness = ProtocolHarness.Create();
        Window main = Open("Main", new SKSize(800f, 600f));
        Open("Owned", new SKSize(400f, 200f), owner: main);
        main.MinimumClientSize = new SKSize(320f, 240f);

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"window.list"}"""));
        JsonElement windows = document.RootElement.GetProperty("result").GetProperty("windows");

        Assert.AreEqual(2, windows.GetArrayLength(), "both open windows are listed");

        JsonElement first = windows[0];
        Assert.AreEqual("w1", first.GetProperty("id").GetString());
        Assert.AreEqual("Main", first.GetProperty("title").GetString());
        Assert.AreEqual("normal", first.GetProperty("state").GetString());
        Assert.AreEqual(800d, first.GetProperty("clientSize").GetProperty("width").GetDouble());
        Assert.AreEqual(600d, first.GetProperty("clientSize").GetProperty("height").GetDouble());
        Assert.AreEqual(320d, first.GetProperty("minimumClientSize").GetProperty("width").GetDouble());
        Assert.AreEqual(JsonValueKind.Null, first.GetProperty("maximumClientSize").ValueKind, "a backend with no limit reports null");
        Assert.IsTrue(first.GetProperty("resizable").GetBoolean());
        Assert.IsFalse(first.GetProperty("topMost").GetBoolean());
        Assert.IsFalse(first.GetProperty("hasMenuBar").GetBoolean(), "this window has no menu bar");
        Assert.AreEqual(1d, first.GetProperty("scaleFactor").GetDouble(), "the headless display is 1:1");
        Assert.AreEqual(96d, first.GetProperty("dpi").GetDouble());
        Assert.IsTrue(first.GetProperty("ownsWindows").GetBoolean(), "it owns the second window");
        Assert.AreEqual(JsonValueKind.Null, first.GetProperty("ownerId").ValueKind, "and nothing owns it");

        JsonElement second = windows[1];
        Assert.AreEqual("w2", second.GetProperty("id").GetString());
        Assert.AreEqual("Owned", second.GetProperty("title").GetString());
        Assert.AreEqual("w1", second.GetProperty("ownerId").GetString(), "the owner is named by its id");
        Assert.IsFalse(second.GetProperty("ownsWindows").GetBoolean());
        Assert.IsFalse(second.GetProperty("shown").GetBoolean(), "a window registered outside a loop is not shown yet");
    }

    [TestMethod]
    public void AnIdSurvivesAnotherWindowOpening()
    {
        using var harness = ProtocolHarness.Create();
        Window first = Open("First");

        Assert.AreEqual("w1", IdOfFirstWindow(harness), "the first listing issues w1");

        // A window that opens between two listings must not shift the ids a script already holds. A
        // position in Application.Windows would: this is the case that rejects one.
        Open("Second");

        Assert.AreEqual("w1", IdOfFirstWindow(harness), "the first window keeps its id");
        Assert.AreEqual("w2", harness.Windows.IdOf(harness.Application.Windows[1]));

        // And it is still the same window, not merely the same number.
        using JsonDocument get = ProtocolHarness.Json(harness.Send("""{"id":3,"cmd":"window.get","window":"w1"}"""));
        Assert.AreEqual("First", get.RootElement.GetProperty("result").GetProperty("title").GetString());

        Assert.IsNotNull(first);
    }

    [TestMethod]
    public void WindowGetReportsAWindowThatOwnsAndAWindowThatIsOwned()
    {
        using var harness = ProtocolHarness.Create();
        Window main = Open("Main");
        Window owned = Open("Owned", owner: main);

        main.MenuBar = new MenuBar(new Menu("&File", new MenuItem("&Open")));
        main.Host.AddOverlay(new Panel());
        main.ClientSize = new SKSize(640f, 480f);

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"window.list"}""")))
        {
            Assert.AreEqual(2, document.RootElement.GetProperty("result").GetProperty("windows").GetArrayLength());
        }

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":2,"cmd":"window.get","window":"w1"}""")))
        {
            JsonElement result = document.RootElement.GetProperty("result");

            Assert.AreEqual("w1", result.GetProperty("id").GetString());
            Assert.IsTrue(result.GetProperty("ownsWindows").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, result.GetProperty("ownerId").ValueKind);
            Assert.AreEqual("system", result.GetProperty("chrome").GetString());
            Assert.AreEqual("none", result.GetProperty("captionButtons").GetString());
            Assert.IsFalse(result.GetProperty("chromeCapabilities").GetProperty("borderless").GetBoolean());
            Assert.AreEqual(640d, result.GetProperty("hostClientSize").GetProperty("width").GetDouble());
            Assert.AreEqual(1, result.GetProperty("overlayCount").GetInt32(), "the overlay layer is counted");
            Assert.IsTrue(result.GetProperty("hasMenuBar").GetBoolean());

            JsonElement menu = result.GetProperty("menu");
            Assert.AreEqual("kolvir", menu.GetProperty("presentation").GetString());
            Assert.AreEqual("window", menu.GetProperty("owner").GetString(), "this window carries its own bar");
            Assert.IsFalse(menu.GetProperty("open").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, menu.GetProperty("openIndex").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, result.GetProperty("focused").ValueKind, "a headless window holds no focus");
            Assert.AreEqual(JsonValueKind.Null, result.GetProperty("hovered").ValueKind);
        }

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":3,"cmd":"window.get","window":"w2"}""")))
        {
            JsonElement result = document.RootElement.GetProperty("result");

            Assert.AreEqual("w1", result.GetProperty("ownerId").GetString());
            Assert.IsFalse(result.GetProperty("ownsWindows").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, result.GetProperty("menu").ValueKind, "it shows no bar at all");
            Assert.AreEqual(0, result.GetProperty("overlayCount").GetInt32());

            Assert.IsNotNull(owned);
        }
    }

    [TestMethod]
    public void WindowGetCanAddressAWindowByItsTitle()
    {
        using var harness = ProtocolHarness.Create();
        Open("Only one");

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.get","windowTitle":"Only one"}"""));

        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("w1", result.GetProperty("id").GetString(), "the reply names the id it resolved to");
        Assert.AreEqual("Only one", result.GetProperty("title").GetString());
    }

    [TestMethod]
    public void TwoWindowsWithOneTitleAreRefusedRatherThanGuessedAt()
    {
        using var harness = ProtocolHarness.Create();
        Open("Same");
        Open("Same");

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.get","windowTitle":"Same"}"""));

        Assert.AreEqual(AutomationErrorCodes.AmbiguousWindow, ErrorCode(document));
    }

    [TestMethod]
    public void ARequestThatNamesItsWindowTwiceOrNotAtAllIsRefused()
    {
        using var harness = ProtocolHarness.Create();
        Open("Main");

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.get","window":"w1","windowTitle":"Main"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.InvalidRequest, ErrorCode(document));
        }

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":2,"cmd":"window.get"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.InvalidRequest, ErrorCode(document));
        }
    }

    [TestMethod]
    public void WindowSubwindowsReportsOwnedWindowsNestedAndTheOverlayLayer()
    {
        using var harness = ProtocolHarness.Create();
        Window main = Open("Main");
        Window dialog = Open("Dialog", owner: main);
        Open("Nested", owner: dialog);

        main.MenuBar = new MenuBar(new Menu("&File", new MenuItem("&Open")));
        main.Host.AddOverlay(new Label("popup") { Id = "the-popup" });

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.subwindows","window":"w1"}"""));

        JsonElement result = document.RootElement.GetProperty("result");

        Assert.AreEqual("w1", result.GetProperty("window").GetString());

        JsonElement owned = result.GetProperty("ownedWindows");
        Assert.AreEqual(1, owned.GetArrayLength(), "only the window it owns directly is a child");
        Assert.AreEqual("w2", owned[0].GetProperty("id").GetString());
        Assert.AreEqual("Dialog", owned[0].GetProperty("title").GetString());

        JsonElement children = owned[0].GetProperty("children");
        Assert.AreEqual(1, children.GetArrayLength(), "a dialog owned by a dialog is expressible");
        Assert.AreEqual("w3", children[0].GetProperty("id").GetString());
        Assert.AreEqual("Nested", children[0].GetProperty("title").GetString());
        Assert.AreEqual(0, children[0].GetProperty("children").GetArrayLength());

        JsonElement overlays = result.GetProperty("overlays");
        Assert.AreEqual(1, overlays.GetArrayLength());
        Assert.AreEqual("the-popup", overlays[0].GetProperty("id").GetString());
        Assert.AreEqual("Label", overlays[0].GetProperty("name").GetString());
        Assert.AreEqual("Kolvir.Label", overlays[0].GetProperty("type").GetString());
        Assert.AreEqual(0, overlays[0].GetProperty("index").GetInt32());

        Assert.AreEqual("kolvir", result.GetProperty("menuBarPresentation").GetString());
        Assert.AreEqual("window", result.GetProperty("menuBarOwner").GetString());
    }

    [TestMethod]
    public void WindowMenuReportsTheBarAsATreeWithItsShortcutsAndState()
    {
        using var harness = ProtocolHarness.Create();
        Window main = Open("Main");

        var recent = new MenuItem("&Recent");
        recent.SubItems.Add(new MenuItem("&Older", () => { }) { Enabled = false });

        main.MenuBar = new MenuBar(
            new Menu(
                "&File",
                new MenuItem("&Open", () => { }) { Shortcut = new Shortcut(Key.O, Modifiers.Control) },
                MenuItem.Separator,
                new MenuItem("&Pin", () => { }) { Checked = true },
                recent));

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.menu","window":"w1"}"""));

        JsonElement bar = document.RootElement.GetProperty("result").GetProperty("menuBar");

        Assert.AreEqual("kolvir", bar.GetProperty("presentation").GetString());
        Assert.AreEqual("window", bar.GetProperty("owner").GetString());

        JsonElement menus = bar.GetProperty("menus");
        Assert.AreEqual(1, menus.GetArrayLength());

        JsonElement file = menus[0];
        Assert.AreEqual("0", file.GetProperty("path").GetString());
        Assert.AreEqual("&File", file.GetProperty("text").GetString(), "the text is reported as written");
        Assert.AreEqual("File", file.GetProperty("displayText").GetString(), "and as drawn");
        Assert.AreEqual("F", file.GetProperty("mnemonic").GetString());

        JsonElement items = file.GetProperty("items");
        Assert.AreEqual(4, items.GetArrayLength());

        Assert.AreEqual("0.0", items[0].GetProperty("path").GetString());
        Assert.AreEqual(Accelerators.Of("O"), items[0].GetProperty("shortcut").GetString());
        Assert.IsFalse(items[0].GetProperty("separator").GetBoolean());
        Assert.IsTrue(items[0].GetProperty("enabled").GetBoolean());

        Assert.IsTrue(items[1].GetProperty("separator").GetBoolean(), "a separator is an item and says so");

        Assert.IsTrue(items[2].GetProperty("checked").GetBoolean(), "the live checked state is reported");

        Assert.IsTrue(items[3].GetProperty("submenu").GetBoolean());
        JsonElement older = items[3].GetProperty("items")[0];
        Assert.AreEqual("0.3.0", older.GetProperty("path").GetString(), "a nested item's path is its index path");
        Assert.IsFalse(older.GetProperty("enabled").GetBoolean());
    }

    [TestMethod]
    public void WindowMenuFallsBackToTheApplicationsBarAndNamesItsPresentation()
    {
        var options = new ApplicationOptions
        {
            ApplicationName = "Automation Test",
            MenuBar = new MenuBar(new Menu("&Help", new MenuItem("&About"))),
            MenuPresentation = MenuPresentation.Native,
        };

        using var harness = ProtocolHarness.Create(applicationOptions: options);
        Open("Main");

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.menu","window":"w1"}"""));

        JsonElement bar = document.RootElement.GetProperty("result").GetProperty("menuBar");

        Assert.AreEqual("native", bar.GetProperty("presentation").GetString(), "the platform draws this bar");
        Assert.AreEqual("application", bar.GetProperty("owner").GetString(), "and the window inherits it");
        Assert.AreEqual("&Help", bar.GetProperty("menus")[0].GetProperty("text").GetString());
    }

    [TestMethod]
    public void EveryActionReportsTheStateItChanged()
    {
        using var harness = ProtocolHarness.Create();
        Window window = Open("Main", new SKSize(400f, 300f));

        int activations = 0;
        window.AddActivatedHandler(_ => activations++);

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.action","window":"w1","action":"set_title","title":"Renamed"}""")))
        {
            Assert.AreEqual("Renamed", document.RootElement.GetProperty("result").GetProperty("title").GetString());
            Assert.AreEqual("Renamed", window.Title, "the window really was renamed");
        }

        AssertState(harness, "minimize", "minimized");
        Assert.AreEqual(WindowState.Minimized, window.State);
        AssertState(harness, "maximize", "maximized");
        Assert.AreEqual(WindowState.Maximized, window.State);
        AssertState(harness, "restore", "normal");
        Assert.AreEqual(WindowState.Normal, window.State);

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":5,"cmd":"window.action","window":"w1","action":"move","x":120,"y":64}""")))
        {
            JsonElement location = document.RootElement.GetProperty("result").GetProperty("location");
            Assert.AreEqual(120d, location.GetProperty("x").GetDouble());
            Assert.AreEqual(64d, location.GetProperty("y").GetDouble());
            Assert.AreEqual(new SKPoint(120f, 64f), window.Location);
        }

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":6,"cmd":"window.action","window":"w1","action":"resize","width":640,"height":480}""")))
        {
            JsonElement size = document.RootElement.GetProperty("result").GetProperty("clientSize");
            Assert.AreEqual(640d, size.GetProperty("width").GetDouble());
            Assert.AreEqual(480d, size.GetProperty("height").GetDouble());
            Assert.AreEqual(new SKSize(640f, 480f), window.ClientSize);
        }

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":7,"cmd":"window.action","window":"w1","action":"activate"}""")))
        {
            Assert.AreEqual("activate", document.RootElement.GetProperty("result").GetProperty("action").GetString());
        }

        Assert.AreEqual(1, activations, "the platform half really ran the activation");
    }

    [TestMethod]
    public void ClosingAWindowIsReportedAndTheWindowIsGone()
    {
        using var harness = ProtocolHarness.Create();
        Window window = Open("Main");

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.action","window":"w1","action":"close"}"""));

        JsonElement result = document.RootElement.GetProperty("result");
        Assert.AreEqual("close", result.GetProperty("action").GetString());
        Assert.IsTrue(result.GetProperty("closed").GetBoolean());
        Assert.IsTrue(window.IsClosed, "the window really closed");

        using JsonDocument list = ProtocolHarness.Json(harness.Send("""{"id":3,"cmd":"window.list"}"""));
        Assert.AreEqual(0, list.RootElement.GetProperty("result").GetProperty("windows").GetArrayLength());
    }

    [TestMethod]
    public void AnActionThePublicApiCannotPerformIsNamedRatherThanFaked()
    {
        using var harness = ProtocolHarness.Create();
        Open("Main");

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.action","window":"w1","action":"deactivate"}"""));

        Assert.AreEqual(AutomationErrorCodes.UnsupportedAction, ErrorCode(document));
        StringAssert.Contains(
            document.RootElement.GetProperty("error").GetProperty("message").GetString(),
            "activate",
            "the message says what to do instead");
    }

    [TestMethod]
    public void AnActionNamingNativeModeIsRefused()
    {
        using var harness = ProtocolHarness.Create();
        Open("Main");
        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.action","window":"w1","action":"minimize","mode":"native"}"""));

        Assert.AreEqual(AutomationErrorCodes.ModeNotSupported, ErrorCode(document));
    }

    [TestMethod]
    public void ASessionWhoseDefaultModeIsNativeRefusesWindowActionsWithoutAWordAboutIt()
    {
        using var harness = ProtocolHarness.Create(options => options.DefaultMode = AutomationInputMode.Native);
        Window window = Open("Main");
        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.action","window":"w1","action":"minimize"}"""));

        Assert.AreEqual(
            AutomationErrorCodes.ModeNotSupported,
            ErrorCode(document),
            "the session asked for native semantics, and this layer cannot give them");

        Assert.AreEqual(WindowState.Normal, window.State, "nothing was done behind the script's back");

        // The same session can still be asked for the virtual action explicitly, which is what makes
        // the refusal a refusal of the mode rather than of the command.
        using JsonDocument accepted = ProtocolHarness.Json(
            harness.Send("""{"id":3,"cmd":"window.action","window":"w1","action":"minimize","mode":"virtual"}"""));

        Assert.AreEqual("minimized", accepted.RootElement.GetProperty("result").GetProperty("state").GetString());
    }

    [TestMethod]
    public void AnActionWithAnUnusableArgumentIsRefusedBeforeTheWindowIsTouched()
    {
        using var harness = ProtocolHarness.Create();
        Window window = Open("Main", new SKSize(400f, 300f));
        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        foreach (string request in new[]
        {
            """{"id":1,"cmd":"window.action","window":"w1","action":"resize","width":0,"height":100}""",
            """{"id":2,"cmd":"window.action","window":"w1","action":"resize","width":100}""",
            """{"id":3,"cmd":"window.action","window":"w1","action":"move","x":10}""",
            """{"id":4,"cmd":"window.action","window":"w1","action":"set_title"}""",
            """{"id":5,"cmd":"window.action","window":"w1","action":"teleport"}""",
            """{"id":6,"cmd":"window.action","window":"w1","action":"minimize","mode":"sideways"}""",
            """{"id":7,"cmd":"window.action","window":"w1"}""",
        })
        {
            using JsonDocument document = ProtocolHarness.Json(harness.Send(request));

            Assert.AreEqual(
                AutomationErrorCodes.InvalidRequest,
                ErrorCode(document),
                $"the request was {request}");
        }

        Assert.AreEqual(new SKSize(400f, 300f), window.ClientSize, "no refused request changed the window");
        Assert.AreEqual(new SKPoint(0f, 0f), window.Location);
        Assert.AreEqual(WindowState.Normal, window.State);
    }

    [TestMethod]
    public void AnUnknownWindowIdFailsCleanlyAndTheConnectionKeepsServing()
    {
        using var harness = ProtocolHarness.Create();
        Open("Main");

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"window.get","window":"w42"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.UnknownWindow, ErrorCode(document));
        }

        Assert.AreEqual("""{"id":2,"result":{"pong":true}}""", harness.Send("""{"id":2,"cmd":"ping"}"""));
    }

    [TestMethod]
    public void AWindowThatClosedDuringAPaintIsGoneFromTheListingBeforeItsTeardownRuns()
    {
        using var harness = ProtocolHarness.Create();
        Window main = Open("Main");
        Window owned = Open("Owned", owner: main);

        Assert.AreEqual("w1", IdOfFirstWindow(harness));

        // Closing from inside a paint is the one case the application defers: the surface it is
        // painting must not be torn down underneath it, so the window becomes closed immediately and
        // its teardown - and the removal from the application's list - moves to the next loop turn.
        // This harness never runs one, which is what makes that state reachable as an assertion rather
        // than as the race a CI runner found: a listing taken right after the close must not see it.
        using IDisposable hook = UiHost.AddFrameStartingHandler(
            host =>
            {
                if (ReferenceEquals(host, owned.Host))
                {
                    owned.Close();
                }
            });

        using (var bitmap = new SKBitmap(8, 8))
        using (var canvas = new SKCanvas(bitmap))
        {
            owned.Host.Paint(canvas);
        }

        Assert.IsTrue(owned.IsClosed, "the window answered that it closed");
        Assert.IsTrue(
            harness.Application.Windows.Contains(owned),
            "and the application has not removed it yet, which is the state under test");

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":2,"cmd":"window.list"}""")))
        {
            JsonElement windows = document.RootElement.GetProperty("result").GetProperty("windows");

            Assert.AreEqual(1, windows.GetArrayLength(), "a closed window is not listed");
            Assert.AreEqual("w1", windows[0].GetProperty("id").GetString());
            Assert.IsFalse(
                windows[0].GetProperty("ownsWindows").GetBoolean(),
                "and it is not counted as anyone's child either");
        }

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":3,"cmd":"window.get","window":"w2"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.UnknownWindow, ErrorCode(document));
        }

        Assert.IsFalse(main.IsClosed);
    }

    [TestMethod]
    public void AClosedWindowsIdStopsResolvingAndIsNeverHandedOutAgain()
    {
        using var harness = ProtocolHarness.Create();
        Window first = Open("First");
        Window second = Open("Second");

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"window.list"}""")))
        {
            Assert.AreEqual(2, document.RootElement.GetProperty("result").GetProperty("windows").GetArrayLength());
        }

        Assert.AreEqual("w2", harness.Windows.IdOf(second));

        second.Close();

        // The id a client holds has to fail, not resolve to whatever window is next in the list.
        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":2,"cmd":"window.get","window":"w2"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.UnknownWindow, ErrorCode(document));
        }

        using (JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":3,"cmd":"window.action","window":"w2","action":"minimize"}""")))
        {
            Assert.AreEqual(AutomationErrorCodes.UnknownWindow, ErrorCode(document));
        }

        // A window that opens afterwards gets a new id rather than the retired one.
        Open("Third");

        using (JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":4,"cmd":"window.list"}""")))
        {
            JsonElement windows = document.RootElement.GetProperty("result").GetProperty("windows");
            Assert.AreEqual(2, windows.GetArrayLength());

            string[] ids = [.. windows.EnumerateArray().Select(window => window.GetProperty("id").GetString()!)];
            CollectionAssert.Contains(ids, "w1");
            CollectionAssert.Contains(ids, "w3");
            CollectionAssert.DoesNotContain(ids, "w2", "a retired id is never reused");
        }

        Assert.IsFalse(first.IsClosed);
    }

    [TestMethod]
    public void TheWindowCommandsAreAdvertisedFromTheTable()
    {
        using var harness = ProtocolHarness.Create();

        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":1,"cmd":"hello"}"""));

        string[] capabilities = [..
            document.RootElement.GetProperty("result").GetProperty("capabilities")
                .EnumerateArray()
                .Select(element => element.GetString()!)];

        CollectionAssert.AreEqual(harness.Registry.Names.ToArray(), capabilities);

        foreach (string name in new[] { "window.list", "window.get", "window.subwindows", "window.menu", "window.action" })
        {
            CollectionAssert.Contains(capabilities, name);
        }
    }

    /// <summary>Creates and registers a window the way an application does.</summary>
    private static Window Open(
        string title,
        SKSize? clientSize = null,
        Window? owner = null)
    {
        var window = new Window(title, content: null)
        {
            ClientSize = clientSize ?? new SKSize(320f, 240f),
        };

        if (owner is null)
        {
            window.Show();
        }
        else
        {
            window.Show(owner);
        }

        return window;
    }

    /// <summary>Lists the windows and returns the first one's id, which is how a client learns them.</summary>
    private static string IdOfFirstWindow(ProtocolHarness harness)
    {
        using JsonDocument document = ProtocolHarness.Json(harness.Send("""{"id":100,"cmd":"window.list"}"""));

        return document.RootElement.GetProperty("result").GetProperty("windows")[0].GetProperty("id").GetString()!;
    }

    private static void AssertState(ProtocolHarness harness, string action, string expected)
    {
        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":9,"cmd":"window.action","window":"w1","action":"{{action}}"}"""));

        Assert.AreEqual(
            expected,
            document.RootElement.GetProperty("result").GetProperty("state").GetString(),
            $"{action} reports the state it left the window in");
    }

    private static string ErrorCode(JsonDocument document) =>
        document.RootElement.GetProperty("error").GetProperty("code").GetString()!;
}
