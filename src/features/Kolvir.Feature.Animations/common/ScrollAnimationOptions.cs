namespace Kolvir.Feature.Animations;

/// <summary>
/// How a scroll is animated: one complete set of values, replaced rather than edited.
/// </summary>
/// <remarks>
/// <para>
/// It is a record because <c>with</c> is the point. Changing one value is
/// <c>defaults.Options = defaults.Options with { Duration = … }</c> - one expression, one whole object,
/// and every other value carried over from the set that was in force rather than repeated from a
/// default that may have moved since. A class with <c>init</c> properties has no <c>with</c> at all, so
/// the same edit becomes an object initializer that restates every other value.
/// </para>
/// <para>
/// Immutability is what makes a glide consistent: a glide reads the set once, when it starts, and
/// applies it for its whole duration, so a settings page saved halfway through cannot change the
/// speed of the motion the user is watching. <see cref="ScrollAnimationDefaults"/> is the service that
/// makes replacement possible and is the thing an application types to read what is in force.
/// </para>
/// <code>
/// services.AddAnimations();
/// var defaults = Application.Current?.Services.GetRequiredService&lt;ScrollAnimationDefaults&gt;();
/// defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(120) };
/// </code>
/// </remarks>
public sealed record ScrollAnimationOptions
{
    /// <summary>
    /// The set a plain <c>AddAnimations()</c> registers: 200 ms on
    /// <see cref="Kolvir.Feature.Animations.Easing.EaseOutCubic"/>, the feel the package recommends.
    /// It is the one place those values are written down.
    /// </summary>
    public static ScrollAnimationOptions Default { get; } = new();

    /// <summary>
    /// How long a glide takes: 200 ms unless the application replaces the set. Zero means every
    /// scroll is instant.
    /// </summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The curve a glide follows. Never null: a linear glide is written as
    /// <see cref="Kolvir.Feature.Animations.Easing.Linear"/>.
    /// </summary>
    /// <remarks>
    /// Ease-out by default: a scroll is always an arrival and overshoot is not wanted.
    /// </remarks>
    public Func<double, double> Easing { get; init; } =
        Kolvir.Feature.Animations.Easing.EaseOutCubic;   // qualified: the property shadows the type
}
