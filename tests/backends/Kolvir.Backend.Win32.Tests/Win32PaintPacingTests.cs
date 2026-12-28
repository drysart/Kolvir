namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The pacing rule that lets a pending frame paint while a stream of input messages keeps Windows
/// from handing the loop <c>WM_PAINT</c>: it has to fire at the display's rate, never faster, and
/// fall back to a usable rate when Windows reports none.
/// </summary>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32PaintPacingTests
{
    private const long Frequency = 10_000_000;

    private static long Ticks(double milliseconds) => (long)Math.Round(milliseconds * Frequency / 1000.0);

    [TestMethod]
    public void DefaultRateIsSixtyFramesASecond()
    {
        var pacing = new Win32PaintPacing(now: 0, Frequency);

        Assert.AreEqual(Ticks(1000.0 / 60.0), pacing.IntervalTicks, "no reported rate falls back to 60 Hz");
    }

    [TestMethod]
    public void TheReportedDisplayRateSetsTheInterval()
    {
        var pacing = new Win32PaintPacing(now: 0, Frequency);

        pacing.SetRefreshRate(32f, now: 0, Frequency);
        Assert.AreEqual(Ticks(1000.0 / 32.0), pacing.IntervalTicks, "the 32 Hz display's frame is one interval");

        pacing.SetRefreshRate(144f, now: 0, Frequency);
        Assert.AreEqual(Ticks(1000.0 / 144.0), pacing.IntervalTicks, "a 144 Hz display gets its own shorter interval");
    }

    [TestMethod]
    public void NoFrameIsDueUntilTheIntervalHasPassed()
    {
        var pacing = new Win32PaintPacing(now: 0, Frequency);

        Assert.IsFalse(pacing.IsDue(0), "nothing is due at the instant the interval starts");
        Assert.IsFalse(pacing.IsDue(Ticks(1000.0 / 60.0) - 1), "a tick before the interval is still early");
        Assert.IsTrue(pacing.IsDue(Ticks(1000.0 / 60.0)), "the interval itself makes the frame due");
        Assert.IsTrue(pacing.IsDue(Ticks(1000.0 / 60.0) * 4), "overdue is still due");
    }

    [TestMethod]
    public void PaintingRestartsTheInterval()
    {
        var pacing = new Win32PaintPacing(now: 0, Frequency);
        long interval = pacing.IntervalTicks;

        long paintedAt = interval * 2;
        pacing.MarkPainted(paintedAt);

        Assert.IsFalse(pacing.IsDue(paintedAt + interval - 1), "the next frame is measured from the paint, not the start");
        Assert.IsTrue(pacing.IsDue(paintedAt + interval), "the next interval makes it due again");
    }

    [TestMethod]
    public void ANewRateIsMeasuredFromNow()
    {
        const long changedAt = 500_000;
        var pacing = new Win32PaintPacing(now: 0, Frequency);

        pacing.SetRefreshRate(144f, changedAt, Frequency);

        Assert.IsFalse(pacing.IsDue(changedAt), "the shorter interval does not make a frame due at once");
        Assert.IsFalse(pacing.IsDue(changedAt + Ticks(1000.0 / 144.0) - 1), "it still waits a full frame");
        Assert.IsTrue(pacing.IsDue(changedAt + Ticks(1000.0 / 144.0)), "and becomes due on the new interval");
    }

    [TestMethod]
    public void RatesWindowsCannotUseFallBackToSixty()
    {
        foreach (float? rate in new float?[] { null, 0f, 1f, -60f, float.NaN })
        {
            var pacing = new Win32PaintPacing(now: 0, Frequency);
            pacing.SetRefreshRate(rate, now: 0, Frequency);

            Assert.AreEqual(Ticks(1000.0 / 60.0), pacing.IntervalTicks, $"rate {rate} falls back to 60 Hz");
        }
    }

    [TestMethod]
    public void ImplausibleRatesAreClamped()
    {
        var slow = new Win32PaintPacing(now: 0, Frequency);
        slow.SetRefreshRate(2f, now: 0, Frequency);
        Assert.AreEqual(Ticks(100), slow.IntervalTicks, "a very slow report still paints at least every 100 ms");

        var fast = new Win32PaintPacing(now: 0, Frequency);
        fast.SetRefreshRate(100_000f, now: 0, Frequency);
        Assert.AreEqual(Ticks(1), fast.IntervalTicks, "an absurdly fast report cannot make the loop spin");
    }
}
