using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kolvir.Feature.Animations;

/// <summary>
/// The opt-in for animations: registers the application's single frame clock.
/// </summary>
/// <remarks>
/// <para>
/// This is the whole of what an application has to do. Nothing in the feature runs without it - no
/// scheduler exists, nothing resolves one, and an application that never calls this gets none of the
/// code in its published executable, which is what makes animations a rung-3 feature rather than
/// something every application pays for.
/// </para>
/// <para>
/// The scheduler is a singleton because the clock is per application, not per control: one timer
/// advances every animation the application runs, and no timer runs at all while nothing is
/// animating.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var application = new Application(backend, new ApplicationOptions
/// {
///     ConfigureServices = services => services.AddAnimations(),
/// });
/// </code>
/// </example>
public static class AnimationsServiceCollectionExtensions
{
    /// <summary>Registers the animation scheduler for the application.</summary>
    /// <param name="services">The collection being built.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// A <see cref="TimeProvider"/> is registered only when the application has not supplied one, so
    /// an application or a test that registers its own clock before calling this gets it used
    /// instead of the system clock. Both registrations are <c>TryAdd</c>, which is what makes the
    /// call idempotent and what keeps a caller's choice.
    /// </para>
    /// <para>
    /// The scrolling defaults this also registers are the type's own: a zero duration, which means
    /// every scroll is exactly as instant as it was before the feature existed. An application that
    /// called this before animated scrolling existed therefore keeps today's behaviour, and one that
    /// wants a glide says so with the overload below.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddAnimations(this IServiceCollection services) =>
        services.AddAnimations(new ScrollAnimationOptions());

    /// <summary>Registers the animation scheduler and the given scrolling defaults.</summary>
    /// <param name="services">The collection being built.</param>
    /// <param name="options">The application-wide scrolling defaults.</param>
    /// <returns>The same collection, so calls can be chained.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="options"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// Every registration is <c>TryAdd</c>, so the <b>first</b> call decides and every later one is a
    /// no-op: a second call is a composition accident - two libraries each opting in - rather than an
    /// error, and nothing throws. The trap that follows is worth knowing about: an application that
    /// calls <c>AddAnimations()</c> and then <c>AddAnimations(options)</c> keeps the first registration,
    /// so its options are discarded and it goes on scrolling instantly. After registration
    /// <see cref="ScrollAnimationDefaults.Options"/> is the only way to change the settings.
    /// </para>
    /// <para>
    /// The scrolling bootstrap is registered as an application hook, which is what installs the feature
    /// on containers nobody told it about; an application that never calls this registers no hook and
    /// publishes without any of it.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddAnimations(this IServiceCollection services, ScrollAnimationOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(CreateScheduler);
        services.TryAddSingleton(new ScrollAnimationDefaults(options));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IApplicationHook, ScrollAnimationBootstrap>());

        return services;
    }

    private static AnimationScheduler CreateScheduler(IServiceProvider provider) =>
        new(provider.GetRequiredService<TimeProvider>(), new AnimationTimerFrameSource());
}
