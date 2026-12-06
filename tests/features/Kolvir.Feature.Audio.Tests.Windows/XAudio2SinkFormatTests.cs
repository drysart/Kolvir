using Vortice.Multimedia;

namespace Kolvir.Feature.Audio.Tests.Windows;

/// <summary>
/// What the XAudio2 sink tells the engine about its channels, which is the part of the device boundary
/// a machine without a sound card can still check.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a mask at all.</b> A <c>WAVEFORMATEX</c> says how many samples a frame holds and nothing about
/// what they are; the mask is what says the second sample is the front right. XAudio2's matrix mixer
/// maps a stream into the device's layout from that statement, so a stream that does not make it has
/// left the mapping to a default.
/// </para>
/// <para>
/// <b>What these tests prove, and what they cannot.</b> They prove the format object the sink hands to
/// <c>CreateSourceVoice</c> is an extensible one whose marshalled bytes carry the mask - the wrapper
/// marshals by runtime type, which is why the bytes are asserted rather than the property. Whether a
/// particular 5.1 driver then sounds correct is a listening test: this machine has no output device, so
/// it cannot be run here and is not claimed.
/// </para>
/// </remarks>
[TestClass]
public sealed class XAudio2SinkFormatTests
{
    /// <summary>A device id no MMDevice enumeration will produce.</summary>
    private static PlatformDevice Unopenable => new("kolvir-no-such-device", "no such device", IsDefault: false);

    [TestMethod]
    public unsafe void TheSourceFormatIsExtensibleAndNamesThePairAsFrontLeftAndRight()
    {
        var format = XAudio2Sink.SourceFormat(sampleRate: 48_000, channels: 2);

        Assert.AreEqual(WaveFormatEncoding.Extensible, format.Encoding, "a plain WAVEFORMATEX cannot carry a mask");
        Assert.AreEqual(2, format.Channels);
        Assert.AreEqual(32, format.BitsPerSample, "the graph's blocks are float32");
        Assert.AreEqual(0x3, format.ChannelMask, "front left and front right");

        // WAVEFORMATEX is eighteen bytes; cbSize at sixteen is what tells XAudio2 the extensible part
        // follows, and dwChannelMask is the second word after it.
        byte* bytes = (byte*)WaveFormat.MarshalToPtr(format);

        Assert.AreEqual(22, *(ushort*)(bytes + 16), "the format is the extensible shape XAudio2 reads the mask from");
        Assert.AreEqual(0x3, *(int*)(bytes + 20), "and the mask is in the bytes it receives");
    }

    [TestMethod]
    public void AMonoBlockIsNamedAsTheCentreChannel()
    {
        var format = XAudio2Sink.SourceFormat(sampleRate: 44_100, channels: 1);

        Assert.AreEqual(1, format.Channels);
        Assert.AreEqual(0x4, format.ChannelMask, "one channel is the centre, not a front pair");
    }

    [TestMethod]
    public void ADefinedLayoutIsWhatTheSinkAsksTheDeviceToMix()
    {
        // The decision the device's mix format feeds: a 5.1 endpoint means a six-channel mastering
        // stream, and the id does not exist, so what is asserted is the request the sink made before
        // the engine refused it.
        var sink = new XAudio2Sink(Unopenable, sampleRate: 48_000, channels: 2, new ChannelLayout(6, 0x3F));

        try
        {
            Assert.AreEqual(2, sink.SourceChannels, "the graph is still stereo");
            Assert.AreEqual(0x3u, sink.SourceMask, "and its pair is still the front pair");
            Assert.IsNotNull(sink.Failure, "a device that does not exist cannot be opened");
        }
        finally
        {
            sink.Dispose();
        }
    }

    [TestMethod]
    public void AnEndpointThatDoesNotExistDescribesNothingRatherThanFailing()
    {
        // The MixFormat query runs over the COM vtables: GetDevice by id, Activate for IAudioClient,
        // GetMixFormat. A missing endpoint answers null, which is the fallback path the sink takes
        // rather than an exception out of an open.
        Assert.IsNull(MmDevice.Format(Unopenable.Id));
    }
}
