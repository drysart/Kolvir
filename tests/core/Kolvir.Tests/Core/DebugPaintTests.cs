using SkiaSharp;
using Kolvir;
using Kolvir.Backend.Headless;

namespace Kolvir.Tests;

/// <summary>
/// The debug paint: what <c>KOLVIR_DEBUG_PAINT</c> seeds at construction and what
/// <see cref="Application.DebugPaint"/> changes while the process runs.
/// </summary>
/// <remarks>
/// <para>
/// Every paint test keeps one surface alive between frames, the way a retained backend does, and
/// samples it afterwards. A fresh bitmap per frame would make "the red frame was replaced" true by
/// construction, because the second frame would start blank; painting into the same pixels is what
/// makes the assertion about the host covering the red rather than about the test allocating.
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

    private string? _original;

    [TestInitialize]
    public void CaptureEnvironment() => _original = Environment.GetEnvironmentVariable(Variable);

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

    /// <summary>The setting is consulted per paint, so a running application can change it.</summary>
    [TestMethod]
    public void ARuntimeChangeTakesEffectOnTheNextPartialRepaint()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        using var scene = HeadlessScene.Create(null, Width, Height);
        var host = scene.Host;
        host.PartialUpdates = true;
        using var surface = NewSurface();

        // The first frame is whole because nothing is dirty, so it is never tinted.
        Paint(host, surface);

        Assert.AreEqual(host.EffectiveClearColor, PixelAt(surface, 20, 20), "startup paints content, not red");

        // Set from another thread: the property is the one application member that is not
        // UI-thread-only, and this is the caller it exists for.
        var setter = new Thread(() => scene.Application.DebugPaint = TimeSpan.FromSeconds(5));
        setter.Start();
        setter.Join();

        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "the next partial repaint paints red");
        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 2, 2),
            "and leaves the pixels outside the invalidated area alone");

        scene.Application.DebugPaint = null;
        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 20, 20),
            "clearing the setting stops the next partial repaint from tinting");
        Assert.AreEqual(0, CountColor(surface, Damage, SKColors.Red), "and none of the red is left");

        scene.Application.DebugPaint = TimeSpan.FromSeconds(5);
        host.Invalidate();
        Paint(host, surface);

        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 20, 20),
            "a whole-surface paint stays exempt from the debug paint");

        scene.Application.DebugPaint = null;
    }

    /// <summary>
    /// Setting the property to null while a red frame is on screen must not cancel the content
    /// frame that was already scheduled to replace it.
    /// </summary>
    /// <remarks>
    /// The red frame schedules a real one-shot timer; the headless backend queues the invalidate it
    /// posts, so the test drains that queue until the request arrives. That is what proves the
    /// content frame still ran with the setting off, rather than passing because painting anything
    /// at all would have repaired the red.
    /// </remarks>
    [TestMethod]
    public void TurningTheSettingOffStillPaintsTheScheduledContentFrame()
    {
        Environment.SetEnvironmentVariable(Variable, null);
        var backend = new TestApplicationBackend();
        using var scene = HeadlessScene.Create(backend, null, Width, Height);
        var host = scene.Host;
        host.PartialUpdates = true;
        using var surface = NewSurface();

        Paint(host, surface);

        int invalidations = 0;
        using var subscription = host.AddInvalidatedHandler(_ => Interlocked.Increment(ref invalidations));

        scene.Application.DebugPaint = TimeSpan.FromMilliseconds(100);
        host.Invalidate(Damage);
        Paint(host, surface);

        Assert.AreEqual(SKColors.Red, PixelAt(surface, 20, 20), "the red frame is on the surface");

        invalidations = 0;
        scene.Application.DebugPaint = null;

        // The red frame's replacement is a real one-shot timer, which posts through BeginInvoke; a
        // headless run drains that queue only when asked. Spin until the request arrives. The
        // timeout is a hang guard rather than a threshold, so a slow runner waits longer instead of
        // failing, which is the property dev-docs/TESTING-RUNBOOK.md asks of a wait.
        bool requested = SpinWait.SpinUntil(
            () =>
            {
                backend.Drain();
                return Volatile.Read(ref invalidations) > 0;
            },
            TimeSpan.FromSeconds(5));

        Assert.IsTrue(
            requested,
            "turning the setting off must not cancel the content frame scheduled by the red one");

        Paint(host, surface);

        Assert.AreEqual(
            host.EffectiveClearColor,
            PixelAt(surface, 20, 20),
            "the scheduled content frame paints over the red");
        Assert.AreEqual(0, CountColor(surface, Damage, SKColors.Red), "no red is left on the surface");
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

    /// <summary>The headless application every test in this class starts from.</summary>
    private static Application NewApplication() =>
        new(new HeadlessApplicationBackend(), new ApplicationOptions { ApplicationName = "debug-paint-tests" });

    /// <summary>A retained raster surface, the pixels of which outlive one paint.</summary>
    private static SKSurface NewSurface() => SKSurface.Create(
        new SKImageInfo((int)Width, (int)Height, SKColorType.Bgra8888, SKAlphaType.Premul));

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
