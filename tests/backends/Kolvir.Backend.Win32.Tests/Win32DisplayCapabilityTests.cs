using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The pure half of the display capability query: the nits-to-multiple conversion, the sentinel-free
/// unknown states, and the output matcher - all of which must behave the same on a runner with no
/// display.
/// </summary>
/// <remarks>
/// Nothing here creates a window, a swap chain or an output. The one test that walks the real
/// enumeration uses conditions that cannot succeed for local factors (a null window and a display name
/// no machine has), so it proves the degradation path rather than depending on hardware.
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32DisplayCapabilityTests
{
    [TestMethod]
    public void NitsBecomeMultiplesOfAWhiteLevel()
    {
        Assert.AreEqual(203.0, DisplayLuminance.ReferenceWhiteNits, "BT.2408's HDR10 reference white is 203 nits");

        Assert.AreEqual(390.0 / 203.0, DisplayLuminance.ToMultiple(390, 203)!.Value, 1e-9);
        Assert.AreEqual(430.0 / 203.0, DisplayLuminance.ToMultiple(430, 203)!.Value, 1e-9);
        Assert.AreEqual(406.0, DisplayLuminance.ToNits(2.0, 203)!.Value, 1e-9, "two times 203 is 406 nits");

        double? ratio = DisplayLuminance.ToMultiple(390, 203);
        Assert.AreEqual(390.0, DisplayLuminance.ToNits(ratio, 203)!.Value, 1e-9, "the two conversions agree");
    }

    [TestMethod]
    public void AnUnknownLuminanceOrWhiteStaysUnknown()
    {
        Assert.IsNull(DisplayLuminance.ToMultiple(null, 203), "unknown nits");
        Assert.IsNull(DisplayLuminance.ToMultiple(390, null), "unknown white");
        Assert.IsNull(DisplayLuminance.ToMultiple(390, 0), "a zero white level cannot divide");
        Assert.IsNull(DisplayLuminance.ToMultiple(390, -1), "a negative white level is not a white level");
        Assert.IsNull(DisplayLuminance.ToMultiple(-1, 203), "negative luminance is not a measurement");
        Assert.IsNull(DisplayLuminance.ToMultiple(double.NaN, 203));
        Assert.IsNull(DisplayLuminance.ToMultiple(390, double.PositiveInfinity));

        Assert.IsNull(DisplayLuminance.ToNits(null, 203), "unknown multiple");
        Assert.IsNull(DisplayLuminance.ToNits(2.0, null), "unknown white");
        Assert.IsNull(DisplayLuminance.ToNits(2.0, 0), "a zero white level cannot multiply");
        Assert.IsNull(DisplayLuminance.ToNits(-1, 203), "a negative multiple is not a multiple");
        Assert.IsNull(DisplayLuminance.ToNits(double.NaN, 203));
    }

    [TestMethod]
    public void UnknownLuminanceRefusesToInventAPeak()
    {
        Assert.IsFalse(DisplayLuminance.Unknown.IsKnown);
        Assert.IsFalse(DisplayLuminance.Unknown.HasFullFrameInformation);
        Assert.IsNull(DisplayLuminance.Unknown.MaxLuminanceIn(203), "no ceiling, no multiple");
        Assert.IsNull(DisplayLuminance.Unknown.MaxFullFrameLuminanceIn(203));

        Assert.ThrowsExactly<InvalidOperationException>(
            () => DisplayLuminance.Unknown.MaxLuminanceNits,
            "reading a figure from an unknown report throws rather than returning zero");
        Assert.ThrowsExactly<InvalidOperationException>(
            () => DisplayLuminance.Unknown.MaxFullFrameLuminanceNits);
    }

    [TestMethod]
    public void EqualFullFrameAndPeakMeanNoInformation()
    {
        // Every display measured reported the two figures bit-identically, which is the driver
        // exposing no full-frame figure rather than a panel with no ABL. The query reports both and
        // must not turn their equality into a 1.00 ratio presented as a finding.
        var noData = new DisplayLuminance(0.0005, 390, 390);
        Assert.IsFalse(noData.HasFullFrameInformation);
        Assert.AreEqual(390.0, noData.MaxFullFrameLuminanceNits, "the reported figure is still exposed");
        Assert.AreEqual(390.0, noData.MaxLuminanceNits);

        var withData = new DisplayLuminance(0.0005, 390, 430);
        Assert.IsTrue(withData.HasFullFrameInformation);
        Assert.AreEqual(430.0, withData.MaxFullFrameLuminanceNits);
    }

    [TestMethod]
    public void ARecordThatWasNeverPopulatedReportsUnknownEverywhere()
    {
        Assert.IsFalse(DisplayCapabilities.Unknown.IsKnown);
        Assert.IsNull(DisplayCapabilities.Unknown.SdrWhiteLevelNits);
        Assert.IsNull(DisplayCapabilities.Unknown.MaxLuminanceInSdrWhite);
        Assert.IsNull(DisplayCapabilities.Unknown.MaxLuminanceInReferenceWhite);

        Assert.AreEqual(ColorSpaceSupport.Unknown, DisplayCapabilities.Unknown.PresentSupport.Srgb);
        Assert.AreEqual(ColorSpaceSupport.Unknown, DisplayCapabilities.Unknown.PresentSupport.ScRgb);
        Assert.AreEqual(ColorSpaceSupport.Unknown, DisplayCapabilities.Unknown.PresentSupport.Hdr10Pq);

        Assert.IsFalse(DisplayCapabilities.Unknown.Luminance.IsKnown);
        Assert.IsFalse(DisplayCapabilities.Unknown.Color.IsKnown);
        Assert.ThrowsExactly<InvalidOperationException>(() => DisplayCapabilities.Unknown.Color.ColorSpace);
    }

    [TestMethod]
    public void PresentSupportKeepsNotAskedDistinctFromRefused()
    {
        var support = new PresentColorSpaceSupport(
            ColorSpaceSupport.Supported,
            ColorSpaceSupport.Unsupported,
            ColorSpaceSupport.Unknown);

        Assert.AreEqual(ColorSpaceSupport.Supported, support.Srgb);
        Assert.AreEqual(ColorSpaceSupport.Unsupported, support.ScRgb);
        Assert.AreEqual(ColorSpaceSupport.Unknown, support.Hdr10Pq);

        Assert.AreNotEqual(ColorSpaceSupport.Unknown, support.ScRgb, "asked and refused is not unasked");
    }

    [TestMethod]
    public void ThePresentQueryAsksAboutZeroOneAndTwelveAndNeverTen()
    {
        // DXGI_COLOR_SPACE_TYPE: 0 is sRGB, 1 is scRGB (RGB_FULL_G10_NONE_P709), 12 is HDR10 PQ.
        // Ten is YCBCR_STUDIO_G22_LEFT_P2020 - a video format, not scRGB. The HDR spike asked 10,
        // read its refusal as scRGB being unsupported, and never made the real scRGB query. These
        // assertions pin the numbers by name, so the same mistake cannot recur silently.
        Assert.AreEqual(0, D3D12.ColorSpaceRgbFullG22NoneP709);
        Assert.AreEqual(1, D3D12.ColorSpaceRgbFullG10NoneP709, "scRGB is colour space 1");
        Assert.AreEqual(12, D3D12.ColorSpaceRgbFullG2084NoneP2020);

        Assert.AreEqual(0, (int)DisplayColorSpace.RgbFullG22NoneP709);
        Assert.AreEqual(1, (int)DisplayColorSpace.RgbFullG10NoneP709, "the core enum must agree with DXGI");
        Assert.AreEqual(10, (int)DisplayColorSpace.YcbcrStudioG22LeftP2020, "ten is YCbCr P2020, not scRGB");
        Assert.AreEqual(12, (int)DisplayColorSpace.RgbFullG2084NoneP2020);

        var asked = Win32DisplayCapabilities.PresentColorSpaces.ToArray();
        CollectionAssert.AreEqual(new[] { 0, 1, 12 }, asked, "the query asks about 0, 1 and 12");
        Assert.IsFalse(asked.Contains(10), "10 is a YCbCr format and must not be asked as scRGB");
    }

    [TestMethod]
    public void AKnownRecordExposesBothWhiteConventions()
    {
        // Both multiples come from the same peak but different whites: the path's SDR white level and
        // BT.2408's 203-nit reference. A caller must be able to tell them apart.
        var capabilities = new DisplayCapabilities(
            new PresentColorSpaceSupport(
                ColorSpaceSupport.Supported,
                ColorSpaceSupport.Unsupported,
                ColorSpaceSupport.Supported),
            new DisplayLuminance(0.0005, 390, 390),
            new DisplayColorDescription(
                10,
                DisplayColorSpace.RgbFullG2084NoneP2020,
                new DisplayChromaticity(0.68, 0.32),
                new DisplayChromaticity(0.265, 0.69),
                new DisplayChromaticity(0.15, 0.06),
                new DisplayChromaticity(0.3127, 0.3290)),
            sdrWhiteLevelNits: 204);

        Assert.IsTrue(capabilities.IsKnown);
        Assert.IsTrue(capabilities.Luminance.IsKnown);
        Assert.IsTrue(capabilities.Color.IsKnown);
        Assert.AreEqual(390.0 / 204.0, capabilities.MaxLuminanceInSdrWhite!.Value, 1e-9);
        Assert.AreEqual(390.0 / 203.0, capabilities.MaxLuminanceInReferenceWhite!.Value, 1e-9);
        Assert.AreEqual(204.0, capabilities.SdrWhiteLevelNits!.Value);
        Assert.AreEqual(10, capabilities.Color.BitsPerColor);
        Assert.AreEqual(DisplayColorSpace.RgbFullG2084NoneP2020, capabilities.Color.ColorSpace);
        Assert.AreEqual(ColorSpaceSupport.Supported, capabilities.PresentSupport.Hdr10Pq);
    }

    [TestMethod]
    public void AnOutputMatchesByDeviceNameAndDesktopRectangle()
    {
        var output = new D3D12.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var display = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };

        Assert.IsTrue(Win32DisplayCapabilities.MatchesOutput("\\\\.\\DISPLAY1", true, output, "\\\\.\\DISPLAY1", display));
        Assert.IsFalse(
            Win32DisplayCapabilities.MatchesOutput("\\\\.\\DISPLAY2", true, output, "\\\\.\\DISPLAY1", display),
            "a different name is a different output");
        Assert.IsFalse(
            Win32DisplayCapabilities.MatchesOutput("\\\\.\\DISPLAY1", false, output, "\\\\.\\DISPLAY1", display),
            "a detached output is not the window's display");

        var otherOutput = new D3D12.RECT { Left = 1920, Top = 0, Right = 3840, Bottom = 1080 };
        Assert.IsFalse(
            Win32DisplayCapabilities.MatchesOutput("\\\\.\\DISPLAY1", true, otherOutput, "\\\\.\\DISPLAY1", display),
            "the coordinates confirm the output even when the name agrees");

        Assert.IsTrue(
            Win32DisplayCapabilities.MatchesOutput(
                "\\\\.\\DISPLAY1",
                true,
                output,
                "\\\\.\\DISPLAY1",
                default),
            "a name-only match falls back to the name");
    }

    [TestMethod]
    public void AWindowWithNoDisplayOrAnUnknownNameReportsUnknown()
    {
        // No window and no chain: the path a headless runner takes. It must answer unknown rather
        // than throwing or inventing a display.
        Assert.IsFalse(Win32DisplayCapabilities.Query(IntPtr.Zero, IntPtr.Zero).IsKnown);

        // A name no machine has: the enumeration runs, matches nothing and reports unknown. This is
        // the same conclusion on a machine with displays and on one without.
        var capabilities = Win32DisplayCapabilities.Query(
            "\\\\.\\DISPLAY999",
            new NativeMethods.RECT { Left = 0, Top = 0, Right = 64, Bottom = 64 },
            IntPtr.Zero);

        Assert.IsFalse(capabilities.IsKnown);
        Assert.IsFalse(capabilities.Luminance.IsKnown);
        Assert.IsFalse(capabilities.Color.IsKnown);
        Assert.IsNull(capabilities.SdrWhiteLevelNits);
    }
}
