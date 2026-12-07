using SkiaSharp;
using Kolvir;
using Kolvir.Backend.Headless;
using Kolvir.Undo;

namespace Kolvir.Tests;

/// <summary>
/// The debug paint: what <c>KOLVIR_DEBUG_PAINT</c> seeds at construction, what
/// <see cref="Application.DebugPaint"/> changes while the process runs, and what the red a host
/// holds is made of.
/// </summary>
/// <remarks>
/// <para>
/// The mode does not paint a red frame for one paint and a content frame for the next. Every
/// invalidation is recorded with the moment its red is due to go, the red is overpainted on the
/// finished frame, and the entry's expiry repaints that area as content. A whole-window
/// invalidation is simply a whole-surface entry, so nothing is exempt.
/// </para>
/// <para>
/// Every paint test keeps one surface alive between frames, the way a retained backend does, and
/// samples it afterwards. A fresh bitmap per frame would make "the red was replaced" true by
/// construction, because the second frame would start blank; painting into the same pixels is what
/// makes the assertion about the host covering the red rather than about the test allocating.
/// </para>
/// <para>
/// The hold is measured on <see cref="UndoClock"/>, which each test points at a
/// <see cref="TestClock"/>: "after the hold" is then a number the test advances to, and the expiry
/// timer is the manual <see cref="ITimerBackend"/> the test fires itself. Nothing waits.
/// </para>
/// <para>
/// The suite is serial (see <see cref="HeadlessTestBase"/>), which is what makes the process-wide
/// <see cref="Application.Current"/> and the environment variable safe to drive from one test.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Pixels")]
public sealed class DebugPaintTests : HeadlessTestBase
{
    private const string Variable = "KOLVIR_DEBUG_PAINT";
    private const float Width = 60f;
    private const float Height = 40f;
    private static readonly SKRect Damage = new(10f, 10f, 30f, 30f);
    private static readonly SKRect Elsewhere = new(40f, 4f, 56f, 20f);

    private readonly TestClock _clock = new();
    private string? _original;

    /// <summary>A context, for the figures a test states rather than asserts.</summary>
    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void InstallClock()
    {
        UndoClock.Current = _clock;
        _original = Environment.GetEnvironmentVariable(Variable);
    }

    [TestCleanup]
    public void RestoreEnvironment() => Environment.SetEnvironmentVariable(Variable, _original);

    /// <summary>The variable's value at construction decides the property, and nothing later does.</summary>
    /// <remarks>
    /// The empty-string row is the same as unset on Windows, where assigning an empty value deletes
    /// the variable; the assertion is identical either way. A negative number is numeric and not
    /// positive, so it seeds null - an application that wants 80 ms asks for it explicitly.
    /// </remarks>
    [TestMethod]
    [DataRow(null, -1)]
    [DataRow("", -1)]
    [DataRow("0", -1)]
    [DataRow("false", -1)]
    [DataRow("-5", -1)]
    [DataRow("00", -1)]
    [DataRow("1", 80)]
    [DataRow("true", 80)]
    [DataRow("not a number", 80)]
    [DataRow("250", 250)]
    public void TheEnvironmentVariableSeedsTheDebugPaintSetting(string? value, int expectedMilliseconds)
    {
        Environment.SetEnvironmentVariable(Variable, value);

        using var app = NewApplication();

        if (expectedMilliseconds < 0)
        {
            Assert.IsNull(app.DebugPaint, $"'{value}' should switch the debug paint off");
        }
        else
        {
            Assert.AreEqual(
                TimeSpan.FromMilliseconds(expectedMilliseconds),
                app.DebugPaint,
                $"'{value}' should seed a {expectedMilliseconds} ms hold");
        }
    }

    /// <summary>Null is off; a non-null value has to be a real hold.</summary>
    [TestMethod]
    public void TheSetterRefusesANonPositiveHold()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        using var app = NewApplication();

        Assert.IsNull(app.DebugPaint, "the debug paint starts off with no variable");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => app.DebugPaint = TimeSpan.Zero,
            "zero is not a legal way to say off; null is");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => app.DebugPaint = TimeSpan.FromMilliseconds(-1),
            "a negative hold is refused too");

        Assert.IsNull(app.DebugPaint, "a refused assignment leaves the setting alone");

        app.DebugPaint = TimeSpan.FromMilliseconds(25);

        Assert.AreEqual(TimeSpan.FromMilliseconds(25), app.DebugPaint, "a positive hold is accepted");

        app.DebugPaint = null;

        Assert.IsNull(app.DebugPaint, "and null turns it off");
    }

    /// <summary>The setting is consulted per invalidation, so a running application can change it.</summary>
    /// <remarks>
    /// The setter is written from another thread, which is the one application member that supports
    /// it; the invalidation itself is UI-thread work.
    /// </remarks>
    [TestMethod]
    public void ARuntimeChangeTakesEffectOnTheNextInvalidation()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (_, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        // The first frame is whole, and there is no setting, so it is never tinted.
        Paint(host, surface);

        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 20, 20), "startup paints content, not red");

        var setter = new Thread(() => scene.Application.DebugPaint = TimeSpan.FromSeconds(5));
        setter.Start();
        setter.Join();

        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "the next invalidation is held red");
        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 2, 2),
            "and the pixels outside the invalidated area are left alone");

        scene.Application.DebugPaint = null;
        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 20, 20),
            "clearing the setting stops the next invalidation from being held red");
        Assert.AreEqual(0, CountColor(surface, Damage, SKColors.Red), "and none of the red is left");
    }

    /// <summary>
    /// A whole-surface invalidation is a whole-surface entry, so the case that used to be invisible
    /// is now the loudest one.
    /// </summary>
    [TestMethod]
    public void AWholeSurfaceInvalidationFlashesTheWholeSurface()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (_, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate();
        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 1, 1), "the top-left corner is red");
        Assert.AreEqual(SKColors.Red, PixelAt(surface, 30, 20), "the middle is red");
        Assert.AreEqual(SKColors.Red, PixelAt(surface, 58, 38), "the bottom-right corner is red");
        Assert.AreEqual(
            new SKRectI(0, 0, (int)Width, (int)Height),
            host.LastFrameArea,
            "and the whole surface is reported as presented");
    }

    /// <summary>An area invalidation holds exactly that area red.</summary>
    [TestMethod]
    public void APartialInvalidationFlashesExactlyItsRegion()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (_, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "the invalidated area is red");
        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 2, 2), "the page beside it is not");
        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 50, 35), "nor the far corner");
    }

    /// <summary>
    /// A focus move between two radio buttons damages exactly the two rectangles, not the window.
    /// </summary>
    /// <remarks>
    /// This is the reported case, and the proof that removing <see cref="UiHost.SetFocus"/>'s
    /// blanket <c>Invalidate()</c> did what it claims: a move used to be a whole-window repaint, and
    /// a whole-window repaint used to show no red at all. Now it is two control rects, and both
    /// flash.
    /// </remarks>
    [TestMethod]
    public void AFocusMoveBetweenRadioButtonsFlashesOnlyTheTwoControls()
    {
        Environment.SetEnvironmentVariable(Variable, null);

        var first = new RadioButton("First")
        {
            Bounds = new SKRect(8f, 6f, 48f, 24f),
        };
        var second = new RadioButton("Second")
        {
            Bounds = new SKRect(8f, 30f, 48f, 48f),
        };
        var page = new Panel();
        page.Controls.Add(first);
        page.Controls.Add(second);

        var (backend, scene) = NewTimerScene(page, 160f, 60f);
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface(160f, 60f);

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        SKRectI firstRect = RectOf(first);
        SKRectI secondRect = RectOf(second);

        // Into the first: only the control that gained the focus is damaged.
        host.SetFocus(first);

        Assert.AreEqual(firstRect, host.PendingUpdateBounds, "gaining focus damages only that control");
        Paint(host, surface);

        Assert.AreEqual(firstRect, host.LastFrameArea, "and only that rectangle is presented");
        Assert.AreEqual(
            SKColors.Red,
            PixelAt(surface, CentreX(firstRect), CentreY(firstRect)),
            "the control that gained the ring is red");
        Assert.AreNotEqual(
            SKColors.Red,
            PixelAt(surface, CentreX(secondRect), CentreY(secondRect)),
            "the control beside it is content");

        // Let that hold run out so the move below starts from content.
        _clock.Advance(5_000);
        backend.Timer.Fire();
        backend.Drain();
        Paint(host, surface);

        SKRectI union = SKRectI.Union(firstRect, secondRect);

        // A move: the loser raises LostFocus and the winner GotFocus, so the two rects are damaged
        // and nothing else is.
        host.SetFocus(second);

        Assert.AreEqual(union, host.PendingUpdateBounds, "a move damages exactly the two controls");
        Assert.AreNotEqual(
            new SKRectI(0, 0, 160, 60),
            host.PendingUpdateBounds,
            "and not the whole surface");

        Paint(host, surface);

        Assert.AreEqual(union, host.LastFrameArea, "the presented area is the union of the two rects");
        Assert.AreEqual(SKColors.Red, PixelAt(surface, CentreX(firstRect), CentreY(firstRect)), "the control that lost the ring");
        Assert.AreEqual(SKColors.Red, PixelAt(surface, CentreX(secondRect), CentreY(secondRect)), "and the one that gained it");
    }

    /// <summary>
    /// A control that draws a focus ring damages its own rectangle, into and out of focus, and the
    /// control beside it is untouched.
    /// </summary>
    /// <remarks>
    /// The ring is drawn inside the control's rectangle (<c>Painter.DrawFocusRing</c> deflates the
    /// rect), and the control invalidates that rectangle from RaiseGotFocus/RaiseLostFocus. This is
    /// the case the removed blanket repaint was covering.
    /// </remarks>
    [TestMethod]
    public void AFocusRingDamagesItsOwnRectAndNotItsNeighbour()
    {
        Environment.SetEnvironmentVariable(Variable, null);

        var focused = new Button("Save") { Bounds = new SKRect(6f, 8f, 66f, 32f) };
        var neighbour = new Button("Cancel") { Bounds = new SKRect(80f, 8f, 140f, 32f) };
        var page = new Panel();
        page.Controls.Add(focused);
        page.Controls.Add(neighbour);

        var (backend, scene) = NewTimerScene(page, 160f, 60f);
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface(160f, 60f);

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        SKRectI focusedRect = RectOf(focused);
        SKRectI neighbourRect = RectOf(neighbour);

        // Into the control: the ring's rectangle is a subset of the control's, so the damage is the
        // control's rectangle and the neighbour's rect is not in it.
        host.SetFocus(focused);

        Assert.AreEqual(focusedRect, host.PendingUpdateBounds, "the ring's control damages only itself");
        Paint(host, surface);

        Assert.AreEqual(
            SKColors.Red,
            PixelAt(surface, focusedRect.Left + 4, CentreY(focusedRect)),
            "the ring's edge is inside the damage, and red");
        Assert.AreNotEqual(
            SKColors.Red,
            PixelAt(surface, CentreX(neighbourRect), CentreY(neighbourRect)),
            "the neighbour keeps its content");

        // Out of it again: losing the focus repaints the same rectangle.
        _clock.Advance(5_000);
        backend.Timer.Fire();
        backend.Drain();
        Paint(host, surface);

        // The control still has the focus, so the content that comes back is the ring itself; the
        // claim is that it is no longer flat red.
        Assert.AreNotEqual(
            SKColors.Red,
            PixelAt(surface, focusedRect.Left + 4, CentreY(focusedRect)),
            "the first hold expires back to the ring's own colour");

        host.SetFocus(null);

        Assert.AreEqual(focusedRect, host.PendingUpdateBounds, "losing the focus damages the same rectangle");
        Paint(host, surface);

        Assert.AreEqual(
            SKColors.Red,
            PixelAt(surface, focusedRect.Left + 4, CentreY(focusedRect)),
            "and the ring's area flashes again");
        Assert.AreNotEqual(
            SKColors.Red,
            PixelAt(surface, CentreX(neighbourRect), CentreY(neighbourRect)),
            "while the neighbour is still content");
    }

    /// <summary>
    /// Assigning a loaded picture is an invalidation of the image's own rectangle, and that is what
    /// flashes - the second reported case.
    /// </summary>
    [TestMethod]
    public void ALoadingImageFlashesItsOwnRect()
    {
        Environment.SetEnvironmentVariable(Variable, null);

        var image = new Image { Dock = DockStyle.Left, AutoSize = false, Width = 40f };
        var page = new Panel();
        page.Controls.Add(image);

        var (_, scene) = NewTimerScene(page, 140f, 60f);
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface(140f, 60f);

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        using var loaded = StillPicture();
        image.Source = loaded;

        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 30), "the arriving image's rectangle is red");
        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 90, 30), "the rest of the row is not");
    }

    /// <summary>
    /// Red lasts the whole hold, not one paint: a later frame redraws it over the live entry, and
    /// the expiry tick is what repaints the content.
    /// </summary>
    [TestMethod]
    public void SuccessiveInvalidationsStayRedForTheFullSpan()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (backend, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromMilliseconds(100);

        host.Invalidate(Damage);
        Paint(host, surface);
        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "the red starts on the surface");

        _clock.Advance(50);
        Paint(host, surface);
        Assert.AreEqual(1, host.DebugFlashCount, "half the hold later the entry is still live");
        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "and the later frame redraws the red");

        _clock.Advance(60);
        backend.Timer.Fire();
        backend.Drain();

        Assert.AreEqual(0, host.DebugFlashCount, "the hold has run out");
        Paint(host, surface);
        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 20, 20), "and the content is back");
    }

    /// <summary>
    /// Each expired entry asks for exactly the repaint that replaces its red, and that repaint is
    /// not itself recorded.
    /// </summary>
    [TestMethod]
    public void ExpiryInvalidatesOncePerPoppedEntryAndDoesNotReAddIt()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (backend, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        host.Invalidate(Elsewhere);
        Paint(host, surface);
        Assert.AreEqual(2, host.DebugFlashCount, "both invalidations are held");

        int invalidations = 0;
        using var subscription = host.AddInvalidatedHandler(_ => Interlocked.Increment(ref invalidations));

        _clock.Advance(5_000);
        backend.Timer.Fire();
        backend.Drain();

        Assert.AreEqual(2, invalidations, "one non-flashing invalidate per popped entry");
        Assert.AreEqual(0, host.DebugFlashCount, "and the list is empty: the special ones did not add");
        Assert.IsFalse(backend.Timer.IsRunning, "with nothing left the timer stops");

        Paint(host, surface);

        Assert.AreEqual(0, CountColor(surface, Damage, SKColors.Red), "the first area is content again");
        Assert.AreEqual(0, CountColor(surface, Elsewhere, SKColors.Red), "and so is the second");

        backend.Timer.Fire();
        backend.Drain();
        Assert.AreEqual(2, invalidations, "a tick with nothing due raises nothing at all");
    }

    /// <summary>
    /// Switching the setting off replaces the red already on screen, including when the setter is
    /// called from a thread that is not the UI thread.
    /// </summary>
    [TestMethod]
    public void TurningTheSettingOffMidFlashClearsTheRed()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (backend, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        // The application tells the windows it knows about, and it knows the ones that have been
        // shown. This scene is deliberately unshown, so register it the way a real launch does;
        // nothing is displayed, but the window is one the setting change can reach.
        scene.Window.Show();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        host.Invalidate();
        Paint(host, surface);
        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "the red is on the surface");

        var clearer = new Thread(() => scene.Application.DebugPaint = null);
        clearer.Start();
        clearer.Join();

        // Off the UI thread the setter posts the drain; a headless run drains that queue on demand.
        backend.Drain();

        Assert.AreEqual(0, host.DebugFlashCount, "turning it off drains the list there and then");

        Paint(host, surface);

        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 20, 20), "the content is back");
        Assert.AreEqual(0, CountColor(surface, Damage, SKColors.Red), "with no red left in the damage");
        Assert.AreEqual(
            0,
            CountColor(surface, new SKRect(0f, 0f, Width, Height), SKColors.Red),
            "nor anywhere else");
    }

    /// <summary>
    /// The expiry repaint is special only for its own call: a normal invalidation raised while it
    /// runs is recorded like any other.
    /// </summary>
    [TestMethod]
    public void ANormalInvalidationDuringTheExpiryInvalidateIsStillRecorded()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (backend, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        Paint(host, surface);

        bool injected = false;
        using var subscription = host.AddInvalidatedHandler(_ =>
        {
            if (!injected)
            {
                injected = true;
                host.Invalidate(Elsewhere);
            }
        });

        _clock.Advance(5_000);
        backend.Timer.Fire();
        backend.Drain();

        Assert.IsTrue(injected, "the expiry raised its repaint on the UI thread");
        Assert.AreEqual(
            1,
            host.DebugFlashCount,
            "a normal invalidation raised from inside the special one is recorded");

        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 45, 10), "the new damage is held red");
        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 20, 20), "the expired area is content");
    }

    /// <summary>
    /// The area <see cref="UiHost.Paint"/> reports must cover red that lies outside the damage this
    /// frame repainted, or a retained-surface backend never presents it.
    /// </summary>
    [TestMethod]
    public void ThePresentedAreaIncludesEveryFlashingRegion()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (_, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        Paint(host, surface);
        Assert.AreEqual(
            new SKRectI(10, 10, 30, 30),
            host.LastFrameArea,
            "the first frame covers just the damage");

        // The second frame repaints Elsewhere, but the red over Damage is still live and still has
        // to reach the screen.
        host.Invalidate(Elsewhere);
        Paint(host, surface);

        SKRectI area = host.LastFrameArea;

        Assert.IsTrue(
            area.Left <= 10 && area.Top <= 10 && area.Right >= 30 && area.Bottom >= 30,
            $"the presented area must include the area still held red; it was {area}");
        Assert.IsTrue(
            area.Left <= 40 && area.Top <= 4 && area.Right >= 56 && area.Bottom >= 20,
            $"and the damage this frame painted; it was {area}");
        Assert.AreEqual(
            SKColors.Red,
            PixelAt(surface, 20, 20),
            "with the red outside this paint's damage left on the surface");
    }

    /// <summary>
    /// Every invalidation is its own entry. Nothing coalesces them, because the guarantee is that
    /// each one flashes for its own hold; this states the worst case the list can be driven to.
    /// </summary>
    /// <remarks>
    /// The figure worth knowing is the steady state of an animating control: a 500 ms hold at 60 Hz
    /// is about 30 live entries. This test drives a thousand times that in one call, with the clock
    /// frozen so none of them can expire, and asserts every one is kept.
    /// </remarks>
    [TestMethod]
    public void EveryInvalidationIsRecordedWithoutCoalescing()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (_, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        const int Burst = 10_000;

        for (int i = 0; i < Burst; i++)
        {
            host.Invalidate(Damage);
        }

        TestContext.WriteLine(
            $"{Burst} invalidations in one hold -> {host.DebugFlashCount} entries live; " +
            "a 500 ms hold at 60 Hz is 30");

        Assert.AreEqual(Burst, host.DebugFlashCount, "no invalidation is dropped or merged");

        Paint(host, surface);
        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "and the red is one entry's worth of pixels");
    }

    /// <summary>A host painted on its own has no application, and so no debug setting to read.</summary>
    [TestMethod]
    public void AStandaloneHostPaintsNoRed()
    {
        Environment.SetEnvironmentVariable(Variable, "1");

        Assert.IsNull(Application.Current, "this test needs no application in the process");

        var host = new UiHost();
        host.SetClientSize(Width, Height);
        host.PartialUpdates = true;
        using var surface = NewSurface();

        Paint(host, surface);
        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 20, 20),
            "a host with no application paints content even when the variable is set");
        Assert.AreEqual(0, CountColor(surface, Damage, SKColors.Red), "and never paints red");
    }

    /// <summary>
    /// An invalidation that arrives after the window closed is ignored: the host has no surface to
    /// flash and nothing left to wait for, and a diagnostic must not throw.
    /// </summary>
    [TestMethod]
    public void AnInvalidationAfterTheWindowClosesIsIgnored()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (backend, scene) = NewTimerScene();
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        Paint(host, surface);
        Assert.AreEqual(1, host.DebugFlashCount, "the damage is held red");

        scene.Window.Close();

        Assert.AreEqual(0, host.DebugFlashCount, "closing drains the list");
        Assert.IsFalse(backend.Timer.IsRunning, "and releases the wait");

        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(0, host.DebugFlashCount, "a closed host records nothing");
        Assert.IsFalse(backend.Timer.IsRunning, "and schedules nothing");
    }

    /// <summary>
    /// The same after the application itself is gone: the host outlives it, and an invalidation on
    /// the way out must be a no-op rather than a disposed timer.
    /// </summary>
    [TestMethod]
    public void AnInvalidationAfterTheApplicationIsDisposedIsIgnored()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var (backend, scene) = NewTimerScene();
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        host.Invalidate(Damage);
        Paint(host, surface);
        Assert.AreEqual(1, host.DebugFlashCount, "the damage is held red");

        scene.Dispose();

        Assert.AreEqual(0, host.DebugFlashCount, "teardown drops it");
        Assert.IsFalse(backend.Timer.IsRunning, "and releases the wait");

        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(0, host.DebugFlashCount, "with no application there is no setting to record against");
        Assert.IsFalse(backend.Timer.IsRunning, "and nothing is scheduled");
    }

    /// <summary>
    /// A control invalidating from a closing or disposing handler is a normal shape: the close that
    /// the first one asked for is drained, and the second is recorded nowhere.
    /// </summary>
    [TestMethod]
    public void AnInvalidationFromAHandlerRunningDuringTeardownIsIgnored()
    {
        Environment.SetEnvironmentVariable(Variable, null);

        var page = new Panel();
        var (backend, scene) = NewTimerScene(page);
        using var _ = scene;
        var host = scene.Host;
        using var surface = NewSurface();

        Paint(host, surface);
        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);

        int closing = 0;
        int disposing = 0;

        using var closingToken = scene.Window.AddClosingHandler((_, _) =>
        {
            closing++;
            host.Invalidate(Damage);
        });

        using var disposingToken = page.AddDisposingHandler(_ =>
        {
            disposing++;
            host.Invalidate(Damage);
        });

        scene.Window.Close();

        Assert.AreEqual(1, closing, "the closing handler ran while the host was still live");
        Assert.AreEqual(1, disposing, "and the disposing handler ran during the teardown");
        Assert.AreEqual(0, host.DebugFlashCount, "closing drains everything the handlers asked for");
        Assert.IsFalse(backend.Timer.IsRunning, "and nothing is left scheduled");
    }

    /// <summary>A scene over a backend whose one timer the test fires by hand.</summary>
    private (TestApplicationBackend Backend, HeadlessScene Scene) NewTimerScene(
        Control? root = null,
        float width = Width,
        float height = Height)
    {
        var backend = new TestApplicationBackend();
        var scene = HeadlessScene.Create(backend, root, width, height);
        scene.Host.PartialUpdates = true;
        return (backend, scene);
    }

    /// <summary>A control's rectangle in host coordinates, rounded out the way damage is.</summary>
    private static SKRectI RectOf(Control control)
    {
        SKPoint origin = control.GetPositionInHost();

        return new SKRectI(
            (int)MathF.Floor(origin.X),
            (int)MathF.Floor(origin.Y),
            (int)MathF.Ceiling(origin.X + control.Width),
            (int)MathF.Ceiling(origin.Y + control.Height));
    }

    private static int CentreX(SKRectI rect) => (rect.Left + rect.Right) / 2;

    private static int CentreY(SKRectI rect) => (rect.Top + rect.Bottom) / 2;

    /// <summary>A still picture, for the case that assigns <see cref="Image.Source"/> on arrival.</summary>
    private static ImageData StillPicture()
    {
        var recorder = new SKPictureRecorder();
        SKCanvas picture = recorder.BeginRecording(new SKRect(0f, 0f, 16f, 16f));

        using (var paint = new SKPaint { Color = SKColors.Teal })
        {
            picture.DrawRect(new SKRect(0f, 0f, 16f, 16f), paint);
        }

        SKPicture recorded = recorder.EndRecording();
        recorder.Dispose();

        // The data owns the picture, so the disposing of the returned ImageData in the test frees
        // both.
        return ImageData.FromPicture(recorded, disposePictureWithData: true);
    }

    /// <summary>The headless application every test in this class starts from.</summary>
    private static Application NewApplication() =>
        new(new HeadlessApplicationBackend(), new ApplicationOptions { ApplicationName = "debug-paint-tests" });

    /// <summary>A retained raster surface, the pixels of which outlive one paint.</summary>
    private static SKSurface NewSurface(float width = Width, float height = Height) => SKSurface.Create(
        new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul));

    private static void Paint(UiHost host, SKSurface surface)
    {
        host.Paint(surface.Canvas);
        surface.Canvas.Flush();
    }

    private static SKColor PixelAt(SKSurface surface, int x, int y)
    {
        using var pixels = surface.PeekPixels();
        return pixels.GetPixelColor(x, y);
    }

    private static int CountColor(SKSurface surface, SKRect area, SKColor color)
    {
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);

        int count = 0;
        for (int y = (int)area.Top; y < (int)area.Bottom; y++)
        {
            for (int x = (int)area.Left; x < (int)area.Right; x++)
            {
                if (bitmap.GetPixel(x, y) == color)
                {
                    count++;
                }
            }
        }

        return count;
    }
}
