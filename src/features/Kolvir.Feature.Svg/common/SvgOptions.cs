using SkiaSharp;

namespace Kolvir.Feature.Svg;

/// <summary>
/// What an SVG load can be told, for the one thing SVG needs that a plain image does not:
/// what <c>currentColor</c> resolves to.
/// </summary>
/// <remarks>
/// <para>
/// <c>currentColor</c> is resolved while the document is parsed. This option supplies the default
/// when a caller asks for a frame without a foreground color; an <see cref="Image"/> control instead
/// passes its <see cref="Control.EffectiveForeColor"/> on each frame through
/// <see cref="RenderImageFrameArgs"/>. Either way the color keys the parse cache: the same bytes at
/// a different colour is a different parse, which is why this is not a property on the data.
/// </para>
/// <para>
/// The typed spelling is
/// <see cref="SvgImageDataFactoryExtensions.LoadFromBytes(IImageDataFactory, ReadOnlySpan{byte}, SvgOptions)"/>
/// and its path and stream siblings, so the format-specific setting is discoverable on the same
/// factory every other image goes through.
/// </para>
/// </remarks>
public sealed class SvgOptions : IImageFormatOptions
{
    /// <summary>
    /// What <c>currentColor</c> resolves to, or null (the default) for SVG's own default of black.
    /// </summary>
    /// <remarks>
    /// Elements that name a colour of their own keep it; only <c>currentColor</c> follows this.
    /// </remarks>
    public SKColor? CurrentColor { get; set; }
}
