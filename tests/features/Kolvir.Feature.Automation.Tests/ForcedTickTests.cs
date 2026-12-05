using System.Globalization;
using System.Text.Json;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// A forced settle does two things, in this order: it runs the application's frame handlers once, so
/// an animation whose clock is paused advances, and it then renders the tree, so the pixels show where
/// the animation got to.
/// </summary>
/// <remarks>
/// <para>
/// These cases need an application that is genuinely running - a loop on a thread that owns the UI,
/// a listener on a socket and a window that will never be painted - because the tick is dispatched
/// through the same marshal the render goes through, and the manager refuses a tick from any other
/// thread. <see cref="RunningHarness"/> is that application.
/// </para>
/// <para>
/// The clock is a <see cref="ManualClock"/> rather than <see cref="TimeProvider.System"/>, which is
/// what makes "the animation advanced by 1500 ms" an assertion instead of a race: a test that slept
/// would be asserting what the machine did, not what the feature did.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Feature")]
[TestCategory("Automation")]
public sealed class ForcedTickTests
{
    [TestMethod]
    public void AForcedSettleTicksTheAnimationBeforeItRenders()
    {
        var clock = new ManualClock();
        DateTimeOffset started = clock.GetUtcNow();
        var label = new Label("phase 0");
        int phase = -1;

        using RunningHarness harness = RunningHarness.Start(() => new Window("Forced tick", label));

        RecordingFrameRequestManager manager = harness.Backend.FrameRequests!;
        manager.OnTick = () =>
        {
            phase = (int)(clock.GetUtcNow() - started).TotalMilliseconds;
            label.Text = "phase " + phase.ToString(CultureInfo.InvariantCulture);
        };

        using RawAutomationClient client = harness.Connect();

        long first = ForcedSettle(client, 1);

        Assert.AreEqual(1, manager.Ticks, "one forced tick per forced settle");
        Assert.AreEqual(0, phase, "a settle with no time passed advances the animation by nothing");
        Assert.AreEqual("phase 0", Text(harness, label), "and the tick ran, so the label was painted again");

        clock.Advance(TimeSpan.FromMilliseconds(1500));

        long second = ForcedSettle(client, 2);

        Assert.AreEqual(2, manager.Ticks, "the second settle ticked once more, and only once");
        Assert.AreEqual(
            1500,
            phase,
            "the tick advances by the real time that passed - one jump, not one frame interval");
        Assert.AreEqual("phase 1500", Text(harness, label), "the animation is where the clock says it is");
        Assert.AreEqual(0, manager.TicksOffTheUiThread, "every tick arrived on the thread that owns the UI");
        Assert.IsTrue(second > first, $"the second frame ({second}) is past the first ({first})");
    }

    [TestMethod]
    public void AForcedSettleStillRendersWhenTheApplicationHasNoFrameManager()
    {
        using RunningHarness harness = RunningHarness.Start(
            () => new Window("No frame manager", new Label("static")),
            withFrameRequests: false);

        using RawAutomationClient client = harness.Connect();

        using JsonDocument document = ProtocolHarness.Json(
            client.Send("""{"id":1,"cmd":"sync","timeoutMs":5000}"""));

        JsonElement result = document.RootElement.GetProperty("result");

        Assert.IsTrue(result.GetProperty("forced").GetBoolean(), "the render is what the settle is for");
        Assert.IsTrue(result.GetProperty("frame").GetInt64() >= 1, "and it produced a frame");

        object? manager = null;
        harness.Backend.Invoke(
            () => manager = harness.MainWindow.Services.GetService(typeof(IFrameRequestManager)),
            synchronous: true);

        Assert.IsNull(manager, "the window really had no frame manager, so there was nothing to tick");
    }

    [TestMethod]
    public void AWindowThatIsVisibleAgainIsLeftToPaint()
    {
        using RunningHarness harness = RunningHarness.Start(() => new Window("Restored", new Label("shown")));

        harness.Backend.Invoke(() => harness.MainWindow.State = WindowState.Normal, synchronous: true);

        using RawAutomationClient client = harness.Connect();

        // Nothing is painting this window - the loop has no display to paint into - so a visible
        // window that does not paint is the genuine timeout, which is the one answer the forced path
        // must not swallow.
        using JsonDocument document = ProtocolHarness.Json(
            client.Send("""{"id":1,"cmd":"sync","timeoutMs":100}"""));

        Assert.AreEqual(
            AutomationErrorCodes.SyncTimeout,
            document.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(0, harness.Backend.FrameRequests!.Ticks, "nothing was forced, so nothing was ticked");
    }

    /// <summary>Sends a forced settle and returns the frame it settled at, requiring the forced answer.</summary>
    private static long ForcedSettle(RawAutomationClient client, int id)
    {
        using JsonDocument document = ProtocolHarness.Json(
            client.Send($$"""{"id":{{id}},"cmd":"sync","timeoutMs":5000}"""));

        JsonElement result = document.RootElement.GetProperty("result");

        Assert.IsTrue(result.GetProperty("forced").GetBoolean(), $"request {id} was answered by a forced frame");

        return result.GetProperty("frame").GetInt64();
    }

    /// <summary>Reads the label's text on the UI thread, so the read is not racing the tick.</summary>
    private static string Text(RunningHarness harness, Label label)
    {
        string text = string.Empty;

        harness.Backend.Invoke(() => text = label.Text, synchronous: true);

        return text;
    }
}
