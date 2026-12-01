using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>The four working spaces under evaluation.</summary>
internal enum PipelineId
{
    /// <summary>Today's baseline: 8-bit BGRA with no colour space.</summary>
    P0,

    /// <summary>10-bit RGB with 2-bit alpha, PQ transfer, Rec.2020 primaries, tagged.</summary>
    P1,

    /// <summary>Half-float RGBA, linear transfer, Rec.2020 primaries, tagged.</summary>
    P2,

    /// <summary>Half-float RGBA, no colour space: Kolvir's own extended encoding.</summary>
    P3,
}

/// <summary>One candidate surface description: what it is, and how to make one.</summary>
internal sealed record Pipeline(
    PipelineId Id,
    string Name,
    SKColorType ColorType,
    SKColorSpace? ColorSpace,
    int BytesPerPixel,
    string Tag)
{
    /// <summary>The image info a raster surface for this pipeline is created from.</summary>
    public SKImageInfo Info(int width, int height) =>
        new(width, height, ColorType, SKAlphaType.Premul, ColorSpace);

    public override string ToString() => $"{Id} ({Name})";
}

/// <summary>
/// Builds the four candidates. This is the single switch the whole spike hangs off: set
/// <see cref="EnableP3"/> to false and every step that enumerates pipelines stops short of P3.
/// </summary>
internal static class Pipelines
{
    /// <summary>The one switch: whether the extended F16 pipeline is part of the run.</summary>
    internal static bool EnableP3 { get; set; } = true;

    /// <summary>Why a colour space could not be created, for the probe to report verbatim.</summary>
    internal static List<string> CreationFailures { get; } = [];

    internal static SKColorSpace? PqRec2020 { get; private set; }

    internal static SKColorSpace? LinearRec2020 { get; private set; }

    internal static SKColorSpace? SrgbLinear { get; private set; }

    private static bool _built;

    /// <summary>Builds the colour spaces once and answers the pipelines in order.</summary>
    internal static IReadOnlyList<Pipeline> Build()
    {
        if (!_built)
        {
            _built = true;
            PqRec2020 = TryCreate(SKColorSpaceTransferFn.Pq, SKColorSpaceXyz.Rec2020, "Pq()", "Rec2020()");
            LinearRec2020 = TryCreate(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Rec2020, "Linear()", "Rec2020()");
            SrgbLinear = TryCreate(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Srgb, "Linear()", "Srgb()");
        }

        Pipeline p0 = new(
            PipelineId.P0,
            "Bgra8888 / untagged",
            SKColorType.Bgra8888,
            null,
            4,
            "none (device space, sRGB assumed)");

        Pipeline p1 = new(
            PipelineId.P1,
            "Rgba1010102 / PQ / Rec.2020",
            SKColorType.Rgba1010102,
            PqRec2020,
            4,
            "PQ transfer, Rec.2020 primaries, tagged");

        Pipeline p2 = new(
            PipelineId.P2,
            "RgbaF16 / linear / Rec.2020",
            SKColorType.RgbaF16,
            LinearRec2020,
            8,
            "linear transfer, Rec.2020 primaries, tagged");

        Pipeline p3 = new(
            PipelineId.P3,
            "RgbaF16 / untagged",
            SKColorType.RgbaF16,
            null,
            8,
            "null colour space, our own extended encoding");

        return EnableP3 ? [p0, p1, p2, p3] : [p0, p1, p2];
    }

    internal static Pipeline Get(PipelineId id) => Build().First(pipeline => pipeline.Id == id);

    private static SKColorSpace? TryCreate(
        SKColorSpaceTransferFn transfer,
        SKColorSpaceXyz xyz,
        string transferName,
        string xyzName)
    {
        string what = $"{transferName}, {xyzName}";

        try
        {
            var space = SKColorSpace.CreateRgb(transfer, xyz);

            if (space is null)
            {
                CreationFailures.Add($"SKColorSpace.CreateRgb({what}) returned null");
            }

            return space;
        }
        catch (Exception exception)
        {
            CreationFailures.Add($"SKColorSpace.CreateRgb({what}) threw {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }
}
