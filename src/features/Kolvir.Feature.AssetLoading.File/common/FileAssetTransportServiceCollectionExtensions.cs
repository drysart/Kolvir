using Kolvir.Feature.AssetLoading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.AssetLoading.File;

/// <summary>
/// The opt-in for applications that want <c>file:</c> URIs loaded from the local file system: one
/// call registers the transport.
/// </summary>
/// <remarks>
/// It calls <see cref="AssetLoadingServiceCollectionExtensions.AddAssetLoading"/> itself, so the
/// call stands on its own and composes with any other transport registration in either order. Every
/// registration is a <c>TryAdd</c>: calling it twice leaves one manager, one options object and one
/// transport.
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services
///         .AddFileAssetTransport()
///         .AddAssetDecoder(new MyTextDecoder()),
/// });
/// </code>
/// </example>
public static class FileAssetTransportServiceCollectionExtensions
{
    /// <summary>Registers the local file transport with the default settings.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddFileAssetTransport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.AddFileAssetTransport(new FileAssetTransportOptions());
    }

    /// <summary>Registers the local file transport with the given settings.</summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="options">
    /// The settings, registered as an instance so the caller keeps a reference to the same object
    /// the transport reads.
    /// </param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or
    /// <paramref name="options"/> is null.</exception>
    public static IServiceCollection AddFileAssetTransport(
        this IServiceCollection services,
        FileAssetTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddAssetLoading();
        services.TryAddSingleton(options);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAssetTransport, FileAssetTransport>());

        return services;
    }
}
