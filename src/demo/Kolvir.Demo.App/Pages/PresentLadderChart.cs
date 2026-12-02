using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kolvir.Demo;

/// <summary>
/// The values the HDR page draws: solid patches at multiples of SDR white, and a band that crosses
/// white, all built in the working colour space rather than in sRGB codes.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not <c>SKColorF</c>.</b> A paint colour with no colour space of its own is sRGB, and Skia
/// converts it into whatever the destination is tagged with. On the half-float linear surface that
/// conversion decodes the value: <c>2.0</c> arrives as <c>((2.0 + 0.055) / 1.055)^2.4 = 4.95</c>
/// times white and <c>0.5</c> as <c>0.214</c>. That is a chart which says "2.5x" over a patch of about
/// eight times white, and it would make a broken present path look correct - the exact failure this
/// page exists to catch. Each value here is instead written into a one-pixel image <em>tagged with the
/// working space</em>, so <c>2.0</c> means two times the light the working surface calls white on every
/// surface it is drawn into, and the sRGB surface does what it should with it: clips at white.
/// </para>
/// <para>
/// <b>Why columns rather than gradient stops.</b> A two-stop gradient interpolates 8-bit codes, so its
/// top stop cannot be above white at all. The band is a strip of pixels, one column per step, built the
/// same way as the patches.
/// </para>
/// <para>
/// The images are immutable and built once, so a page that repaints does not rebuild them and the
/// present path pays nothing for this chart existing.
/// </para>
/// </remarks>
internal static class PresentLadderChart
{
    /// <summary>The multiples of SDR white the ladder shows, in order.</summary>
    public static readonly float[] Multiples = [0.5f, 1f, 1.5f, 2f, 2.5f];

    /// <summary>The light the band starts at, which is the lowest patch.</summary>
    public const float BandFrom = 0.5f;

    /// <summary>The light the band ends at, which is the highest patch.</summary>
    public const float BandTo = 2.5f;

    /// <summary>How many columns the band is built from: one per step, so a contour is visible.</summary>
    public const int BandSteps = 192;

    /// <summary>The mid-grey the small-text sample sits on, in the same linear units.</summary>
    public const float MidGrey = 0.18f;

    private const float Gap = 6f;

    /// <summary>Room kept between the patches and the band for the captions.</summary>
    public const float CaptionHeight = 16f;

    /// <summary>
    /// The pixel memory behind every image this chart hands out, pinned for the life of the process.
    /// </summary>
    /// <remarks>
    /// <b>These buffers are never released, and that is the fix for a real defect.</b> An image made from a
    /// pixmap may keep reading that memory instead of copying it, so unpinning the array when the image
    /// was made left it pointing at a buffer anything could reuse. The page drew the chart correctly until
    /// something else allocated over it - after one press of the present-path button, whose rebuild
    /// allocates a retained surface - and then the patches came out as saturated green, magenta and blue,
    /// which is half-float bytes read as 8-bit codes. A handful of kilobytes held for the process is the
    /// cheapest way to make that impossible.
    /// </remarks>
    private static readonly List<GCHandle> Pinned = [];

    private static readonly SKImage[] PatchImages = BuildPatches();

    private static readonly SKImage BandImage = BuildBand();

    /// <summary>Where patch <paramref name="index"/> lands inside <paramref name="area"/>.</summary>
    /// <param name="area">The chart's whole rectangle.</param>
    /// <param name="index">Which patch, in the order of <see cref="Multiples"/>.</param>
    public static SKRect PatchRect(SKRect area, int index)
    {
        float width = MathF.Max(1f, (area.Width - (Gap * (Multiples.Length - 1))) / Multiples.Length);
        float height = MathF.Min(width * 0.55f, area.Height * 0.28f);

        return SKRect.Create(area.Left + (index * (width + Gap)), area.Top, width, height);
    }

    /// <summary>Where the band lands inside <paramref name="area"/>.</summary>
    /// <param name="area">The chart's whole rectangle.</param>
    public static SKRect BandRect(SKRect area)
    {
        SKRect last = PatchRect(area, Multiples.Length - 1);

        // The captions sit between the patches and the band, in a gap of their own: drawn on the
        // patch edge they were clipped by it, and a caption nobody can read is not a label.
        float top = last.Bottom + CaptionHeight;
        float height = MathF.Min(28f, MathF.Max(8f, (area.Bottom - top) * 0.25f));

        return SKRect.Create(area.Left, top, area.Width, height);
    }

    /// <summary>Draws the five patches, each in the working space at its own multiple of white.</summary>
    /// <param name="canvas">The canvas to draw on.</param>
    /// <param name="area">The chart's whole rectangle.</param>
    public static void DrawPatches(SKCanvas canvas, SKRect area)
    {
        for (int index = 0; index < Multiples.Length; index++)
        {
            canvas.DrawImage(PatchImages[index], PatchRect(area, index), Sampling);
        }
    }

    /// <summary>Draws the band from half white to two and a half times white.</summary>
    /// <param name="canvas">The canvas to draw on.</param>
    /// <param name="area">The chart's whole rectangle.</param>
    public static void DrawBand(SKCanvas canvas, SKRect area) =>
        canvas.DrawImage(BandImage, BandRect(area), Sampling);

    /// <summary>Draws one solid swatch of <paramref name="multiple"/> times white.</summary>
    /// <param name="canvas">The canvas to draw on.</param>
    /// <param name="rect">Where to draw it.</param>
    /// <param name="multiple">The light, as a multiple of SDR white.</param>
    public static void DrawSwatch(SKCanvas canvas, SKRect rect, float multiple) =>
        canvas.DrawImage(Swatch(multiple), rect, Sampling);

    /// <summary>How many times white column <paramref name="index"/> of the band holds.</summary>
    /// <param name="index">The column, from zero to <see cref="BandSteps"/> - 1.</param>
    public static float BandValue(int index) => BandFrom + ((BandTo - BandFrom) * index / (BandSteps - 1f));

    private static SKSamplingOptions Sampling => new(SKFilterMode.Nearest, SKMipmapMode.None);

    private static SKImage[] BuildPatches()
    {
        var images = new SKImage[Multiples.Length];

        for (int index = 0; index < Multiples.Length; index++)
        {
            images[index] = Swatch(Multiples[index]);
        }

        return images;
    }

    private static SKImage BuildBand()
    {
        var bytes = new byte[BandSteps * WorkingColorSpace.BytesPerPixel];

        for (int column = 0; column < BandSteps; column++)
        {
            WriteGrey(bytes.AsSpan(column * WorkingColorSpace.BytesPerPixel), BandValue(column));
        }

        return FromBytes(bytes, BandSteps);
    }

    private static SKImage Swatch(float multiple)
    {
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];
        WriteGrey(bytes, multiple);

        return FromBytes(bytes, 1);
    }

    private static void WriteGrey(Span<byte> pixel, float multiple)
    {
        // The working surface holds sRGB-encoded values, so a multiple of white is encoded on the way in:
        // half a white is 188 in that encoding, not 0.5. Above 1.0 the encoding extends rather than
        // clamping, which is what lets the same writer carry the headroom the band is about.
        var encoded = (float)Srgb.Encode(multiple);

        for (int channel = 0; channel < 3; channel++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(pixel[(channel * 2)..], (Half)encoded);
        }

        BinaryPrimitives.WriteHalfLittleEndian(pixel[6..], (Half)1f);
    }

    private static SKImage FromBytes(byte[] bytes, int width)
    {
        GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        Pinned.Add(handle);

        var info = new SKImageInfo(width, 1, SKColorType.RgbaF16, SKAlphaType.Premul, WorkingColorSpace.ExtendedColorSpace);
        using SKPixmap pixmap = new(info, handle.AddrOfPinnedObject(), width * WorkingColorSpace.BytesPerPixel);

        return SKImage.FromPixels(pixmap);
    }
}
