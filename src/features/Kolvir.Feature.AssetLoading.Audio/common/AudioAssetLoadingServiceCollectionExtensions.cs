using Kolvir.Feature.AssetLoading.Http;
using Kolvir.Feature.Audio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.AssetLoading.Audio;

/// <summary>
/// The two calls an application that plays a clip from a URI needs: the audio decoder on its own, and
/// the audio decoder plus the HTTP transport.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the convenience lives here.</b> A method that registers an audio decoder has to name one, and
/// the HTTP package must not. So <c>AddHttpAudioLoading()</c> is in this package, and the alternative -
/// a fourth package holding nothing but conveniences - was rejected as sprawl for three lines
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D11).
/// </para>
/// <para>
/// <b>Both calls register the audio engine, and that is not a convenience.</b> A decoder with no engine
/// has nothing to decode through: the format list and the device a clip plays on both come from it. The
/// registration is <c>TryAdd</c> throughout, so an application that called <c>AddAudio()</c> itself -
/// or registered its own platform half first - keeps what it registered.
/// </para>
/// <para>
/// <b>The two registrations are independent.</b> <see cref="AddAudioAssetDecoding"/> registers a decoder
/// and nothing else, so an application with its own transport - a file, an embedded resource - writes
/// one line and gets the decoder for it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services.AddHttpAudioLoading(),
/// });
///
/// var loaders = application.Services.GetRequiredService&lt;IAssetLoaderProvider&gt;();
/// var manager = application.Services.GetRequiredService&lt;IAssetLoadManager&gt;();
///
/// if (loaders.TryCreateAssetLoader("https://example.test/theme.mp3", out IAssetLoader&lt;AudioClip&gt;? loader))
/// {
///     AudioClip theme = await manager.LoadAsync(loader, null, CancellationToken.None);
///     theme.Start();
/// }
/// </code>
/// </example>
public static class AudioAssetLoadingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the audio decoder, without a transport.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// It also registers the audio engine (<c>AddAudio()</c>) and the asset-loading infrastructure, both
    /// idempotently, so this call alone is enough for a transport an application registers itself. The
    /// engine decides what the bytes are, because the format list belongs to it.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddAudioAssetDecoding(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAudio();
        services.AddAssetLoading();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAssetDecoder, AudioAssetDecoder>());

        return services;
    }

    /// <summary>
    /// Registers HTTP audio loading with the default settings: the <c>http</c> and <c>https</c> transport,
    /// the audio engine and the audio decoder.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// It composes with <c>AddHttpAssetLoading()</c> in either order: every registration is a
    /// <c>TryAdd</c>, so an application that wants images and audio gets one transport, one engine and
    /// two decoders rather than two of anything.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddHttpAudioLoading(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.AddHttpAssetTransport().AddAudioAssetDecoding();
    }

    /// <summary>
    /// Registers HTTP audio loading with the given transport options, which stay live for the
    /// application's life.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="options">
    /// The settings. It is registered as an instance, so the caller keeps a reference to the same object
    /// the transport reads; assigning to it later changes the running transport.
    /// </param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or
    /// <paramref name="options"/> is null.</exception>
    public static IServiceCollection AddHttpAudioLoading(
        this IServiceCollection services,
        HttpAssetTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        return services.AddHttpAssetTransport(options).AddAudioAssetDecoding();
    }
}
