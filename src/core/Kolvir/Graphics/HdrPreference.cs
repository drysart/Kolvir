namespace Kolvir;

/// <summary>
/// Whether a window may present through a high-dynamic-range path, asked for by the application.
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="SdrOnly"/> is the default and costs nothing.</b> A window that never asks presents
/// through the sRGB chain into an 8-bit sRGB surface, which is what an application gets from a build
/// without this feature: the same chain, the same working surface and the same memory. Applications
/// have to opt in, because the memory, the behaviour on hardware nobody has tested and the odds that
/// an application shows light above white all argue for the cheap answer being the one you get
/// without deciding.
/// </para>
/// <para>
/// <b>This is about the present path, not about content.</b> Under <see cref="Auto"/> the working
/// surface is half-float linear as well, so the choice buys (and costs) both halves. Under
/// <see cref="SdrOnly"/> both halves stay as they are, which is why the default is free rather than
/// merely cheaper.
/// </para>
/// <para>
/// <b>A backend that cannot present HDR resolves <see cref="Auto"/> to <see cref="SdrOnly"/>.</b>
/// The working surface is a function of what the backend can actually present, not of the property:
/// a float surface on a platform with no HDR present path would pay the memory and buy nothing. See
/// <see cref="WorkingColorSpace.Resolve"/>.
/// </para>
/// </remarks>
public enum HdrPreference
{
    /// <summary>Never present through a high-dynamic-range path. The default.</summary>
    SdrOnly = 0,

    /// <summary>
    /// Present through the best path the display offers, and render into a half-float linear surface
    /// so there is light above white to present.
    /// </summary>
    Auto = 1,
}
