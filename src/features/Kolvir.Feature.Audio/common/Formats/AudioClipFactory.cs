namespace Kolvir.Feature.Audio;

/// <summary>
/// The list of formats an application can read, and the one call that turns a stream into a clip.
/// </summary>
/// <remarks>
/// <para>
/// <b>Registration is a startup concern, so there is no registration.</b> A factory is composed from
/// an explicit list - by <c>AddAudio()</c> when an application declares its features, or by hand with
/// <c>new AudioClipFactory(engine, providers)</c> - and that list is the factory's for its lifetime.
/// There is no ambient registry to add to, nothing to unregister, and no lock around a list that
/// cannot change: two applications in one process, and two tests in one process, cannot see each
/// other's formats.
/// </para>
/// <para>
/// <b>The list is the answer to "what can this application read", and WAV is in it.</b> There is no
/// built-in decoder behind the list as there is for images: a factory built with no providers reads
/// nothing, and the two providers this package ships are registered by the same <c>AddAudio()</c> that
/// registers everything else. That is what makes the API the same for a WAV and for a format that
/// arrives later as a package - a caller cannot tell them apart except by
/// <see cref="AudioClip.Codec"/>.
/// </para>
/// <para>
/// <b>Every clip streams.</b> There is one call: <see cref="OpenAsync"/> reads a header to learn the
/// format and hands the caller a decoder that reads the rest as it plays. There is no whole-file
/// decode, no decoded-size limit, and no second behaviour to choose between.
/// </para>
/// <para>
/// <b>The rules an open follows, in the order they matter:</b>
/// </para>
/// <list type="bullet">
/// <item>
/// <b>512 bytes are read before any provider is asked</b>, even when the caller declared a format:
/// the factory cannot know whether the winning provider will use them, and they are replayed so
/// nothing is lost. The read stops at the end of the stream, so a provider must tolerate a short
/// header and a stream shorter than 512 bytes still opens if a provider claims what there is.
/// </item>
/// <item>
/// <b>Two providers claim the same bytes.</b> The higher <see cref="IAudioFormatProvider.Priority"/>
/// wins; at equal priority the later registration wins, so an application can replace a provider by
/// registering another at the same priority.
/// </item>
/// <item>
/// <b>A claiming provider fails.</b> The open throws an <see cref="AudioFormatException"/> naming the
/// provider and does not fall through to the next claim: the bytes were already identified, and
/// handing them to a different parser is how a refused file gets read anyway.
/// </item>
/// <item>
/// <b>A provider throws while being asked whether it claims the bytes.</b> It has answered "not
/// mine": the exception is swallowed and the next provider is asked, because identifying a stream must
/// not be able to fail an open.
/// </item>
/// <item>
/// <b>No provider claims the bytes.</b> The open throws an <see cref="AudioFormatException"/> with no
/// provider name - or, when the caller declared a format, the failure says the options named one
/// nobody registered, which is the right diagnosis for a caller who just said what the bytes were.
/// </item>
/// <item>
/// <b>Streams that cannot seek.</b> A provider is promised a stream that replays the claim's bytes and
/// then reads straight through, and whose <see cref="Stream.CanSeek"/> matches the source's. The
/// source is never copied: the case a non-seekable audio stream represents is a live one of
/// effectively infinite length, and buffering it would cost memory and delay the first sample until
/// the stream ended - which may be never.
/// </item>
/// <item>
/// <b>The clip owns what the open hands it.</b> A streamed clip holds the decoder and - unless the
/// caller said otherwise - the stream, and is not disposable through the factory.
/// </item>
/// </list>
/// </remarks>
public sealed class AudioClipFactory
{
    /// <summary>How many bytes of a stream a provider is shown when asked whether it recognises it.</summary>
    /// <remarks>
    /// 512 is enough for <c>RIFF....WAVE</c> and for an <c>ID3</c> tag plus two frames of header, and
    /// it is short enough that a look at a network stream costs one read. A provider whose format
    /// needs more recognises the container here and finishes deciding inside
    /// <see cref="IAudioFormatProvider.OpenAsync"/>.
    /// </remarks>
    public const int HeaderLength = 512;

    /// <summary>The providers this package registers, which is what <c>AddAudio()</c> puts in the list.</summary>
    internal static readonly IAudioFormatProvider[] BuiltInProviders =
        [WavAudioFormatProvider.Shared, RawPcmFormatProvider.Shared];

    private readonly AudioEngine _engine;
    private readonly IAudioFormatProvider[] _providers;

    /// <summary>Creates a factory from a fixed list of providers.</summary>
    /// <param name="engine">The engine the clips it makes play through.</param>
    /// <param name="providers">
    /// The formats this factory knows. The list is copied and sorted once; later changes to the
    /// collection passed in have no effect, and an empty list is a factory that can read nothing.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="engine"/>, <paramref name="providers"/> or one of its entries is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="engine"/> is not the one this package created, or a provider reports no name.
    /// </exception>
    public AudioClipFactory(IAudioEngine engine, IEnumerable<IAudioFormatProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(providers);

        // A clip's Play resolves a device through the engine, and only this package's engine can do
        // that: an engine from somewhere else would be a clip that cannot play.
        _engine = engine as AudioEngine
            ?? throw new ArgumentException(
                "The factory needs the engine AddAudio() registered.",
                nameof(engine));

        var list = providers.ToArray();

        foreach (var provider in list)
        {
            ArgumentNullException.ThrowIfNull(provider);

            if (string.IsNullOrWhiteSpace(provider.Name))
            {
                throw new ArgumentException("An audio format provider must report a name.", nameof(providers));
            }
        }

        // Priority first, then the reverse of the order the list arrived in: the later registration
        // wins a tie. OrderByDescending is a stable sort, so providers that tie on both keys keep
        // their relative order.
        _providers = list
            .Select((provider, index) => (provider, index))
            .OrderByDescending(entry => entry.provider.Priority)
            .ThenByDescending(entry => entry.index)
            .Select(entry => entry.provider)
            .ToArray();
    }

    /// <summary>The providers this factory consults, in the order it consults them.</summary>
    public IReadOnlyList<IAudioFormatProvider> Providers => _providers;

    /// <summary>
    /// Opens a stream as a clip that decodes as it plays, rather than holding all of it.
    /// </summary>
    /// <param name="stream">
    /// The stream to read from its beginning. <b>This call takes ownership of it</b>: the clip disposes
    /// it, unless the options say <c>LeaveOpen</c>. A stream that cannot seek is read forwards and is
    /// spent after one pass.
    /// </param>
    /// <param name="options">
    /// What the caller knows that the bytes do not say, or null to recognise the format from the start
    /// of the stream. It is also where <c>LeaveOpen</c> lives.
    /// </param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte is read.</param>
    /// <returns>The clip, whose decoder is the one the claiming provider opened.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">
    /// No provider recognised the stream or the declared format, or the provider that claimed it could
    /// not open it.
    /// </exception>
    /// <remarks>
    /// <para>
    /// <b>It is genuinely non-blocking only when the stream's own read is.</b> Reading through
    /// <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> is what lets the token abort a
    /// read that never delivers, and a stream that ignores the token and blocks inside
    /// <see cref="Stream.Read(byte[], int, int)"/> blocks this call - which is a property of that
    /// stream, and is stated here rather than promised away.
    /// </para>
    /// <para>
    /// <b>A bad container fails at the open; corruption deeper in the stream fails at playback.</b>
    /// Opening reads and validates the header, so a file that is not the format it claims throws here.
    /// A stream that is corrupt thousands of frames in cannot be known before those frames are read,
    /// so it surfaces as <see cref="PlaybackEndReason.Faulted"/> from the voice instead.
    /// </para>
    /// <para>
    /// The stream is not disposed when the open fails: it was never read into a clip, so ownership is
    /// still the caller's.
    /// </para>
    /// </remarks>
    public ValueTask<AudioClip> OpenAsync(
        Stream stream,
        IAudioFormatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        return OpenCoreAsync(stream, extensionHint: null, options, cancellationToken);
    }

    /// <summary>Opens a file as a clip that decodes as it plays.</summary>
    /// <param name="path">The file to read, which the clip keeps open until it is disposed.</param>
    /// <param name="options">What the caller declared, or null to recognise the format from the bytes.</param>
    /// <param name="cancellationToken">Cancels the open, which is checked before the first byte is read.</param>
    /// <returns>The clip, which owns the file.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The file could not be read as audio.</exception>
    /// <remarks>
    /// The file is opened asynchronously and read through that path, so a slow disk does not hold a
    /// thread while the clip waits for its first bytes. The extension is passed to the winning provider
    /// as a hint and decides nothing.
    /// </remarks>
    public async ValueTask<AudioClip> OpenFromPathAsync(
        string path,
        IAudioFormatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        try
        {
            return await OpenCoreAsync(stream, Path.GetExtension(path), options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // The open failed, so nothing took the file: this call opened it, so this call closes it.
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<AudioClip> OpenCoreAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        var (header, headerLength) = await ReadPrefixAsync(stream, cancellationToken).ConfigureAwait(false);

        Stream source;

        if (stream.CanSeek)
        {
            stream.Position = 0;
            source = stream;
        }
        else
        {
            // The same prefix replay the claim read: an open still has to recognise the bytes, and a
            // live stream cannot be rewound to look at them again.
            source = new PrefixStream(header.AsMemory(0, headerLength), stream);
        }

        var declaration = options is null || options.GetType() == typeof(AudioLoadOptions) ? null : options;
        var provider = Find(header.AsSpan(0, headerLength), declaration);

        if (provider is null)
        {
            throw options is not null
                ? AudioFormatException.OptionsNotUnderstood(options.GetType())
                : AudioFormatException.Unrecognised();
        }

        bool leaveOpen = options is AudioLoadOptions load && load.LeaveOpen;
        string? hint = Normalise(extensionHint);

        IAudioStreamDecoder decoder;

        try
        {
            decoder = await provider.OpenAsync(source, hint, options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or AudioFormatException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new AudioFormatException(provider.Name, ex, declaration?.GetType());
        }

        return new AudioClip(_engine, decoder, stream, ownsStream: !leaveOpen);
    }

    /// <summary>The first provider in the list that claims these bytes, or null when none does.</summary>
    private IAudioFormatProvider? Find(ReadOnlySpan<byte> header, IAudioFormatOptions? declaration)
    {
        foreach (var provider in _providers)
        {
            bool claims;
            try
            {
                claims = provider.CanDecode(header, declaration);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A provider that cannot answer has not claimed the bytes. Deciding it here rather
                // than letting the exception out is what keeps a buggy provider from turning the open
                // of a WAV into an exception on the paint thread.
                claims = false;
            }

            if (claims)
            {
                return provider;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the bytes a provider is shown, asynchronously and cancellably, which is the whole
    /// difference between an open that can be abandoned and one that cannot.
    /// </summary>
    private static async ValueTask<(byte[] Bytes, int Length)> ReadPrefixAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var header = new byte[HeaderLength];
        int read = 0;

        while (read < header.Length)
        {
            int count = await stream
                .ReadAsync(header.AsMemory(read, header.Length - read), cancellationToken)
                .ConfigureAwait(false);

            if (count == 0)
            {
                break;
            }

            read += count;
        }

        return (header, read);
    }

    private static string? Normalise(string? extensionHint) =>
        string.IsNullOrEmpty(extensionHint) ? null : extensionHint.TrimStart('.').ToLowerInvariant();
}
