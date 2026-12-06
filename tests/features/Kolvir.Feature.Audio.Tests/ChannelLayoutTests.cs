namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// What a device's layout decides for a sink: how wide its own stream is, and what the graph's
/// channels are called on the way into it.
/// </summary>
/// <remarks>
/// The conversion itself is the platform's to perform, so what is asserted here is the pair of
/// decisions that precede it - which is the half a machine with no sound card can still check. On
/// Windows the same two numbers become the mastering voice's channel count and the source voice's
/// mask; the Windows suite asserts that those arrive in the marshalled format.
/// </remarks>
[TestClass]
public sealed class ChannelLayoutTests
{
    [TestMethod]
    public void AStereoDeviceAsksForTwoChannelsAndNamesThemFrontLeftAndRight()
    {
        var layout = ChannelLayout.Stereo;

        Assert.IsTrue(layout.IsDescribed, "a stereo pair is a description, not a fallback");
        Assert.AreEqual(2, layout.MasteringChannels(fallback: 2), "the device's own width");
        Assert.AreEqual(0x3u, ChannelLayout.SourceMask(2), "and the graph's pair is the front pair");
    }

    [TestMethod]
    public void ASurroundDeviceAsksForItsOwnChannelsAndLeavesTheGraphStereo()
    {
        // The case the fix exists for: a 5.1 endpoint mixes to six channels, so its own stream is six
        // wide - and the graph stays two, because that is what the destination interleaves.
        var layout = new ChannelLayout(Channels: 6, Mask: 0x3F);

        Assert.AreEqual(6, layout.MasteringChannels(fallback: 2), "the mastering stream matches the device");
        Assert.AreEqual(0x3Fu, layout.Mask, "and the mask it was described with is kept as it was described");
        Assert.AreEqual(0x3u, ChannelLayout.SourceMask(2), "the graph's pair is still the front pair");
    }

    [TestMethod]
    public void ADeviceThatSaidNothingFallsBackToTheGraphsOwnWidth()
    {
        // A driver that will not describe itself, or an endpoint that is being removed: the sink still
        // opens, at the width it has always used, rather than refusing to play.
        var undescribed = default(ChannelLayout);

        Assert.IsFalse(undescribed.IsDescribed);
        Assert.AreEqual(2, undescribed.MasteringChannels(fallback: 2));
    }

    [TestMethod]
    public void OneChannelIsTheCentreAndAnythingWiderStartsAtTheFrontPair()
    {
        Assert.AreEqual(0x4u, ChannelLayout.SourceMask(1), "a mono block is the centre channel");
        Assert.AreEqual(0x3u, ChannelLayout.SourceMask(2));
        Assert.AreEqual(0x3u, ChannelLayout.SourceMask(6), "a wider graph still starts at left and right");
    }
}
