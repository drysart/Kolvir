using Microsoft.Extensions.DependencyInjection;

namespace Kolvir.Feature.ImageResidency;

/// <summary>
/// Registration for the image residency policy.
/// </summary>
public static class ImageResidencyServiceCollectionExtensions
{
    /// <summary>
    /// Adds the image residency manager to the application's services.
    /// </summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="configure">Adjusts the byte budgets, or null for the defaults.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <remarks>
    /// Once registered, the manager discovers <see cref="Image"/> controls as their hosts complete
    /// layout passes and tracks each one against EffectiveInView: an image that scrolls out of view
    /// or is covered is treated as invisible for the idle wait and for the budget, even while it is
    /// still <see cref="Control.IsDisplayed"/> true. It also enforces the byte budgets across the
    /// images it manages, releasing decoded pixels of the least-recently-visible off-screen images
    /// first and then their retained encoded data.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddImageResidency(
        this IServiceCollection services,
        Action<ImageResidencyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new ImageResidencyOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton<ImageResidencyManager>();

        ImageResidencyManager.EnsureDiscovery();

        return services;
    }
}
