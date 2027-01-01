using Kolvir.Feature.AssetLoading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.AssetLoading.EmbeddedResource;

/// <summary>
/// The opt-in for applications that want <c>res://&lt;assemblyname&gt;/&lt;resourcename&gt;</c> URIs
/// loaded from embedded manifest resources: one call registers the transport.
/// </summary>
/// <remarks>
/// It calls <see cref="AssetLoadingServiceCollectionExtensions.AddAssetLoading"/> itself, so the
/// call stands on its own and composes with any other transport registration in either order. The
/// transport walks the assemblies already loaded in the process and reads their manifest streams by
/// name, which keeps it AOT-compatible; every registration is a <c>TryAdd</c>, so calling it twice
/// leaves one manager and one transport.
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services
///         .AddEmbeddedResourceAssetTransport()
///         .AddAssetDecoder(new MyTextDecoder()),
/// });
/// </code>
/// </example>
public static class EmbeddedResourceAssetTransportServiceCollectionExtensions
{
    /// <summary>Registers the embedded-resource transport.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddEmbeddedResourceAssetTransport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAssetLoading();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAssetTransport, EmbeddedResourceAssetTransport>());

        return services;
    }
}
