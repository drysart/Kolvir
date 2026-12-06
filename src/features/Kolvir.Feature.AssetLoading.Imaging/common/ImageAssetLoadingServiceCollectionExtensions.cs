using Kolvir.Feature.AssetLoading.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.AssetLoading.Imaging;

/// <summary>
/// The two calls an application that draws an image from a URI needs: the image decoder on its own, and
/// the image decoder plus the HTTP transport.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the convenience lives here and not in the HTTP package.</b> A method that registers an image
/// decoder has to name one, and the HTTP package must not. So <c>AddHttpAssetLoading()</c> moved to this
/// package, which is where an application looking for an image decoder looks, and the trade is stated
/// rather than hidden: an application that fetches from somewhere else with our image decoder takes
/// <c>Kolvir.Feature.AssetLoading.Http</c> into its build graph without shipping a byte of it
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D11).
/// </para>
/// <para>
/// <b>The two registrations are independent.</b> <see cref="AddImageAssetDecoding"/> registers a
/// decoder and nothing else, so an application with its own transport - a file, an embedded resource, a
/// byte array in memory - writes one line and gets the image decoder for it:
/// </para>
/// <code>
/// services.AddAssetLoading()
///         .AddAssetTransport(new EmbeddedResourceTransport())
///         .AddImageAssetDecoding();
/// </code>
/// <para>
/// Every registration is a <c>TryAdd</c>, so calling a convenience twice, or calling one after
/// registering by hand, leaves one of each.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services.AddHttpAssetLoading(),
/// });
///
/// var image = new Image { SourceUri = "https://example.test/logo.png" };
/// </code>
/// </example>
public static class ImageAssetLoadingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the image decoder, without a transport.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// It also calls <c>AddAssetLoading()</c>, which is idempotent, so this call alone is enough
    /// infrastructure for a transport an application registers itself. The decoder is resolved from the
    /// container, so <see cref="IImageDataFactory"/> - which <see cref="Application"/> registers, and
    /// which an application without one registers itself - is what it decodes through.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddImageAssetDecoding(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAssetLoading();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAssetDecoder, ImageAssetDecoder>());

        return services;
    }

    /// <summary>
    /// Registers HTTP image loading with the default settings: the <c>http</c> and <c>https</c>
    /// transport, and the image decoder.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// No transport is named at the call site because this is the common case: an application that
    /// wants an <c>Image</c> to follow an <c>https</c> URI asks for exactly that. An application that
    /// wants a different transport keeps its call and adds the decoder:
    /// <c>.AddAssetTransport(...).AddImageAssetDecoding()</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddHttpAssetLoading(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.AddHttpAssetTransport().AddImageAssetDecoding();
    }

    /// <summary>
    /// Registers HTTP image loading with the given transport options, which stay live for the
    /// application's life.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="options">
    /// The settings. It is registered as an instance, so the caller keeps a reference to the same
    /// object the transport reads; assigning to it later changes the running transport.
    /// </param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// The options are the HTTP transport's, since that is the half with limits and a deadline to
    /// configure. The image decoder has nothing to configure: its buffer bound is
    /// <see cref="ImageDataFactory.BufferLimit"/>, which is a property of the image factory an
    /// application resolves rather than of this registration.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or
    /// <paramref name="options"/> is null.</exception>
    public static IServiceCollection AddHttpAssetLoading(
        this IServiceCollection services,
        HttpAssetTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        return services.AddHttpAssetTransport(options).AddImageAssetDecoding();
    }
}
