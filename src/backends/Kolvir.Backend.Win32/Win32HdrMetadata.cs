namespace Kolvir.Backend.Win32;

/// <summary>
/// The static HDR10 metadata the PQ rung presents with, built from what the display reported.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is invented.</b> The two luminance figures are the display's own advertised minimum and
/// peak, read by stage 1's capability query; the primaries are Rec.2020's, because that is the
/// container the chain presents in and therefore the space the content is mastered in. When the
/// display reported no luminance there is no block: <see cref="For"/> answers null and the ladder does
/// not take the rung at all, because a metadata block is the compositor's clipping model and a made-up
/// one describes a panel that is not on the desk.
/// </para>
/// <para>
/// <b>The content-light fields are an enforced bound.</b> Nothing here measures the frame's average
/// brightness, so <c>MaxContentLightLevel</c> and <c>MaxFrameAverageLightLevel</c> are set to the same
/// peak the tone map compresses to. That is a truthful upper bound rather than a statistic - after the
/// shoulder, no pixel can exceed it - and an upper bound is the safe direction for a consumer of the
/// block: it can only tone map a little early, never clip.
/// </para>
/// </remarks>
internal static class Win32HdrMetadata
{
    /// <summary>Rec.2020's red primary in units of 1/50000: x.</summary>
    internal const ushort Rec2020RedX = 35400;

    /// <summary>Rec.2020's red primary in units of 1/50000: y.</summary>
    internal const ushort Rec2020RedY = 14600;

    /// <summary>Rec.2020's green primary in units of 1/50000: x.</summary>
    internal const ushort Rec2020GreenX = 8500;

    /// <summary>Rec.2020's green primary in units of 1/50000: y.</summary>
    internal const ushort Rec2020GreenY = 39850;

    /// <summary>Rec.2020's blue primary in units of 1/50000: x.</summary>
    internal const ushort Rec2020BlueX = 6550;

    /// <summary>Rec.2020's blue primary in units of 1/50000: y.</summary>
    internal const ushort Rec2020BlueY = 2300;

    /// <summary>D65, Rec.2020's white point, in units of 1/50000: x.</summary>
    internal const ushort WhitePointX = 15635;

    /// <summary>D65, Rec.2020's white point, in units of 1/50000: y.</summary>
    internal const ushort WhitePointY = 16450;

    /// <summary>
    /// The metadata block for a display's reported luminance, or null when it reported none.
    /// </summary>
    /// <param name="luminance">What the display reported about its brightness.</param>
    internal static D3D12.DxgiHdrMetadataHdr10? For(DisplayLuminance luminance)
    {
        ArgumentNullException.ThrowIfNull(luminance);

        if (!luminance.IsKnown)
        {
            return null;
        }

        double min = luminance.MinLuminanceNits;
        double max = luminance.MaxLuminanceNits;

        if (!double.IsFinite(min) || !double.IsFinite(max) || min < 0 || max < 0 || max < min)
        {
            return null;
        }

        return new D3D12.DxgiHdrMetadataHdr10
        {
            RedPrimaryX = Rec2020RedX,
            RedPrimaryY = Rec2020RedY,
            GreenPrimaryX = Rec2020GreenX,
            GreenPrimaryY = Rec2020GreenY,
            BluePrimaryX = Rec2020BlueX,
            BluePrimaryY = Rec2020BlueY,
            WhitePointX = WhitePointX,
            WhitePointY = WhitePointY,
            MaxMasteringLuminance = (uint)Math.Round(max),
            MinMasteringLuminance = (uint)Math.Round(min),
            MaxContentLightLevel = (ushort)Math.Clamp(Math.Round(max), 0, ushort.MaxValue),
            MaxFrameAverageLightLevel = (ushort)Math.Clamp(Math.Round(max), 0, ushort.MaxValue),
        };
    }
}
