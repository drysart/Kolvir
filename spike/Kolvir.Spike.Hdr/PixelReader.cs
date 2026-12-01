using System.Runtime.InteropServices;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Reads a surface back into raw samples and decodes them to linear sRGB with 1.0 = SDR white, which
/// is the unit every table in the report is in.
/// </summary>
/// <remarks>
/// The decode is deliberately explicit per pipeline rather than "whatever Skia's transform does",
/// because the interesting question is exactly what each pipeline stores when a control paints an
/// ordinary <see cref="SKColor"/>, and a documented decode is what lets a reader recheck a number.
/// <see cref="CapabilityProbe"/> prints the stored sample next to the decode so the two can be
/// compared.
/// </remarks>
internal static class PixelReader
{
    /// <summary>Reads the surface's pixels at its own colour type and colour space: a copy, not a convert.</summary>
    internal static SKBitmap ReadRaw(Pipeline pipeline, SKSurface surface)
    {
        using var image = surface.Snapshot();
        var info = pipeline.Info(image.Width, image.Height);
        var bitmap = new SKBitmap(info);

        if (!image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
        {
            bitmap.Dispose();
            throw new InvalidOperationException($"ReadPixels refused for {pipeline.Name}");
        }

        return bitmap;
    }

    /// <summary>The raw 32-bit word of a 1010102 pixel.</summary>
    internal static uint Word1010102(SKBitmap bitmap, int x, int y)
    {
        unsafe
        {
            return *(uint*)((byte*)bitmap.GetPixels() + (y * bitmap.RowBytes) + (x * 4));
        }
    }

    /// <summary>The raw four half-floats of an F16 pixel.</summary>
    internal static ushort[] Halves(SKBitmap bitmap, int x, int y)
    {
        var halves = new ushort[4];

        unsafe
        {
            ushort* source = (ushort*)((byte*)bitmap.GetPixels() + (y * bitmap.RowBytes) + (x * 8));

            for (var index = 0; index < 4; index++)
            {
                halves[index] = source[index];
            }
        }

        return halves;
    }

    /// <summary>
    /// The five bit fields of an RGBA1010102 word.
    /// </summary>
    /// <remarks>
    /// Skia's <c>kRGBA_1010102_SkColorType</c> packs the channels little-endian into a uint32. The
    /// field order is not documented in the C# surface, so <see cref="CapabilityProbe"/> draws pure
    /// red, green, blue and white and prints the words; the layout used here is the one those
    /// readings confirm.
    /// </remarks>
    internal static (int R, int G, int B, int A) Unpack1010102(uint word) =>
        ((int)(word & 0x3FFu), (int)((word >> 10) & 0x3FFu), (int)((word >> 20) & 0x3FFu), (int)((word >> 30) & 0x3u));

    /// <summary>Reads one pixel's raw samples, as decimals, for the probe's transcript.</summary>
    internal static string DescribeRaw(Pipeline pipeline, SKBitmap bitmap, int x, int y)
    {
        if (pipeline.ColorType == SKColorType.Rgba1010102)
        {
            uint word = Word1010102(bitmap, x, y);
            var (r, g, b, a) = Unpack1010102(word);
            return $"word 0x{word:X8}  r={r} g={g} b={b} a={a}";
        }

        if (pipeline.ColorType == SKColorType.RgbaF16)
        {
            var halves = Halves(bitmap, x, y);
            return $"halves r={ColorMath.HalfToDouble(halves[0]):F6} g={ColorMath.HalfToDouble(halves[1]):F6} "
                + $"b={ColorMath.HalfToDouble(halves[2]):F6} a={ColorMath.HalfToDouble(halves[3]):F6}";
        }

        var color = bitmap.GetPixel(x, y);
        return $"bgra {color.Blue} {color.Green} {color.Red} {color.Alpha}";
    }

    /// <summary>
    /// Decodes one pixel to linear sRGB where 1.0 is SDR white. Each pipeline's branch is the
    /// documented conversion the report names; see <see cref="PipelineCodec"/> for the reasoning.
    /// </summary>
    internal static (double R, double G, double B) Linear(Pipeline pipeline, SKBitmap bitmap, int x, int y)
    {
        if (pipeline.ColorType == SKColorType.Rgba1010102)
        {
            var (r, g, b, _) = Unpack1010102(Word1010102(bitmap, x, y));

            // PQ on the 10000-nit scale, then Rec.2020 to sRGB. SDR white is 203 nits, so the
            // divisor turns the standard's scale into multiples of SDR white.
            double scale = ColorMath.Hdr10SdrWhiteNits / 10000.0;
            double lr = ColorMath.PqToLinearRelativeTo10000Nits(r / 1023.0) / scale;
            double lg = ColorMath.PqToLinearRelativeTo10000Nits(g / 1023.0) / scale;
            double lb = ColorMath.PqToLinearRelativeTo10000Nits(b / 1023.0) / scale;
            return ColorMath.Rec2020ToSrgbLinear(lr, lg, lb);
        }

        if (pipeline.ColorType == SKColorType.RgbaF16)
        {
            var halves = Halves(bitmap, x, y);
            double r = ColorMath.HalfToDouble(halves[0]);
            double g = ColorMath.HalfToDouble(halves[1]);
            double b = ColorMath.HalfToDouble(halves[2]);

            return pipeline.ColorSpace is null
                // Untagged F16: Skia applies no colour management at all, so the stored number is
                // the sRGB-encoded value a control wrote, in float form. Undoing sRGB recovers the
                // light; anything above 1.0 is the extended range this pipeline exists to carry.
                ? (ColorMath.SrgbToLinearStrict(r), ColorMath.SrgbToLinearStrict(g), ColorMath.SrgbToLinearStrict(b))
                // Tagged linear Rec.2020: the stored number is already light.
                : ColorMath.Rec2020ToSrgbLinear(r, g, b);
        }

        var color = bitmap.GetPixel(x, y);
        return (
            ColorMath.SrgbToLinear(color.Red / 255.0),
            ColorMath.SrgbToLinear(color.Green / 255.0),
            ColorMath.SrgbToLinear(color.Blue / 255.0));
    }

    /// <summary>
    /// Converts a whole surface to an 8-bit sRGB bitmap by the one documented conversion: decode to
    /// linear sRGB with 1.0 = SDR white, then sRGB-encode, clamp and round. No dithering.
    /// </summary>
    internal static SKBitmap ToSrgb8(Pipeline pipeline, SKSurface surface) =>
        ToSrgb8(pipeline, surface, ToneMap.Clamp);

    /// <summary>
    /// The same conversion with a tone map in front of the clamp, which is how the HDR scene becomes
    /// viewable as a PNG. <see cref="ToneMap.Clamp"/> is the identity for everything at or below 1.0.
    /// </summary>
    internal static SKBitmap ToSrgb8(Pipeline pipeline, SKSurface surface, ToneMap toneMap)
    {
        using var raw = ReadRaw(pipeline, surface);
        var output = new SKBitmap(new SKImageInfo(raw.Width, raw.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));

        if (pipeline.ColorType == SKColorType.Bgra8888 && toneMap == ToneMap.Clamp)
        {
            // P0 is already the destination format, and "as-is" is the documented rule for it: a
            // byte-for-byte copy, with no colour management anywhere in the path.
            unsafe
            {
                IntPtr from = raw.GetPixels();
                IntPtr to = output.GetPixels();
                int bytes = Math.Min(raw.RowBytes, output.RowBytes);

                for (var y = 0; y < raw.Height; y++)
                {
                    Buffer.MemoryCopy(
                        (byte*)from + (y * raw.RowBytes),
                        (byte*)to + (y * output.RowBytes),
                        bytes,
                        bytes);
                }
            }

            return output;
        }

        IntPtr source = raw.GetPixels();
        IntPtr destination = output.GetPixels();
        int stride = pipeline.BytesPerPixel;

        unsafe
        {
            for (var y = 0; y < raw.Height; y++)
            {
                byte* row = (byte*)source + (y * raw.RowBytes);
                byte* outRow = (byte*)destination + (y * output.RowBytes);

                for (var x = 0; x < raw.Width; x++)
                {
                    byte* pixel = row + (x * stride);
                    var (r, g, b) = Decode(pipeline, pixel);

                    if (toneMap == ToneMap.Reinhard)
                    {
                        r = Reinhard(r);
                        g = Reinhard(g);
                        b = Reinhard(b);
                    }

                    // BGRA8888 on a little-endian machine, and opaque: alpha is written as 255.
                    outRow[(x * 4) + 0] = ColorMath.ToByte(b);
                    outRow[(x * 4) + 1] = ColorMath.ToByte(g);
                    outRow[(x * 4) + 2] = ColorMath.ToByte(r);
                    outRow[(x * 4) + 3] = 255;
                }
            }
        }

        return output;
    }

    /// <summary>
    /// The tone map used for the HDR scene's PNGs: Reinhard, <c>L / (1 + L)</c>, applied to linear
    /// light per channel and then sRGB-encoded. It is stated here because a tone map is a choice, and
    /// two different operators would produce two different pictures from the same numbers.
    /// </summary>
    internal static double Reinhard(double linear) => linear / (1.0 + linear);

    /// <summary>Decodes one raw pixel to linear sRGB with 1.0 = SDR white.</summary>
    private static unsafe (double R, double G, double B) Decode(Pipeline pipeline, byte* pixel)
    {
        if (pipeline.ColorType == SKColorType.Rgba1010102)
        {
            var (pr, pg, pb, _) = Unpack1010102(*(uint*)pixel);
            double scale = ColorMath.Hdr10SdrWhiteNits / 10000.0;
            return ColorMath.Rec2020ToSrgbLinear(
                ColorMath.PqToLinearRelativeTo10000Nits(pr / 1023.0) / scale,
                ColorMath.PqToLinearRelativeTo10000Nits(pg / 1023.0) / scale,
                ColorMath.PqToLinearRelativeTo10000Nits(pb / 1023.0) / scale);
        }

        if (pipeline.ColorType == SKColorType.RgbaF16)
        {
            ushort* halves = (ushort*)pixel;
            double hr = ColorMath.HalfToDouble(halves[0]);
            double hg = ColorMath.HalfToDouble(halves[1]);
            double hb = ColorMath.HalfToDouble(halves[2]);

            return pipeline.ColorSpace is null
                ? (ColorMath.SrgbToLinearStrict(hr), ColorMath.SrgbToLinearStrict(hg), ColorMath.SrgbToLinearStrict(hb))
                : ColorMath.Rec2020ToSrgbLinear(hr, hg, hb);
        }

        byte* bgra = pixel;
        return (
            ColorMath.SrgbToLinear(bgra[2] / 255.0),
            ColorMath.SrgbToLinear(bgra[1] / 255.0),
            ColorMath.SrgbToLinear(bgra[0] / 255.0));
    }
}

/// <summary>Which operator turns linear light into a displayable 8-bit value.</summary>
internal enum ToneMap
{
    /// <summary>Clamp at 1.0: what an SDR screen does with anything brighter than white.</summary>
    Clamp,

    /// <summary>Reinhard, <c>L / (1 + L)</c>.</summary>
    Reinhard,
}

/// <summary>Notes on how each pipeline's stored sample is turned back into light.</summary>
internal static class PipelineCodec
{
    public const string P0 = "as-is: 8-bit BGRA, no conversion.";

    public const string P1 =
        "code/1023 -> PQ EOTF -> linear on the 10000-nit scale, divided by 203 nits (SDR white) "
        + "-> Rec.2020 to sRGB matrix -> sRGB OETF, clamp, round.";

    public const string P2 =
        "half -> linear Rec.2020 -> Rec.2020 to sRGB matrix -> sRGB OETF, clamp, round.";

    public const string P3 =
        "half -> sRGB EOTF (untagged F16 stores the encoded value a control wrote) -> sRGB OETF, "
        + "clamp, round.";
}
