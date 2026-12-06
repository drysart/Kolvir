using Kolvir.Feature.AssetLoading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// The opt-in for applications that want <c>http</c> and <c>https</c> URIs fetched: one call registers
/// the options and the transport.
/// </summary>
/// <remarks>
/// <para>
/// <b>It registers a transport, not a decoder.</b> Where the bytes come from and what they become are
/// separate registrations, so a package that must not name an image cannot register one. An
/// application that wants an <c>Image</c> to follow an <c>https</c> URI calls
/// <c>AddHttpAssetLoading()</c> from <c>Kolvir.Feature.AssetLoading.Imaging</c>, which is this call
/// plus the image decoder (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D11).
/// </para>
/// <para>
/// <b>It stands on its own.</b> It calls <see cref="AssetLoadingServiceCollectionExtensions.AddAssetLoading"/>
/// itself, and does so with <c>TryAddSingleton</c> registrations, so an application that already called
/// it - or that calls both in any order - gets one manager rather than two.
/// </para>
/// <para>
/// <b>Runtime access to the options.</b> Keep the instance passed to the call. Raising a limit is then
/// one assignment with no service lookup and no knowledge of the container:
/// </para>
/// <code>
/// var http = new HttpAssetTransportOptions { MaxConcurrentRequestsPerHost = 4 };
/// services.AddHttpAssetTransport(http);
///
/// http.MaxConcurrentRequestsPerHost = 12;   // the queue starts moving on the next walk
/// </code>
/// <para>
/// The instance is the same one the container holds, so an application that keeps it and one that
/// resolves it are looking at the same values.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services
///         .AddAssetLoading()
///         .AddHttpAssetTransport()
///         .AddAssetDecoder(new MyTextDecoder()),
/// });
/// </code>
/// </example>
public static class HttpAssetTransportServiceCollectionExtensions
{
    /// <summary>Registers the HTTP transport with the default settings.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// There is one options object per application, registered as a singleton because the transport
    /// reads it live for the life of the process. Call it once - a second call adds nothing, because
    /// <c>TryAddEnumerable</c> recognises the transport's implementation type.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddHttpAssetTransport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.AddHttpAssetTransport(new HttpAssetTransportOptions());
    }

    /// <summary>
    /// Registers the HTTP transport with the given options, which stay live for the application's life.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="options">
    /// The settings. It is registered as an instance, so the caller keeps a reference to the same object
    /// the transport reads; assigning to it later changes the running transport.
    /// </param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// The first options registration wins, in the same way every other registration in this feature is
    /// a <c>TryAdd</c>: registering an instance yourself before this call is supported, and this call
    /// then leaves yours in place.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or
    /// <paramref name="options"/> is null.</exception>
    public static IServiceCollection AddHttpAssetTransport(
        this IServiceCollection services,
        HttpAssetTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddAssetLoading();
        services.TryAddSingleton(options);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAssetTransport, HttpAssetTransport>());

        return services;
    }
}
