using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// The forced-frame path: a <c>sync</c> against a window the platform will never paint.
/// </summary>
/// <remarks>
/// <para>
/// These cases are the reason <see cref="ForcedRenderer"/> exists. A minimised, hidden or otherwise
/// unpaintable window gets no paint from the platform, and Win32's frame clock stops with it, so a
/// wait would spend its whole timeout to report that a write which succeeded had not finished.
/// </para>
/// <para>
/// <b>Why the harness's windows cannot paint.</b> A window is only <see cref="Window.IsShown"/> once
/// the application's loop has run, and the headless backend's loop drains its queue and returns. A
/// window created here is registered - <see cref="Window.Show"/> does that without a loop - so the
/// renderer sees it, and it has a client size, but nothing is ever going to paint it. That is
/// exactly the state a minimised window is in, which is what makes the harness the right place to
/// test it.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class ForcedFrameTests
{
    [TestMethod]
    public void SyncAnswersAWindowThatCannotPaintInsteadOfTimingOut()
    {
        using var harness = ProtocolHarness.Create();
        Window window = Shown(harness, new SKSize(320f, 200f));

        // A timeout short enough that waiting for a frame would answer `sync_timeout`: the answer
        // below can only be the forced one.
        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"sync","timeoutMs":50}"""));

        JsonElement result = document.RootElement.GetProperty("result");

        Assert.IsTrue(result.GetProperty("painted").GetBoolean(), "the frame was painted by the feature");
        Assert.IsTrue(result.GetProperty("forced").GetBoolean(), "and the client is told it was forced");
        Assert.IsTrue(result.GetProperty("frame").GetInt64() >= 1, "the frame count advanced");
        Assert.IsFalse(window.IsShown, "the window really could not paint, so this was the forced path");
    }

    [TestMethod]
    public void SyncCountsOneFramePerForcedRender()
    {
        using var harness = ProtocolHarness.Create();
        Shown(harness, new SKSize(160f, 120f));

        long first = ForcedFrame(harness, 1);
        long second = ForcedFrame(harness, 2);

        Assert.IsTrue(second > first, $"the second forced frame ({second}) is past the first ({first})");
    }

    [TestMethod]
    public void SyncWithForceRendersWithoutAskingWhetherAWindowCouldPaint()
    {
        using var harness = ProtocolHarness.Create();
        Shown(harness, new SKSize(160f, 120f));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"sync","force":true,"timeoutMs":50}"""));

        Assert.IsTrue(
            document.RootElement.GetProperty("result").GetProperty("forced").GetBoolean(),
            "force renders whatever the window is doing");
    }

    [TestMethod]
    public void SyncRefusesAForcedFrameForAWindowThatNeverHadASize()
    {
        using var harness = ProtocolHarness.Create();

        // Registered, and never given a size: there is nothing to render at, and a zero-pixel image
        // would look like a defect in the application rather than in the request.
        Shown(harness, SKSize.Empty);

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"sync","force":true,"timeoutMs":50}"""));

        Assert.AreEqual(
            AutomationErrorCodes.NoRenderSize,
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public void AForcedFrameUsesTheLastNonEmptySizeTheWindowHad()
    {
        using var harness = ProtocolHarness.Create();
        Window window = Shown(harness, new SKSize(320f, 200f));

        // What a minimised Win32 window does: it reports no client size at all, so the size to paint
        // at has to be remembered rather than read.
        window.ClientSize = SKSize.Empty;

        List<ForcedFrame> frames = harness.Renderer.RenderAll();

        Assert.AreEqual(1, frames.Count, "the window is still renderable at the size it last had");

        using (ForcedFrame frame = frames[0])
        {
            Assert.AreEqual(new SKSize(320f, 200f), frame.Size, "the remembered size is the one used");
            Assert.AreEqual(320, frame.Bitmap.Width, "the bitmap is as wide as the remembered size");
            Assert.AreEqual(200, frame.Bitmap.Height, "the bitmap is as tall as the remembered size");
        }

        Assert.AreEqual(SKSize.Empty, window.Host.ClientSize, "the host is put back the size it was");
    }

    [TestMethod]
    public void AWindowThatNeverHadASizeIsNotRendered()
    {
        using var harness = ProtocolHarness.Create();
        Shown(harness, SKSize.Empty);

        Assert.AreEqual(0, harness.Renderer.RenderAll().Count, "nothing is rendered at zero pixels");
        Assert.IsFalse(harness.Renderer.AnyWindowCanPaint(), "and there is nothing the platform would paint");
    }

    [TestMethod]
    public void AForcedFrameShowsWhatChangedSinceTheLastOne()
    {
        using var harness = ProtocolHarness.Create();

        var label = new Label("before");
        Window window = Shown(harness, new SKSize(200f, 50f), label);

        SKColor[] before = Pixels(harness, window);
        label.Text = "after a change nobody painted";
        SKColor[] after = Pixels(harness, window);

        Assert.IsTrue(HasMoreThanOneColour(before), "the window really painted something to compare");
        CollectionAssert.AreNotEqual(
            before,
            after,
            "a forced frame paints the tree as it is now, so a change made between two of them shows");
    }

    [TestMethod]
    public void SyncRefusesAForceThatIsNotABoolean()
    {
        using var harness = ProtocolHarness.Create();
        Shown(harness, new SKSize(160f, 120f));

        using JsonDocument document = ProtocolHarness.Json(
            harness.Send("""{"id":1,"cmd":"sync","force":"yes","timeoutMs":50}"""));

        Assert.AreEqual(
            AutomationErrorCodes.InvalidRequest,
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>Registers a window the way the server does, and returns it.</summary>
    private static Window Shown(ProtocolHarness harness, SKSize size, Control? content = null)
    {
        var window = new Window("Forced Frame", content ?? new Panel()) { ClientSize = size };

        // Show without a loop: the window is registered, and nothing shows it. That is the
        // unpaintable state these tests are about.
        window.Show();
        _ = harness.Observe(window);

        return window;
    }

    private static long ForcedFrame(ProtocolHarness harness, int id)
    {
        using JsonDocument document = ProtocolHarness.Json(
            harness.Send($$"""{"id":{{id}},"cmd":"sync","force":true,"timeoutMs":5000}"""));

        JsonElement result = document.RootElement.GetProperty("result");

        Assert.IsTrue(result.GetProperty("forced").GetBoolean(), $"request {id} was answered by a forced frame");

        return result.GetProperty("frame").GetInt64();
    }

    private static SKColor[] Pixels(ProtocolHarness harness, Window window)
    {
        SKColor[] pixels;

        List<ForcedFrame> frames = harness.Renderer.RenderAll();

        Assert.AreEqual(1, frames.Count, "the window has a size, so it renders");

        using (ForcedFrame frame = frames[0])
        {
            pixels = frame.Bitmap.Pixels;
        }

        return pixels;
    }

    private static bool HasMoreThanOneColour(SKColor[] pixels)
    {
        SKColor first = pixels[0];

        foreach (SKColor pixel in pixels)
        {
            if (pixel != first)
            {
                return true;
            }
        }

        return false;
    }
}
