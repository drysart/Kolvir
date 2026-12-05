using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>
/// A control that paints pseudo-random pixels, so a shot of it is a real image that does not compress.
/// </summary>
/// <remarks>
/// <para>
/// The large-payload path in the protocol is a function of <em>bytes</em>, not of pixels: a 1080p window
/// of flat colour encodes to a few tens of kilobytes and never reaches a continuation, which would let
/// the chunking code sit untested while the suite reported green. So the test needs an image whose
/// encoded size really is past the line cap, and noise is the only content that reliably is.
/// </para>
/// <para>
/// Every pixel is its own, rather than a small tile repeated: a tiled image whose rows repeat is exactly
/// what PNG's own up-filter is best at, and a compression win of that size would put the image back
/// under the cap on some Skia versions and not others. The bitmap is built once, on the first paint,
/// when the control finally has a size - and it is seeded, so a run is reproducible.
/// </para>
/// </remarks>
public sealed class NoiseControl : Control
{
    private SKBitmap? _noise;

    /// <summary>Paints the noise over the whole client rectangle.</summary>
    /// <param name="canvas">The canvas, already translated into this control's coordinates.</param>
    /// <param name="rect">The rectangle to paint.</param>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        base.OnPaint(canvas, rect);

        int width = Math.Max(1, (int)MathF.Ceiling(rect.Width));
        int height = Math.Max(1, (int)MathF.Ceiling(rect.Height));

        if (_noise is null || _noise.Width < width || _noise.Height < height)
        {
            _noise?.Dispose();
            _noise = CreateNoise(width, height);
        }

        canvas.DrawBitmap(_noise, rect.Left, rect.Top, new SKSamplingOptions(SKFilterMode.Nearest));
    }

    private static SKBitmap CreateNoise(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        var random = new Random(20251205);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bitmap.SetPixel(
                    x,
                    y,
                    new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
            }
        }

        return bitmap;
    }
}
