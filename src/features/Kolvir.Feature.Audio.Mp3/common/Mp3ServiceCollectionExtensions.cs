using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// The opt-in for applications that wire their features through
/// <see cref="ApplicationOptions.ConfigureServices"/>, next to <c>AddAudio()</c>.
/// </summary>
/// <remarks>
/// <para>
/// It registers one provider into the audio feature's list, and nothing else: the engine's factory is
/// composed from whatever providers the container holds, so after this call an MP3 is opened by the
/// same <c>OpenAsync</c> that opens a WAV and the call site does not change.
/// </para>
/// <para>
/// <b>The order the two calls are made in cannot matter.</b> The list is a collection registration,
/// resolved when the engine is constructed, so <c>AddMp3Audio()</c> before <c>AddAudio()</c> and after
/// it produce the same list - and a registry whose order mattered would make one of those two
/// spellings a bug.
/// </para>
/// <para>
/// A test that wants only this format composes its factory directly instead:
/// <c>new AudioClipFactory(engine, [Mp3AudioFormatProvider.Shared])</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services.AddAudio().AddMp3Audio(),
/// });
/// </code>
/// </example>
public static class Mp3ServiceCollectionExtensions
{
    /// <summary>Registers the MP3 format provider into the audio feature's provider list.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddMp3Audio(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // AddMp3Audio() in either order. TryAddEnumerable keys on the implementation type, so calling
        // this twice - or from two places - adds the provider once.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAudioFormatProvider>(Mp3AudioFormatProvider.Shared));

        return services;
    }
}
