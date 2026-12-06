namespace Kolvir.Feature.Audio;

/// <summary>
/// The application's audio engine: the devices it can play on, the diagnostic for what it bound to,
/// the loader for clips, and the contexts a graph renders through.
/// </summary>
/// <remarks>
/// <para>
/// Reached through the application - <c>app.Services.GetRequiredService&lt;IAudioEngine&gt;()</c> -
/// after the feature's <c>AddAudio()</c>. One per application, because a device and the stream it
/// carries belong to a process rather than to a window.
/// </para>
/// <para>
/// <b><see cref="Devices"/> is never empty and <see cref="DefaultDevice"/> is never null.</b> Both are
/// kept by the null device described in <see cref="AudioDeviceInfo"/>, so an application that plays a
/// sound on a machine with no sound card has no special case to write and none to forget.
/// </para>
/// <para>
/// There is deliberately no second opt-in for the graph: the engine is already the process's owner of
/// devices, and <see cref="GetContext"/> hands out the context that owns the render thread and the
/// stream for one of them.
/// </para>
/// </remarks>
public interface IAudioEngine
{
    /// <summary>
    /// Every output the application can be heard on, with the null device last.
    /// </summary>
    /// <remarks>
    /// A snapshot taken when the engine was created, or when <see cref="Refresh"/> last ran: devices
    /// are not watched for changes in this version, because all three platforms report hotplug
    /// through a different mechanism and none of them can be tested on a build machine.
    /// </remarks>
    IReadOnlyList<AudioDeviceInfo> Devices { get; }

    /// <summary>
    /// The device a sound goes to when no device is named: the platform's default output, or the null
    /// device when there is no real one.
    /// </summary>
    AudioDeviceInfo DefaultDevice { get; }

    /// <summary>
    /// What the feature bound to, as one line: "<c>XAudio2: Speakers (Realtek)</c>",
    /// "<c>CoreAudio: USB Audio Device</c>", or the reason it is silent.
    /// </summary>
    /// <remarks>
    /// The audio counterpart of the graphics path a GPU tier reports, and for the same reason: when a
    /// machine makes no noise, the first question is what the feature thinks it is talking to.
    /// </remarks>
    string Path { get; }

    /// <summary>
    /// Re-reads the device list, in case the user plugged something in or changed the system default.
    /// </summary>
    /// <remarks>
    /// Voices already playing keep the device they started on, because a voice does not migrate: the
    /// device it was started on is part of what it is.
    /// </remarks>
    void Refresh();

    /// <summary>
    /// The graph context for one device, created suspended and on first use: cheap, and harmless on a
    /// machine with no sound.
    /// </summary>
    /// <param name="device">The device to render for, or null for <see cref="DefaultDevice"/>.</param>
    /// <returns>
    /// The context for that device, which this engine keeps and disposes. Never null, so an
    /// application has no special case for a machine with no audio.
    /// </returns>
    /// <remarks>
    /// One context per device, because a context has one sample rate and one clock and its stream
    /// carries one rate. A context nothing has resumed yet has no thread and no stream open.
    /// </remarks>
    AudioContext GetContext(AudioDeviceInfo? device = null);

    /// <summary>
    /// Whether a context already exists for a device, which is what tells an application that its own
    /// context would be a second stream on one output.
    /// </summary>
    /// <param name="device">The device to ask about, or null for <see cref="DefaultDevice"/>.</param>
    /// <returns>True when <see cref="GetContext"/> would return a context that already exists.</returns>
    bool HasContext(AudioDeviceInfo? device = null);

    /// <summary>
    /// Decodes a stream into a clip the application can play as often as it likes.
    /// </summary>
    /// <param name="stream">
    /// The stream to read from its beginning, which is not disposed and whose seekability is its own
    /// business: a stream that cannot seek is read once, forwards, and decodes identically.
    /// </param>
    /// <param name="options">
    /// What the caller knows that the bytes do not say - a headerless capture's rate, channel count and
    /// sample encoding - or null to recognise the format from the start of the stream.
    /// </param>
    /// <returns>The decoded clip.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="AudioFormatException">
    /// No registered provider recognised the stream or the declared format; the provider that claimed
    /// it could not decode it; or the decoded audio was too large for a clip.
    /// </exception>
    /// <remarks>
    /// <para>
    /// <b>Decoding is validation.</b> Loading throws on a stream it cannot read, on every machine,
    /// whether or not there is anything to play it through: a machine with no audio must not be a
    /// machine where bad files go unnoticed.
    /// </para>
    /// <para>
    /// <b>What can be read is the provider list</b>, which <c>AddAudio()</c> composed: this package's
    /// WAV and raw PCM providers, plus whatever a format package registered. There is no built-in
    /// decoder behind the list, so a format nobody registered is an error that says so.
    /// </para>
    /// </remarks>
    AudioClip Load(Stream stream, IAudioFormatOptions? options = null);

    /// <summary>Decodes a whole file into a clip the application can play as often as it likes.</summary>
    /// <param name="path">The file to read, which is opened and closed by this call.</param>
    /// <param name="options">What the caller declared, or null to recognise the format from the bytes.</param>
    /// <returns>The decoded clip.</returns>
    /// <exception cref="AudioFormatException">The file could not be read as audio.</exception>
    /// <remarks>
    /// The file's own failures are its own: a missing file is not a format problem, so
    /// <see cref="IOException"/> and <see cref="UnauthorizedAccessException"/> are left as they are.
    /// </remarks>
    AudioClip LoadFromPath(string path, IAudioFormatOptions? options = null);

    /// <summary>Decodes encoded audio the caller already holds in memory into a clip.</summary>
    /// <param name="bytes">The encoded file.</param>
    /// <param name="options">What the caller declared, or null to recognise the format from the bytes.</param>
    /// <returns>The decoded clip.</returns>
    /// <exception cref="AudioFormatException">The bytes could not be read as audio.</exception>
    AudioClip LoadFromBytes(ReadOnlySpan<byte> bytes, IAudioFormatOptions? options = null);

    /// <summary>
    /// Opens a stream as a clip that decodes as it plays, which is how a sound longer than
    /// <see cref="AudioClipFactory.DefaultBufferLimit"/> - or one of no known length - is played.
    /// </summary>
    /// <param name="stream">
    /// The stream to read from its beginning. <b>This call takes ownership of it</b>: the clip disposes
    /// it, unless <c>AudioLoadOptions.LeaveOpen</c> says otherwise.
    /// </param>
    /// <param name="options">What the caller declared, or null to recognise the format from the bytes.</param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte is read.</param>
    /// <returns>
    /// The clip, whose <see cref="AudioClip.IsStreamed"/> says whether it is decoded on demand or was
    /// decoded whole because its format cannot stream.
    /// </returns>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">No registered provider could read the stream.</exception>
    /// <remarks>
    /// A format that cannot stream is decoded whole by this call rather than refused, so an application
    /// that opens a WAV gets a clip whose <see cref="AudioClip.IsStreamed"/> is false and whose
    /// <see cref="AudioClip.CanSeek"/> is true. The bound on a decoded clip still applies.
    /// </remarks>
    ValueTask<AudioClip> OpenAsync(
        Stream stream,
        IAudioFormatOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Opens a file as a clip that decodes as it plays.</summary>
    /// <param name="path">The file to read, which the clip keeps open until it is disposed.</param>
    /// <param name="options">What the caller declared, or null to recognise the format from the bytes.</param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte is read.</param>
    /// <returns>The clip, which owns the file.</returns>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The file could not be read as audio.</exception>
    ValueTask<AudioClip> OpenFromPathAsync(
        string path,
        IAudioFormatOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The engine's own surface, which the package keeps internal: an application sees
/// <see cref="IAudioEngine"/>, and only a clip and a voice see the rest.
/// </summary>
internal sealed class AudioEngine : IAudioEngine, IDisposable
{
    private readonly IPlatformAudio? _platform;
    private readonly bool _manual;
    private readonly AudioClipFactory _factory;
    private readonly List<AudioDeviceInfo> _devices = [];
    private readonly Dictionary<string, AudioContext> _contexts = [];

    private AudioDeviceInfo _nullDevice;
    private AudioDeviceInfo? _platformDefault;

    /// <summary>
    /// Creates an engine over <paramref name="platform"/>, or over nothing when the feature was opted
    /// into on a platform whose half is missing, in which case every device is the null device.
    /// </summary>
    /// <param name="platform">The platform half, or null for a machine with no audio at all.</param>
    /// <param name="providers">
    /// The formats this engine's factory knows, or null for the two this package ships. The container
    /// passes what was registered, so a format package's provider arrives here without this class
    /// naming it; the default exists for a test that builds an engine without one.
    /// </param>
    /// <param name="manual">
    /// True to drive every context by hand rather than on its own thread, which is how a test renders
    /// a voice deterministically. Nothing else changes: same graph, same sink, same blocks.
    /// </param>
    internal AudioEngine(
        IPlatformAudio? platform,
        IEnumerable<IAudioFormatProvider>? providers = null,
        bool manual = false)
    {
        _platform = platform;
        _manual = manual;
        _factory = new AudioClipFactory(this, providers ?? AudioClipFactory.BuiltInProviders);
        _nullDevice = AudioDeviceInfo.Null(string.Empty);
        Refresh();
    }

    /// <inheritdoc/>
    public IReadOnlyList<AudioDeviceInfo> Devices => _devices;

    /// <inheritdoc/>
    public AudioDeviceInfo DefaultDevice => _platformDefault ?? _nullDevice;

    /// <inheritdoc/>
    public string Path => _platform?.Path ?? "audio (no platform)";

    /// <summary>The silent device, which every engine has exactly one of.</summary>
    internal AudioDeviceInfo NullDevice => _nullDevice;

    /// <inheritdoc/>
    public void Refresh()
    {
        var platformDevices = _platform?.Enumerate() ?? [];
        var reason = _platform?.EmptyReason ?? "no audio platform";

        _devices.Clear();
        _platformDefault = null;

        foreach (var device in platformDevices)
        {
            var info = new AudioDeviceInfo(device.Id, device.Name, device.IsDefault, isNull: false, reason: null);
            _devices.Add(info);

            if (device.IsDefault)
            {
                _platformDefault = info;
            }
        }

        // The null device is last so a device picker built straight from this list shows the real
        // outputs first and the silence last, which is also the order they are worth reading in.
        _nullDevice = AudioDeviceInfo.Null(_devices.Count == 0 ? reason : "not selected");
        _devices.Add(_nullDevice);
    }

    /// <inheritdoc/>
    public AudioClip Load(Stream stream, IAudioFormatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        return _factory.Load(stream, options);
    }

    /// <inheritdoc/>
    public AudioClip LoadFromPath(string path, IAudioFormatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);

        return _factory.LoadFromPath(path, options);
    }

    /// <inheritdoc/>
    public AudioClip LoadFromBytes(ReadOnlySpan<byte> bytes, IAudioFormatOptions? options = null) =>
        _factory.LoadFromBytes(bytes, options);

    /// <inheritdoc/>
    public ValueTask<AudioClip> OpenAsync(
        Stream stream,
        IAudioFormatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        return _factory.OpenAsync(stream, options, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask<AudioClip> OpenFromPathAsync(
        string path,
        IAudioFormatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        return _factory.OpenFromPathAsync(path, options, cancellationToken);
    }

    /// <summary>The factory this engine loads clips through, which holds the registered formats.</summary>
    internal AudioClipFactory Factory => _factory;

    /// <inheritdoc/>
    public bool HasContext(AudioDeviceInfo? device = null)
    {
        var target = Resolve(device);

        lock (_contexts)
        {
            return _contexts.ContainsKey(Key(target));
        }
    }

    /// <inheritdoc/>
    public AudioContext GetContext(AudioDeviceInfo? device = null)
    {
        var target = Resolve(device);
        var key = Key(target);

        lock (_contexts)
        {
            if (_contexts.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var context = CreateContext(target);
            _contexts.Add(key, context);
            return context;
        }
    }

    /// <summary>
    /// Starts <paramref name="clip"/> on <paramref name="device"/>, resolving the default when none is
    /// named and building the two nodes a voice is.
    /// </summary>
    /// <remarks>
    /// The resume is requested and not awaited: a source touches no device, and the render thread is
    /// the one that opens the stream. Nothing is lost by not waiting, because
    /// <see cref="AudioContext.CurrentTime"/> does not advance until frames are rendered - a source
    /// started at the current time begins at frame zero of the first block the device takes.
    /// </remarks>
    internal Voice Start(AudioClip clip, AudioDeviceInfo? device, bool loop, float volume)
    {
        var target = Resolve(device);
        var context = GetContext(target);
        var gain = new GainNode(context);

        gain.Gain.Value = volume;

        if (clip.IsStreamed)
        {
            var streaming = StartStreamed(clip, context, loop);

            streaming.Connect(gain).Connect(context.Destination);
            streaming.Start();

            _ = context.ResumeAsync();

            return new Voice(clip, target, context, streaming, gain, loop, volume);
        }

        var source = new AudioBufferSourceNode(context, clip.Buffer!) { Loop = loop };

        source.Connect(gain).Connect(context.Destination);
        source.Start();

        _ = context.ResumeAsync();

        return new Voice(clip, target, context, source, gain, loop, volume);
    }

    /// <summary>
    /// Takes the clip for a streamed voice and builds the source over its decoder, refusing the
    /// second voice a one-position decoder cannot serve.
    /// </summary>
    /// <remarks>
    /// Looping a stream is refused rather than approximated: the decoder has one pass in it, and a
    /// loop would have to seek to zero at every wrap - which is a seek for a format that may not
    /// support one, and a stream that cannot seek is exactly the case streaming exists for.
    /// </remarks>
    private StreamSourceNode StartStreamed(AudioClip clip, AudioContext context, bool loop)
    {
        if (loop)
        {
            throw new NotSupportedException(
                "A streamed clip cannot loop: it is decoded on demand and a decoder makes one pass. "
                + "Use Start with loop: false, or a decoded clip for a sound that repeats.");
        }

        // A manual engine renders only when a test asks it to, so its streamed voice feeds the same
        // way: no thread exists that the test did not ask for.
        var node = new StreamSourceNode(context, clip.Decoder!, thread: !_manual);

        // Throws when a voice is already streaming this clip, before the node joins the graph.
        clip.BeginStream(node);

        return node;
    }

    /// <summary>Releases every context, and with them every thread and stream this engine opened.</summary>
    public void Dispose()
    {
        AudioContext[] contexts;

        lock (_contexts)
        {
            contexts = [.. _contexts.Values];
            _contexts.Clear();
        }

        foreach (var context in contexts)
        {
            context.Dispose();
        }
    }

    /// <summary>
    /// The device a call is really about: the named one, or the default - and never a device from
    /// another engine's list, because a stale <see cref="AudioDeviceInfo"/> is not one this engine can
    /// play on.
    /// </summary>
    private AudioDeviceInfo Resolve(AudioDeviceInfo? device)
    {
        var target = device ?? DefaultDevice;

        return _devices.Contains(target) ? target : DefaultDevice;
    }

    private static string Key(AudioDeviceInfo device) => device.IsNull ? string.Empty : device.Id;

    private AudioContext CreateContext(AudioDeviceInfo device)
    {
        if (device.IsNull || _platform is null)
        {
            return new AudioContext(
                new AudioContextOptions { SampleRate = 44_100, ChannelCount = 2 },
                context => new RealtimeDriver(
                    context,
                    _manual,
                    () => new NullSink(context.SampleRate, context.ChannelCount, paced: !_manual)));
        }

        var platformDevice = new PlatformDevice(device.Id, device.Name, device == _platformDefault);
        int sampleRate = _platform.PreferredSampleRate(platformDevice);

        // Asked here, where the device list was read, and captured by the sink factory: the factory runs
        // on the render thread, which has no COM apartment or sound-server connection of its own, and
        // this is the one question the render thread must not have to ask.
        var layout = _platform.Channels(platformDevice);

        return new AudioContext(
            new AudioContextOptions { SampleRate = sampleRate, ChannelCount = 2 },
            context => new RealtimeDriver(
                context,
                _manual,
                sinkFactory: () => _platform.OpenSink(platformDevice, context.SampleRate, context.ChannelCount, layout)));
    }
}