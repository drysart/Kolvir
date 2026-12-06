using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.AssetLoading.Tests;

/// <summary>
/// A loader provider that claims every URI and hands out loaders the test completes by hand, keeping
/// each one so a test can inspect the request that was made for it.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is a provider, not a transport.</b> The <see cref="Image"/> integration asks
/// <see cref="IAssetLoaderProvider"/> for a loader and submits it to the manager; everything after that
/// is the manager's own contract, which is what the integration suite is about. The provider is the
/// seam the integration actually uses (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D6), so driving it
/// directly is what keeps that suite's assertions - the URI, the placeholder, the state machine, the
/// priority - the ones that were written, with no transport and no decoder between them and the
/// control.
/// </para>
/// <para>
/// The loaders are <see cref="FakeAssetLoader{TResult}"/>s completed with a
/// <see cref="TestImage"/>, so a test can tell a load that was cancelled from one that was released.
/// </para>
/// </remarks>
internal sealed class ImageLoaderFactory : IAssetLoaderProvider
{
    /// <summary>Every loader the test has asked for, in order.</summary>
    public List<FakeAssetLoader<ImageData>> Loaders { get; } = [];

    /// <summary>The URIs the integration asked about, in order.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>
    /// Runs for each loader this provider makes, so a test can make it complete on start, fail, or hold
    /// its gate shut before the control ever sees it.
    /// </summary>
    public Action<FakeAssetLoader<ImageData>>? Configure { get; set; }

    /// <inheritdoc/>
    public bool TryCreateAssetLoader<TResult>(string uri, [NotNullWhen(true)] out IAssetLoader<TResult>? loader)
    {
        Asked.Add(uri);

        if (typeof(TResult) != typeof(ImageData))
        {
            loader = null;

            return false;
        }

        var fake = new FakeAssetLoader<ImageData>();
        Configure?.Invoke(fake);
        Loaders.Add(fake);
        loader = (IAssetLoader<TResult>)(object)fake;

        return true;
    }

    /// <summary>The loader for the last request, or null when none was made.</summary>
    public FakeAssetLoader<ImageData>? Last => Loaders.Count == 0 ? null : Loaders[^1];
}

/// <summary>
/// A provider that claims nothing, which is an application with the infrastructure registered and no
/// transport at all.
/// </summary>
internal sealed class RefusingImageLoaderFactory : IAssetLoaderProvider
{
    /// <inheritdoc/>
    public bool TryCreateAssetLoader<TResult>(string uri, [NotNullWhen(true)] out IAssetLoader<TResult>? loader)
    {
        loader = null;

        return false;
    }
}

/// <summary>
/// Registers a stub provider for the integration suite, in place of the real one.
/// </summary>
/// <remarks>
/// <para>
/// <b>The name is kept deliberately.</b> Before the split this was <c>AddAssetLoaderFactory(factory)</c>
/// and the suite's call sites said so; the registration now installs a stub
/// <see cref="IAssetLoaderProvider"/> because a factory no longer exists. Keeping the name and the
/// shape is what leaves <c>ImageSourceLoadingTests</c> - whose assertions are the ones the plan says
/// must not change - untouched, and the honesty of it is here rather than in the call site: what the
/// helper installs is a provider standing in for the real one, not a factory.
/// </para>
/// <para>
/// It must be registered after <c>AddAssetLoading()</c>, which the scene does: a single service
/// resolves to its last registration, so this one wins over the real provider.
/// </para>
/// </remarks>
internal static class StubLoaderProviderRegistrationExtensions
{
    /// <summary>Registers <paramref name="provider"/> as the application's only loader provider.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="provider">The stub that stands in for the real provider.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    public static IServiceCollection AddAssetLoaderFactory(
        this IServiceCollection services,
        IAssetLoaderProvider provider) =>
        services.AddSingleton(provider);
}
