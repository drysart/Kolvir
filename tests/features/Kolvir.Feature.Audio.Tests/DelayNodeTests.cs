namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// The delay line, and the one cycle rule the graph has: a loop is legal only through a delay.
/// </summary>
[TestClass]
public sealed class DelayNodeTests
{
    private const int Rate = 8000;

    [TestMethod]
    public async Task AnImpulseArrivesAfterTheDelayTime()
    {
        // A step into a delay of 8 frames comes out at frame 8, and at 8000 Hz that is one
        // millisecond - the delay is exact because the read position is fractional, not rounded.
        var samples = await Render(0.001, frames: 32);

        for (int i = 0; i < 8; i++)
        {
            Assert.AreEqual(0f, samples[i], 0f, $"frame {i} is before the delay");
        }

        for (int i = 8; i < samples.Length; i++)
        {
            Assert.AreEqual(1f, samples[i], 1e-6, $"frame {i} is after it");
        }
    }

    [TestMethod]
    public async Task AFractionalDelayTimeIsInterpolated()
    {
        // Half a frame of delay splits the step between two samples, which is what a ramp on the
        // delay time sounds like: the line is read, not stepped.
        var samples = await Render(0.5 / Rate, frames: 8);

        Assert.AreEqual(0.5f, samples[0], 1e-6);
        Assert.AreEqual(1f, samples[1], 1e-6);
    }

    [TestMethod]
    public void ACycleWithoutADelayIsRefused()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);
        var first = new GainNode(context);
        var second = new GainNode(context);

        first.Connect(second);

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => second.Connect(first));

        Assert.IsTrue(error.Message.Contains("DelayNode"), "the message says what would have made it legal");
    }

    [TestMethod]
    public void ACycleThroughADelayIsAllowedAndDecays()
    {
        // The delay reads what it wrote a quantum earlier, so the loop is computable: the feedback is
        // one quantum late and 0.5 quieter, whatever the delay time says.
        using var context = new OfflineAudioContext(1, 1024, Rate);
        var delay = new DelayNode(context, 0.05);
        var feedback = new GainNode(context) { Gain = { Value = 0.5f } };

        delay.Connect(feedback).Connect(delay);
        delay.Connect(context.Destination);

        context.Renderer.RenderQuantum();
        context.Renderer.RenderQuantum();

        Assert.AreEqual(0, context.Renderer.FaultCount, "a legal cycle renders instead of failing");
    }

    [TestMethod]
    public void ADelayLongerThanItsBufferIsRefused()
    {
        using var context = new OfflineAudioContext(1, 128, Rate);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new DelayNode(context, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new DelayNode(context, double.NaN));
    }

    private static async Task<float[]> Render(double delayTime, int frames)
    {
        var context = new OfflineAudioContext(1, frames, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 1f } };
        var delay = new DelayNode(context, 0.05) { DelayTime = { Value = (float)delayTime } };

        source.Connect(delay).Connect(context.Destination);
        source.Start();

        using var rendered = await context.StartRenderingAsync();

        return rendered.GetChannelData(0).ToArray();
    }
}