namespace Kolvir;

/// <summary>
/// How an <see cref="Image"/> control decides the resolution of the pixels it draws.
/// </summary>
/// <remarks>
/// Downscaling trades sharpness on a future resize for memory now, and only the application knows
/// whether a control will be resized and whether pixel-exact rendering matters. That is why the
/// choice is a property on the control and defaults to <see cref="Full"/>.
/// </remarks>
public enum ImageRenderResolution
{
    /// <summary>Draw the source at its own resolution. The default, and the historical behaviour.</summary>
    Full,

    /// <summary>
    /// Keep a display-resolution materialisation sized to the space the control actually draws
    /// into, and draw that. The control may ask a reloadable source to drop its full-resolution
    /// pixels while the display copy is held; the full image remains available through
    /// <see cref="Image.AcquireFullResolutionAsync"/> and is rebuilt when the control grows or is
    /// switched back to <see cref="Full"/>.
    /// </summary>
    DisplaySize,
}
