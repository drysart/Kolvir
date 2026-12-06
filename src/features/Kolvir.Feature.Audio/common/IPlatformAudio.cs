namespace Kolvir.Feature.Audio;

/// <summary>
/// One output device as the platform half sees it, before the engine decides what is the default and
/// adds the null device.
/// </summary>
/// <param name="Id">The platform's identifier, which is what <see cref="IPlatformAudio.OpenSink"/> takes.</param>
/// <param name="Name">The name the platform reports.</param>
/// <param name="IsDefault">Whether the platform reports this as its default output.</param>
internal sealed record PlatformDevice(string Id, string Name, bool IsDefault);

/// <summary>
/// The platform half of the feature: enumerate the outputs, and open one continuous stream on one of
/// them.
/// </summary>
/// <remarks>
/// <para>
/// Written once and implemented three times, which is the whole reason the layout is `common/` plus
/// three folders. Everything above it - the devices list, the null device, the graph, the mixing,
/// looping, volume, scheduling and end detection - is ordinary code in `common/` and knows nothing
/// about a platform.
/// </para>
/// <para>
/// <b>A sink is much smaller than the per-voice stream it replaces.</b> It does not loop, pause,
/// change volume, report a position or detect an end: it opens at a sample rate and a channel count,
/// takes interleaved float blocks, and says whether there is room for the next one. Those six
/// behaviours used to exist three times, once per platform and once per voice.
/// </para>
/// <para>
/// <b>Nothing here throws for the absence of audio.</b> A platform that cannot play reports it through
/// <see cref="EmptyReason"/> and an empty list, or through <see cref="IPlatformSink.Failure"/>, and
/// the engine turns that into the null device. An exception out of this interface is a bug, not a
/// machine without speakers.
/// </para>
/// </remarks>
internal interface IPlatformAudio
{
    /// <summary>
    /// The one-line diagnostic for <see cref="IAudioEngine.Path"/>: what this half bound to.
    /// </summary>
    /// <remarks>
    /// "<c>XAudio2</c>", "<c>CoreAudio</c>", "<c>PulseAudio</c>", or the reason there is nothing, in
    /// the same shape as <c>GraphicsPath</c>.
    /// </remarks>
    string Path { get; }

    /// <summary>
    /// Why <see cref="Enumerate"/> returned nothing, or null when it returned something.
    /// </summary>
    /// <remarks>
    /// The string the null device carries as <see cref="AudioDeviceInfo.Reason"/>. It has to be
    /// specific - the missing library, the stopped server and the unplugged device are three
    /// different situations and an application can only report what it is told.
    /// </remarks>
    string EmptyReason { get; }

    /// <summary>
    /// The output devices the platform has right now, in the platform's own order.
    /// </summary>
    IReadOnlyList<PlatformDevice> Enumerate();

    /// <summary>
    /// The rate a device would rather be given, so a context can be constructed at a rate it will
    /// take without opening anything.
    /// </summary>
    /// <param name="device">The device a context would be built for.</param>
    /// <remarks>
    /// PulseAudio has one in its sink description, and CoreAudio has one on the device. XAudio2 2.9
    /// publishes no device details at all, so the Windows half answers a constant and lets XAudio2
    /// resample to whatever the device actually wants - which is what it already does for a clip
    /// whose rate differs from the device's.
    /// </remarks>
    int PreferredSampleRate(PlatformDevice device);

    /// <summary>
    /// What a device mixes to - how many channels, and what they are - or null when the platform will
    /// not say.
    /// </summary>
    /// <param name="device">The device a context would be built for.</param>
    /// <remarks>
    /// <para>
    /// <b>It is asked where the device list was read, not where the sink is opened.</b> The answer is
    /// needed to open the sink, and the sink is opened on the render thread - which is not a thread
    /// that has asked the operating system for anything else. A platform whose query needs COM, or a
    /// connection to a sound server, would have to establish one per render thread to answer from
    /// there; asking on the enumerating thread and handing the answer down keeps the render thread
    /// free of both.
    /// </para>
    /// <para>
    /// Null is a normal answer and not a failure: a sink opened from it states the stereo pair, which
    /// is what every version before this one assumed.
    /// </para>
    /// </remarks>
    ChannelLayout? Channels(PlatformDevice device);

    /// <summary>
    /// Opens a continuous output stream at a rate and a channel count. The stream carries silence
    /// until it is handed blocks, and is not started until <see cref="IPlatformSink.Start"/>.
    /// </summary>
    /// <param name="device">The device to open on.</param>
    /// <param name="sampleRate">The rate the blocks will be at, in Hz.</param>
    /// <param name="channels">How many interleaved channels each frame has.</param>
    /// <param name="layout">What the device mixes to, or null when it did not say.</param>
    IPlatformSink OpenSink(PlatformDevice device, int sampleRate, int channels, ChannelLayout? layout);
}