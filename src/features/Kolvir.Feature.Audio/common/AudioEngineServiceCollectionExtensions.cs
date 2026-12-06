using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.Audio;

/// <summary>
/// The one registration every platform half shares: the engine itself, over whichever platform half
/// that half registered.
/// </summary>
/// <remarks>
/// <para>
/// The platform halves each expose a public <c>AddAudio()</c> - same name, same signature, on every
/// platform - which registers its own <see cref="IPlatformAudio"/> and then calls this. Splitting it
/// this way keeps the engine in <c>common/</c>, where it belongs, without a second public entry point
/// an application could call by mistake.
/// </para>
/// <para>
/// The platform half is optional on purpose. A machine whose library is missing, a test that wants no
/// audio at all, and a platform whose half does not exist yet all end up with an engine over no
/// platform, which reports the null device and plays silence on a real timeline. Nothing throws, and
/// nothing has to be special-cased at the call site.
/// </para>
/// </remarks>
internal static class AudioEngineServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IAudioEngine"/> over the registered platform half, if any.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    internal static IServiceCollection AddAudioEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The two formats this package ships, registered here rather than in each platform half:
        // there is one place a provider can be forgotten, and it is not three. A format package
        // registers its own (`AddMp3Audio()` and the like), because it is a separate assembly and has
        // to; the list the engine sees is whatever both of them contributed.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAudioFormatProvider>(WavAudioFormatProvider.Shared));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAudioFormatProvider>(RawPcmFormatProvider.Shared));

        // One engine per application, because a device and the stream it carries belong to a process
        // rather than to a window, and because the null device's timeline is one timer. The provider
        // list is resolved here, so the order an application declared its packages in cannot matter:
        // the factory sorts by priority and breaks ties by registration, not by declaration order.
        services.TryAddSingleton(static provider =>
            new AudioEngine(
                provider.GetService<IPlatformAudio>(),
                provider.GetServices<IAudioFormatProvider>()) as IAudioEngine);

        return services;
    }
}
