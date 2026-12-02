namespace Kolvir;

/// <summary>
/// What an output reports about its colour reproduction: the bit depth, the colour space it is
/// presenting now, and the chromaticities of its primaries and white point.
/// </summary>
/// <remarks>
/// <para>
/// This is the part of <c>DXGI_OUTPUT_DESC1</c> that is descriptive rather than a luminance figure,
/// kept as its own section so a description that arrived can be read even when no present answer was
/// obtained. <see cref="IsKnown"/> is false when the output could not be described at all; reading a
/// member then throws rather than returning a plausible-looking zero.
/// </para>
/// <para>
/// <see cref="ColorSpace"/> is the colour space the output is currently in, not a list of the ones it
/// could present. The present answers are on <see cref="DisplayCapabilities.PresentSupport"/>, because
/// only a swap chain can answer them.
/// </para>
/// </remarks>
public sealed class DisplayColorDescription
{
    /// <summary>
    /// The description when the output could not be read. This is the default wherever a capability
    /// record is created without a description query.
    /// </summary>
    public static DisplayColorDescription Unknown { get; } = new();

    private readonly int? _bitsPerColor;
    private readonly DisplayColorSpace _colorSpace;
    private readonly DisplayChromaticity _redPrimary;
    private readonly DisplayChromaticity _greenPrimary;
    private readonly DisplayChromaticity _bluePrimary;
    private readonly DisplayChromaticity _whitePoint;

    private DisplayColorDescription()
    {
        _colorSpace = DisplayColorSpace.Unknown;
    }

    /// <summary>Creates the description an output reported.</summary>
    /// <param name="bitsPerColor">
    /// The number of bits per colour channel, or null when the platform reported none.
    /// </param>
    /// <param name="colorSpace">The colour space the output is presenting in.</param>
    /// <param name="redPrimary">The red primary, in CIE 1931 coordinates.</param>
    /// <param name="greenPrimary">The green primary, in CIE 1931 coordinates.</param>
    /// <param name="bluePrimary">The blue primary, in CIE 1931 coordinates.</param>
    /// <param name="whitePoint">The white point, in CIE 1931 coordinates.</param>
    public DisplayColorDescription(
        int? bitsPerColor,
        DisplayColorSpace colorSpace,
        DisplayChromaticity redPrimary,
        DisplayChromaticity greenPrimary,
        DisplayChromaticity bluePrimary,
        DisplayChromaticity whitePoint)
    {
        if (bitsPerColor is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitsPerColor),
                bitsPerColor,
                "A bit depth of zero is not a report; pass null when the platform gives none.");
        }

        _bitsPerColor = bitsPerColor;
        _colorSpace = colorSpace;
        _redPrimary = redPrimary;
        _greenPrimary = greenPrimary;
        _bluePrimary = bluePrimary;
        _whitePoint = whitePoint;
        IsKnown = true;
    }

    /// <summary>True when an output described itself, so the members below carry a report.</summary>
    public bool IsKnown { get; }

    /// <summary>
    /// The number of bits per colour channel, or null when the platform reported none.
    /// </summary>
    /// <remarks>
    /// Ten on an HDR display, eight on an ordinary one. It describes the output's current mode, not
    /// the format a swap chain will accept.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The description is unknown.</exception>
    public int? BitsPerColor => Known(_bitsPerColor);

    /// <summary>
    /// The colour space the output is currently presenting in, which may be a value
    /// <see cref="DisplayColorSpace"/> does not name.
    /// </summary>
    /// <exception cref="InvalidOperationException">The description is unknown.</exception>
    public DisplayColorSpace ColorSpace => Known(_colorSpace);

    /// <summary>The red primary, in CIE 1931 coordinates.</summary>
    /// <exception cref="InvalidOperationException">The description is unknown.</exception>
    public DisplayChromaticity RedPrimary => Known(_redPrimary);

    /// <summary>The green primary, in CIE 1931 coordinates.</summary>
    /// <exception cref="InvalidOperationException">The description is unknown.</exception>
    public DisplayChromaticity GreenPrimary => Known(_greenPrimary);

    /// <summary>The blue primary, in CIE 1931 coordinates.</summary>
    /// <exception cref="InvalidOperationException">The description is unknown.</exception>
    public DisplayChromaticity BluePrimary => Known(_bluePrimary);

    /// <summary>The white point, in CIE 1931 coordinates.</summary>
    /// <exception cref="InvalidOperationException">The description is unknown.</exception>
    public DisplayChromaticity WhitePoint => Known(_whitePoint);

    private T Known<T>(T value) => IsKnown
        ? value
        : throw new InvalidOperationException(
            "The display's colour description is unknown. Check DisplayColorDescription.IsKnown first.");
}
