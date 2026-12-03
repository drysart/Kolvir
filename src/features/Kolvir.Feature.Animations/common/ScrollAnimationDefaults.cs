namespace Kolvir.Feature.Animations;

/// <summary>
/// The scrolling defaults in force, and the way an application replaces them while it runs.
/// </summary>
/// <remarks>
/// <para>
/// One object per application, registered by <c>AddAnimations()</c> in either of its forms. The
/// registration is <c>TryAdd</c>, so the first call decides the service and a second one is a no-op -
/// including the trap where an application calls <c>AddAnimations()</c> and then
/// <c>AddAnimations(options)</c>: the options are discarded and it goes on scrolling instantly, silently,
/// because nothing throws. After registration this service is the only way to change the settings.
/// </para>
/// <para>
/// <see cref="Options"/> is one settable reference rather than a settable value per setting, so a change
/// is one atomic replacement: there is no interval in which a glide could read a duration from one set
/// and an easing from another. It is read once, when a glide starts, and never per frame.
/// </para>
/// <para>
/// Every member is UI-thread only, like the rest of the feature.
/// </para>
/// <code>
/// var defaults = Application.Current?.Services.GetRequiredService&lt;ScrollAnimationDefaults&gt;();
/// defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(120) };
/// </code>
/// </remarks>
public sealed class ScrollAnimationDefaults
{
    private ScrollAnimationOptions _options;

    /// <summary>Creates the service with the set that is in force.</summary>
    /// <param name="options">The options; a null is a call-site bug rather than a set of defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public ScrollAnimationDefaults(ScrollAnimationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// The defaults in force. Never null; assigning replaces the whole set at once.
    /// </summary>
    /// <remarks>
    /// Replacing it does not move anything that is already moving: a glide finishes on the values it
    /// started with, and the new set applies from the next request onward - including a retarget of the
    /// motion in flight, which is a new request.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public ScrollAnimationOptions Options
    {
        get => _options;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _options = value;
        }
    }

    /// <summary>
    /// The defaults the running application registered, or null when it registered none - which is
    /// what a glide asks before it inherits anything.
    /// </summary>
    internal static ScrollAnimationDefaults? Find() =>
        Application.Current?.Services.GetService(typeof(ScrollAnimationDefaults)) as ScrollAnimationDefaults;
}
