namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// Channels and level: the routing pair, the panner's two laws, and the one node whose sound is ours
/// rather than the specification's.
/// </summary>
[TestClass]
public sealed class ChannelAndLevelTests
{
    private const int Rate = 8000;

    [TestMethod]
    public async Task ASplitterAndAMergerCarryTwoChannelsThroughUnchanged()
    {
        // The routing pair, round trip: two constants merged into stereo, split apart, merged again.
        // If either node lost its channel order the two would swap or sum.
        var context = new OfflineAudioContext(2, 16, Rate);

        var left = new ConstantSourceNode(context) { Offset = { Value = 0.25f } };
        var right = new ConstantSourceNode(context) { Offset = { Value = 0.75f } };
        left.Start();
        right.Start();

        var merge = new ChannelMergerNode(context, 2);
        var split = new ChannelSplitterNode(context, 2);
        var mergeAgain = new ChannelMergerNode(context, 2);

        left.Connect(merge, input: 0);
        right.Connect(merge, input: 1);
        merge.Connect(split);
        split.Connect(mergeAgain, output: 0, input: 0);
        split.Connect(mergeAgain, output: 1, input: 1);
        mergeAgain.Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        Assert.AreEqual(0.25f, rendered.GetChannelData(0)[0], 1e-5, "the left channel is the left channel");
        Assert.AreEqual(0.75f, rendered.GetChannelData(1)[0], 1e-5, "and the right is the right");
    }

    [TestMethod]
    public async Task AMergerKeepsSilenceForAnInputNobodyConnected()
    {
        var context = new OfflineAudioContext(2, 16, Rate);
        var left = new ConstantSourceNode(context) { Offset = { Value = 0.5f } };
        left.Start();

        var merge = new ChannelMergerNode(context, 2);
        left.Connect(merge, input: 0);
        merge.Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        Assert.AreEqual(0.5f, rendered.GetChannelData(0)[0], 1e-5);
        Assert.AreEqual(0f, rendered.GetChannelData(1)[0], 0f, "an unconnected input is silence, not a narrower output");
    }

    [TestMethod]
    public async Task AMonoSignalIsSplitAcrossThePairWithEqualPower()
    {
        var centred = await PanMono(0f);
        var hardLeft = await PanMono(-1f);
        var hardRight = await PanMono(1f);

        Assert.AreEqual(Math.Sqrt(0.5), centred.Left, 1e-5, "the centre is -3 dB in each channel, not unity in both");
        Assert.AreEqual(centred.Left, centred.Right, 1e-5);

        Assert.AreEqual(1f, hardLeft.Left, 1e-5, "hard left is the whole signal on the left");
        Assert.AreEqual(0f, hardLeft.Right, 1e-5);

        Assert.AreEqual(0f, hardRight.Left, 1e-5, "and hard right the whole signal on the right");
        Assert.AreEqual(1f, hardRight.Right, 1e-5);
    }

    [TestMethod]
    public async Task AStereoSignalFoldsIntoOneChannelAtTheExtremes()
    {
        // The other law: with two channels in, hard left is L + R on the left and nothing on the
        // right. It is a different law from the mono one, and only the edges show it.
        var hardLeft = await PanStereo(-1f);
        var hardRight = await PanStereo(1f);

        Assert.AreEqual(1f, hardLeft.Left, 1e-5, "0.5 plus 0.5 folds into the left");
        Assert.AreEqual(0f, hardLeft.Right, 1e-5);

        Assert.AreEqual(0f, hardRight.Left, 1e-5);
        Assert.AreEqual(1f, hardRight.Right, 1e-5);
    }

    [TestMethod]
    public async Task ACompressorTurnsALoudSignalDownAndSaysByHowMuch()
    {
        var (peak, reduction) = await Compress(1f);

        Assert.IsTrue(peak < 0.2, $"a signal 24 dB over the threshold is turned down hard: {peak}");
        Assert.IsTrue(reduction < -15, $"and the reduction is reported: {reduction}");
        Assert.IsTrue(reduction <= 0, "a reduction is never a boost");
    }

    [TestMethod]
    public async Task AQuietSignalPassesThroughTheCompressorUntouched()
    {
        var (peak, reduction) = await Compress(0.01f);

        Assert.AreEqual(0.01f, peak, 1e-4, "below the threshold there is nothing to do");
        Assert.AreEqual(0f, reduction, 0.1f);
    }

    private static async Task<(double Left, double Right)> PanMono(float pan)
    {
        var context = new OfflineAudioContext(2, 16, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = 1f } };
        source.Start();

        var panner = new StereoPannerNode(context) { Pan = { Value = pan } };
        source.Connect(panner).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        return (rendered.GetChannelData(0)[0], rendered.GetChannelData(1)[0]);
    }

    private static async Task<(double Left, double Right)> PanStereo(float pan)
    {
        var context = new OfflineAudioContext(2, 16, Rate);
        var left = new ConstantSourceNode(context) { Offset = { Value = 0.5f } };
        var right = new ConstantSourceNode(context) { Offset = { Value = 0.5f } };
        left.Start();
        right.Start();

        var merge = new ChannelMergerNode(context, 2);
        left.Connect(merge, input: 0);
        right.Connect(merge, input: 1);

        var panner = new StereoPannerNode(context) { Pan = { Value = pan } };
        merge.Connect(panner).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        return (rendered.GetChannelData(0)[0], rendered.GetChannelData(1)[0]);
    }

    private static async Task<(float Peak, float Reduction)> Compress(float level)
    {
        var context = new OfflineAudioContext(1, 512, Rate);
        var source = new ConstantSourceNode(context) { Offset = { Value = level } };
        source.Start();

        var compressor = new DynamicsCompressorNode(context)
        {
            Knee = { Value = 0f },
            Attack = { Value = 0.001f },
            Release = { Value = 0.01f },
        };

        source.Connect(compressor).Connect(context.Destination);

        using var rendered = await context.StartRenderingAsync();

        return (rendered.GetChannelData(0)[^1], compressor.Reduction);
    }
}