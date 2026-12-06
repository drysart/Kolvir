using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The opt-in for asset loading: registers the manager and the provider, and registers the
/// application's transports and decoders.
/// </summary>
/// <remarks>
/// <para>
/// Nothing in the feature exists without <see cref="AddAssetLoading"/>: no manager, no provider, and no
/// line of this package in a published executable for an application that never calls it, which is
/// what makes asset loading a rung-3 feature rather than something every application pays for
/// (dev-docs/ASSET-LOADING.md section 7).
/// </para>
/// <para>
/// It registers the infrastructure and nothing else. It registers no transport and no decoder - HTTP
/// lives in <c>Kolvir.Feature.AssetLoading.Http</c>, the image decoder in
/// <c>Kolvir.Feature.AssetLoading.Imaging</c> - because a bundle would drag in things an application
/// did not ask for (section 2.2).
/// </para>
/// <para>
/// <b>Two registrations, two axes.</b> A transport answers where bytes come from and is applicable to
/// every result type; a decoder answers what they become and is applicable to every transport. An
/// application registers one of each, or uses a convenience such as <c>AddHttpAssetLoading()</c> that
/// registers both (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D11).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services
///         .AddAssetLoading()
///         .AddAssetTransport(new EmbeddedResourceTransport())
///         .AddAssetDecoder(new MyConfigDecoder(serializer)),
/// });
/// </code>
/// </example>
public static class AssetLoadingServiceCollectionExtensions
{
    /// <summary>Registers the asset load manager and the loader provider for the application.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// <para>
    /// Both registrations are <c>TryAddSingleton</c>, so calling this twice - or from two call sites -
    /// does nothing the second time, and a caller's own registration of either service is kept. That
    /// is what stops the infrastructure call from being mandatory and ordering-sensitive.
    /// </para>
    /// <para>
    /// The manager is a singleton because the queue spans windows: a window that closes disposes its
    /// control tree, and its loads cancel through that rather than through a manager per window. The
    /// provider is a singleton because it holds nothing but the transports and decoders, which are
    /// singletons themselves.
    /// </para>
    /// <para>
    /// Calling this alone is a legitimate state: the manager and the provider resolve, nothing is
    /// registered, and the provider answers false for every URI. An application that brings its own
    /// transport and decoder registers them with <see cref="AddAssetTransport"/> and
    /// <see cref="AddAssetDecoder"/> and needs nothing else.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddAssetLoading(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IAssetLoadManager>(static _ => new AssetLoadManager());
        services.TryAddSingleton<IAssetLoaderProvider>(
            static provider => new AssetLoaderProvider(
                provider.GetServices<IAssetTransport>(),
                provider.GetServices<IAssetDecoder>()));

        return services;
    }

    /// <summary>
    /// Registers one transport, in call order, for the provider to ask.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="transport">The transport - one answer to "where the bytes are", for a whole scheme
    /// or format, not one request.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// <para>
    /// The provider asks the registered transports in registration order and the first match wins, so
    /// this order is the rule: a transport registered earlier claims a URI before one registered later
    /// gets the chance (dev-docs/ASSET-LOADING.md section 2.3). Each call appends, which is how the
    /// ordering stays visible and free.
    /// </para>
    /// <para>
    /// The instance is registered as a singleton because a transport holds the counting state its
    /// fetches coordinate through - the total and per-host limits - and that is process-wide by
    /// definition. A scoped registration would be a captive dependency: the manager resolves the
    /// provider for the life of the application.
    /// </para>
    /// <para>
    /// This does not call <see cref="AddAssetLoading"/>: the infrastructure call is the application's
    /// opt-in, and the conveniences that ship a family (<c>AddHttpAssetLoading()</c>) make it on the
    /// caller's behalf.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or
    /// <paramref name="transport"/> is null.</exception>
    public static IServiceCollection AddAssetTransport(this IServiceCollection services, IAssetTransport transport)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(transport);

        services.AddSingleton(transport);

        return services;
    }

    /// <summary>
    /// Registers one decoder, for the result type it produces.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="decoder">The decoder - one answer to "what the bytes become", for one result
    /// type.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// <para>
    /// At most one decoder may produce a given <see cref="IAssetDecoder.ResultType"/>, and two that do
    /// throw when the provider is constructed rather than one of them winning silently
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D5).
    /// </para>
    /// <para>
    /// <c>TryAddEnumerable</c> recognises the decoder's implementation type, so registering the same
    /// instance twice is harmless - which is what makes a convenience call and an explicit call
    /// compose rather than collide.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or
    /// <paramref name="decoder"/> is null.</exception>
    public static IServiceCollection AddAssetDecoder(this IServiceCollection services, IAssetDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(decoder);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAssetDecoder>(decoder));

        return services;
    }
}
