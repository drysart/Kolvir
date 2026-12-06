using Kolvir.Feature.AssetLoading.Http;
using Kolvir.Feature.Audio;
using Kolvir.Feature.Audio.Mp3;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Audio.Tests;

/// <summary>
/// The base every audio test class derives from: an engine over no platform at all, the fake transport,
/// and the container an application would build with <c>AddHttpAudioLoading()</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>No audio device, and nothing that needs one.</b> The engine is the manual one the audio package's
/// own suite uses - <c>new AudioEngine(platform: null, ...)</c> - registered as the application's
/// <see cref="IAudioEngine"/> before the feature is registered, so <c>AddAudio()</c>'s own engine stays
/// unresolved and no platform half is ever constructed. A test here asserts what a clip owns, not what
/// it sounds like, and that must not depend on the machine having an output.
/// </para>
/// <para>
/// The format list is the two this feature ships plus MPEG: a WAV is the format that cannot stream, and
/// an MP3 is the only one in the repository that can, so those two are what the detach branch is proved
/// with.
/// </para>
/// </remarks>
public abstract class AudioAssetLoadingTestBase
{
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<AudioEngine> _engines = [];

    /// <summary>Disposes the containers and engines a test built, so no state outlives it.</summary>
    [TestCleanup]
    public void DisposeProvidersAndEngines()
    {
        foreach (ServiceProvider provider in _providers)
        {
            provider.Dispose();
        }

        foreach (AudioEngine engine in _engines)
        {
            engine.Dispose();
        }

        _providers.Clear();
        _engines.Clear();
    }

    /// <summary>The engine every test loads through, over no platform.</summary>
    /// <returns>The application's audio engine, disposed with the test.</returns>
    protected IAudioEngine CreateEngine()
    {
        var engine = new AudioEngine(
            platform: null,
            providers: [WavAudioFormatProvider.Shared, Mp3AudioFormatProvider.Shared],
            manual: true);

        _engines.Add(engine);

        return engine;
    }

    /// <summary>Builds the container an application would have, with the test's transport.</summary>
    /// <param name="engine">The engine the decoder and the clips go through.</param>
    /// <param name="options">The transport settings under test, which stay live.</param>
    /// <param name="handler">The fake transport.</param>
    /// <returns>The container, for resolving the manager and the provider.</returns>
    protected ServiceProvider CreateProvider(
        IAudioEngine engine,
        HttpAssetTransportOptions options,
        HttpMessageHandler handler)
    {
        options.MessageHandler = handler;

        var services = new ServiceCollection();

        // Registered before the feature so it is the engine the decoder resolves; AddAudio()'s own
        // registration is a TryAdd and leaves this one in place.
        services.AddSingleton<IAudioEngine>(engine);
        services.AddHttpAudioLoading(options);

        ServiceProvider provider = services.BuildServiceProvider();
        _providers.Add(provider);

        return provider;
    }

    /// <summary>Asks the provider for a handle and submits it to the manager, as an application does.
    /// </summary>
    /// <param name="provider">The container.</param>
    /// <param name="uri">The URI to load.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The caller's task.</returns>
    protected static Task<AudioClip> Load(
        IServiceProvider provider,
        string uri,
        CancellationToken cancellationToken = default)
    {
        IAssetLoaderProvider loaders = provider.GetRequiredService<IAssetLoaderProvider>();

        Assert.IsTrue(
            loaders.TryCreateAssetLoader(uri, out IAssetLoader<AudioClip>? loader),
            $"the provider should make a loader for {uri}");

        return provider.GetRequiredService<IAssetLoadManager>().LoadAsync(loader, null, cancellationToken);
    }
}
