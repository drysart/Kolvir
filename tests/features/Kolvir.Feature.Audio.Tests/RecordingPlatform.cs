namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A platform half that records what it was asked to do: the device list it was given, and every sink
/// that was opened on it.
/// </summary>
/// <remarks>
/// What <see cref="AudioEngine"/> does above the seam is the whole of `common/`, so the interesting
/// assertions are about the calls it makes - which device, what rate, what the sink then received -
/// rather than about sound. This fake is the seam's other side, and the platform halves are written
/// to the same contract.
/// </remarks>
internal sealed class RecordingPlatform : IPlatformAudio
{
    /// <summary>The devices this platform claims to have.</summary>
    public List<PlatformDevice> Devices { get; } = [];

    /// <summary>Every sink opened on this platform, in the order it was opened.</summary>
    public List<RecordingSink> Sinks { get; } = [];

    /// <summary>What this platform says a device would rather be given.</summary>
    public int PreferredRate { get; set; } = 48_000;

    /// <summary>What this platform says a device mixes to, or null to exercise the fallback path.</summary>
    public ChannelLayout? Layout { get; set; }

    /// <inheritdoc/>
    public string Path => "test audio";

    /// <inheritdoc/>
    public string EmptyReason { get; set; } = "no output device";

    /// <inheritdoc/>
    public IReadOnlyList<PlatformDevice> Enumerate() => Devices;

    /// <inheritdoc/>
    public int PreferredSampleRate(PlatformDevice device) => PreferredRate;

    /// <inheritdoc/>
    public ChannelLayout? Channels(PlatformDevice device) => Layout;

    /// <inheritdoc/>
    public IPlatformSink OpenSink(PlatformDevice device, int sampleRate, int channels, ChannelLayout? layout)
    {
        var sink = new RecordingSink { Rate = sampleRate, Channels = channels, Layout = layout };
        Sinks.Add(sink);
        return sink;
    }
}