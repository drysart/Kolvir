using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Kolvir.Backend.Win32.HdrDiagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The present ladder's rule, its settle window, the PQ encode and the metadata it advertises - all
/// pinned as pure logic, because a rung is decided by arithmetic and answers rather than by a driver.
/// </summary>
/// <remarks>
/// <para>
/// The two tests that need a real output - the chain's format surviving a resize, and the diagnostic's
/// behaviour on a machine with nothing to report - degrade rather than skip: a machine with no device
/// answers <see cref="Assert.Inconclusive(string)"/> with the step that refused, and the report is
/// asserted to be a report whether or not there is a display, because "no display" is one of the
/// answers it has to give.
/// </para>
/// <para>
/// Nothing here is allowed to be evidence about HDR hardware: this machine's only adapter is WARP,
/// whose colour-space answers describe the software rasteriser rather than a panel.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32PresentLadderTests
{
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static extern int DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessageW(out NativeMethods.MSG message, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll", EntryPoint = "TranslateMessage")]
    private static extern bool TranslateMessage(ref NativeMethods.MSG message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessageW(ref NativeMethods.MSG message);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private static readonly PresentColorSpaceSupport AllSupported = new(
        ColorSpaceSupport.Supported,
        ColorSpaceSupport.Supported,
        ColorSpaceSupport.Supported);
    private static readonly PresentColorSpaceSupport NoneSupported = new(
        ColorSpaceSupport.Unsupported,
        ColorSpaceSupport.Unsupported,
        ColorSpaceSupport.Unsupported);

    /// <summary>The QD-OLED G8's figures: 390 nits peak against a 204-nit path white.</summary>
    private static readonly DisplayLuminance Panel = new(0.0005, 390, 430);

    private const double White = 204;

    private static PresentNegotiation Choose(
        PresentColorSpaceSupport support,
        DisplayLuminance? luminance = null,
        double? white = White,
        Func<PresentChainFormat, bool>? canUseFormat = null,
        PresentRung? forced = null,
        bool pathIsHdr = true,
        HdrPreference preference = HdrPreference.Auto) =>
        Win32PresentLadder.Choose(
            support,
            pathIsHdr,
            luminance ?? Panel,
            white,
            canUseFormat ?? (_ => true),
            forced,
            preference);

    private static PresentRefusal RefusalFor(PresentNegotiation negotiation, PresentRung rung)
    {
        foreach (var rejection in negotiation.Rejections)
        {
            if (rejection.Rung == rung)
            {
                return rejection.Refusal;
            }
        }

        Assert.Fail($"{rung} was not refused at all");
        return default;
    }

    [TestMethod]
    public void TheLadderIsTriedTopDownAndTheBestAnswerWins()
    {
        var best = Choose(AllSupported);

        Assert.AreEqual(PresentRung.ScRgb, best.Rung, "a chain that presents scRGB gets scRGB, not PQ");
        Assert.AreEqual(PresentChainFormat.Rgba16Float, best.Format);
        Assert.AreEqual(DisplayColorSpace.RgbFullG10NoneP709, best.ColorSpace);
        Assert.AreEqual(0, best.Rejections.Count, "nothing was dropped above the top rung");

        var second = Choose(new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Supported));

        Assert.AreEqual(PresentRung.Hdr10Pq, second.Rung, "PQ is the next best answer, not a worse one than SDR");
        Assert.AreEqual(PresentRefusal.SupportRefused, RefusalFor(second, PresentRung.ScRgb));

        var third = Choose(NoneSupported);

        Assert.AreEqual(PresentRung.Sdr, third.Rung, "with nothing above it, the ladder lands on SDR");
        Assert.AreEqual(PresentChainFormat.Bgra8Unorm, third.Format);
        Assert.AreEqual(DisplayColorSpace.RgbFullG22NoneP709, third.ColorSpace);
    }

    [TestMethod]
    public void AnAnswerNobodyGaveIsNotAnAnswer()
    {
        // A chain that was never asked must not be read as presentable. The two refusals stay
        // distinct, because a report has to be able to say which happened.
        var unasked = Choose(new PresentColorSpaceSupport(
            ColorSpaceSupport.Unknown,
            ColorSpaceSupport.Unknown,
            ColorSpaceSupport.Unknown));

        Assert.AreEqual(PresentRung.Sdr, unasked.Rung, "unknown support does not earn a rung");
        Assert.AreEqual(PresentRefusal.SupportUnknown, RefusalFor(unasked, PresentRung.ScRgb));
        Assert.AreEqual(PresentRefusal.SupportUnknown, RefusalFor(unasked, PresentRung.Hdr10Pq));
        Assert.AreNotEqual(PresentRefusal.SupportRefused, RefusalFor(unasked, PresentRung.Hdr10Pq));

        // One unknown answer drops only its own rung: PQ is still presentable when the chain said so.
        var mixed = Choose(new PresentColorSpaceSupport(
            ColorSpaceSupport.Supported,
            ColorSpaceSupport.Unknown,
            ColorSpaceSupport.Supported));

        Assert.AreEqual(PresentRung.Hdr10Pq, mixed.Rung);
        Assert.AreEqual(PresentRefusal.SupportUnknown, RefusalFor(mixed, PresentRung.ScRgb));
    }

    [TestMethod]
    public void ThePqRungNeedsEveryFigureItAdvertises()
    {
        // scRGB refused, so PQ is the next rung: this is the arrangement the gates are measured on.
        var pqOnly = new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Supported);

        var noLuminance = Choose(pqOnly, DisplayLuminance.Unknown);

        Assert.AreEqual(PresentRung.Sdr, noLuminance.Rung, "PQ without a reported peak advertises nothing it can back up");
        Assert.AreEqual(PresentRefusal.LuminanceUnknown, RefusalFor(noLuminance, PresentRung.Hdr10Pq));

        // A peak of zero is not a peak. A software rasteriser answers 0-0 through GetDesc1, which is
        // "no information" wearing a number: taking it would advertise a zero-nit ceiling and fit a
        // tone map against it.
        var zeroPeak = Choose(pqOnly, new DisplayLuminance(0, 0, 0));

        Assert.AreEqual(PresentRung.Sdr, zeroPeak.Rung, "a zero-nit peak is treated as nothing reported");
        Assert.AreEqual(PresentRefusal.LuminanceUnknown, RefusalFor(zeroPeak, PresentRung.Hdr10Pq));

        // The path's white is what places SDR white in an absolute encoding; without it the rung has
        // no number to put there.
        foreach (double? white in (double?[])[null, 0, -1, double.NaN, double.PositiveInfinity])
        {
            var noWhite = Choose(pqOnly, white: white);

            Assert.AreEqual(PresentRung.Sdr, noWhite.Rung, $"a white level of {white} is not a white level");
            Assert.AreEqual(PresentRefusal.SdrWhiteUnknown, RefusalFor(noWhite, PresentRung.Hdr10Pq));
        }

        // scRGB needs the path's white level - its 1.0 is 80 nits, so the working space has to be scaled
        // into those units - but it needs no reported peak, which is why it sits above PQ on the ladder.
        var scRgbWithoutPeak = Choose(AllSupported, DisplayLuminance.Unknown);

        Assert.AreEqual(PresentRung.ScRgb, scRgbWithoutPeak.Rung, "scRGB needs the path's white, not a reported peak");

        // Without that white level there is no scale to apply, and handing the chain working-space
        // values is what presents at 39% of desktop white.
        var scRgbWithoutWhite = Choose(AllSupported, DisplayLuminance.Unknown, white: null);

        Assert.AreEqual(PresentRung.Sdr, scRgbWithoutWhite.Rung);
        Assert.AreEqual(PresentRefusal.SdrWhiteUnknown, RefusalFor(scRgbWithoutWhite, PresentRung.ScRgb));
    }

    [TestMethod]
    public void AFormatTheChainRefusesDropsOnlyItsOwnRung()
    {
        var noFloat = Choose(AllSupported, canUseFormat: format => format != PresentChainFormat.Rgba16Float);

        Assert.AreEqual(PresentRung.Hdr10Pq, noFloat.Rung, "a chain that will not allocate half floats still has the 10-bit rung");
        Assert.AreEqual(PresentRefusal.FormatRefused, RefusalFor(noFloat, PresentRung.ScRgb));

        var eightBitOnly = Choose(AllSupported, canUseFormat: format => format == PresentChainFormat.Bgra8Unorm);

        Assert.AreEqual(PresentRung.Sdr, eightBitOnly.Rung);
        Assert.AreEqual(PresentRefusal.FormatRefused, RefusalFor(eightBitOnly, PresentRung.ScRgb));
        Assert.AreEqual(PresentRefusal.FormatRefused, RefusalFor(eightBitOnly, PresentRung.Hdr10Pq));
    }

    [TestMethod]
    public void TheFormatAndTheColourSpaceTravelTogether()
    {
        // The table the whole layer turns on. A float chain tagged gamma 2.2 is washed out and an
        // 8-bit chain tagged scRGB is clipped, so neither half may be chosen without the other.
        var specs = PresentRungSpecs.All.ToArray();

        CollectionAssert.AreEqual(
            new[] { PresentRung.ScRgb, PresentRung.Hdr10Pq, PresentRung.Sdr },
            specs.Select(spec => spec.Rung).ToArray(),
            "the ladder is ordered best first");

        Assert.AreEqual(PresentChainFormat.Rgba16Float, specs[0].Format);
        Assert.AreEqual(10, specs[0].Format.DxgiFormat(), "DXGI_FORMAT_R16G16B16A16_FLOAT");
        Assert.AreEqual(1, (int)specs[0].ColorSpace, "scRGB is colour space 1, never 10");
        Assert.AreEqual(8, specs[0].Format.BytesPerPixel());

        Assert.AreEqual(PresentChainFormat.Rgb10a2Unorm, specs[1].Format);
        Assert.AreEqual(24, specs[1].Format.DxgiFormat(), "DXGI_FORMAT_R10G10B10A2_UNORM");
        Assert.AreEqual(12, (int)specs[1].ColorSpace, "HDR10 PQ is colour space 12");
        Assert.AreEqual(4, specs[1].Format.BytesPerPixel());

        Assert.AreEqual(PresentChainFormat.Bgra8Unorm, specs[2].Format);
        Assert.AreEqual(87, specs[2].Format.DxgiFormat(), "DXGI_FORMAT_B8G8R8A8_UNORM");
        Assert.AreEqual(0, (int)specs[2].ColorSpace, "ordinary sRGB is colour space 0");
        Assert.AreEqual(4, specs[2].Format.BytesPerPixel());

        Assert.AreNotEqual(10, (int)specs[0].ColorSpace, "10 is YCBCR_STUDIO_G22_LEFT_P2020, a video format");

        // Every rung's own answer selects exactly that rung's pairing.
        foreach (var spec in specs)
        {
            var support = spec.Rung switch
            {
                PresentRung.ScRgb => new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Supported, ColorSpaceSupport.Unsupported),
                PresentRung.Hdr10Pq => new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Supported),
                _ => NoneSupported,
            };

            var negotiation = Choose(support);

            Assert.AreEqual(spec.Rung, negotiation.Rung);
            Assert.AreEqual(spec.Format, negotiation.Format);
            Assert.AreEqual(spec.ColorSpace, negotiation.ColorSpace);
        }
    }

    [TestMethod]
    public void TheSdrRungIsTheFallThroughAndIsNeverGated()
    {
        // Nothing answered, nothing reported, no format accepted: the window still presents, exactly
        // as it did before the ladder existed.
        var nothingKnown = Win32PresentLadder.Choose(
            PresentColorSpaceSupport.Unknown,
            pathIsHdr: false,
            DisplayLuminance.Unknown,
            sdrWhiteLevelNits: null,
            _ => false);

        Assert.AreEqual(PresentRung.Sdr, nothingKnown.Rung);
        Assert.AreEqual(PresentChainFormat.Bgra8Unorm, nothingKnown.Format);
        Assert.AreEqual(DisplayColorSpace.RgbFullG22NoneP709, nothingKnown.ColorSpace);
        Assert.IsFalse(nothingKnown.IsExtended, "the SDR rung is not an extended rung and costs nothing");

        // The sRGB answer is not consulted: an untagged 8-bit chain is that rung by construction, and
        // gating it on an answer would leave a window with no chain at all.
        foreach (var srgb in (ColorSpaceSupport[])[ColorSpaceSupport.Unknown, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Supported])
        {
            var negotiation = Choose(new PresentColorSpaceSupport(srgb, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Unsupported));

            Assert.AreEqual(PresentRung.Sdr, negotiation.Rung, $"sRGB support {srgb} does not change the fall-through");
        }
    }

    [TestMethod]
    public void AForcedRungSaysItWasForced()
    {
        var forced = Choose(AllSupported, forced: PresentRung.Hdr10Pq);

        Assert.AreEqual(PresentRung.Hdr10Pq, forced.Rung);
        Assert.IsTrue(forced.IsForced);
        Assert.AreEqual(PresentRefusal.Forced, RefusalFor(forced, PresentRung.ScRgb), "scRGB was not offered at all");

        // A forced rung still has to clear its own gates, so a switch cannot make the ladder present
        // something the output refused.
        var forcedWithoutNumbers = Choose(NoneSupported, DisplayLuminance.Unknown, forced: PresentRung.Hdr10Pq);

        Assert.AreEqual(PresentRung.Sdr, forcedWithoutNumbers.Rung);
    }

    [TestMethod]
    public void TheSettleWindowWaitsForThePathNotForTheChainsOwnColourSpace()
    {
        // What settles is the display path: GetDesc1's ColorSpace describes the mode the desktop is
        // compositing in, which is not the colour space the chain was set to and is not expected to
        // equal it. An scRGB chain on a desktop in Windows' HDR mode is colour space 1 into a path
        // reporting 12, and treating that as a divergence is what this test forbids.
        var agreeing = PresentSettle.Begin(PresentRung.ScRgb, DisplayColorSpace.RgbFullG22NoneP709, samples: 30, deadlineMilliseconds: 4000);

        Assert.IsTrue(agreeing.ExpectsHdrPath, "an HDR rung waits for the path to be in an HDR mode");
        Assert.AreEqual(PresentSettleOutcome.Pending, agreeing.Sample(DisplayColorSpace.RgbFullG10NoneP709, 266), "a linear path is not an HDR mode either");
        Assert.AreEqual(PresentSettleOutcome.Settled, agreeing.Sample(DisplayColorSpace.RgbFullG2084NoneP2020, 399));
        Assert.AreEqual(3, agreeing.Samples, "the first read and each sample after it are counted");
        Assert.IsFalse(agreeing.IsPending);

        // A window that closes without the path arriving is a finding, and it stops sampling.
        var diverging = PresentSettle.Begin(PresentRung.Hdr10Pq, DisplayColorSpace.RgbFullG22NoneP709, samples: 4, deadlineMilliseconds: 4000);

        Assert.AreEqual(PresentSettleOutcome.Pending, diverging.Sample(DisplayColorSpace.RgbFullG22NoneP709, 10));
        Assert.AreEqual(PresentSettleOutcome.Pending, diverging.Sample(DisplayColorSpace.RgbFullG22NoneP709, 20));
        Assert.AreEqual(PresentSettleOutcome.Diverged, diverging.Sample(DisplayColorSpace.RgbFullG22NoneP709, 30));
        Assert.AreEqual(DisplayColorSpace.RgbFullG22NoneP709, diverging.LastReported);
        Assert.AreEqual(PresentSettleOutcome.Diverged, diverging.Sample(DisplayColorSpace.RgbFullG2084NoneP2020, 40), "a closed window does not reopen");

        var timedOut = PresentSettle.Begin(PresentRung.Hdr10Pq, DisplayColorSpace.RgbFullG22NoneP709, samples: 30, deadlineMilliseconds: 4000);

        Assert.AreEqual(PresentSettleOutcome.Diverged, timedOut.Sample(DisplayColorSpace.RgbFullG22NoneP709, 4000));
        Assert.AreEqual(2, timedOut.Samples, "the deadline closes the window whatever the sample budget is");

        // An unknown colour space cannot settle anything.
        var unknown = PresentSettle.Begin(PresentRung.Hdr10Pq, DisplayColorSpace.RgbFullG22NoneP709, samples: 1, deadlineMilliseconds: 4000);

        Assert.AreEqual(PresentSettleOutcome.Diverged, unknown.Sample(DisplayColorSpace.Unknown, 133));

        // The SDR rung has nothing to wait for: there is no HDR mode to arrive.
        var sdr = PresentSettle.Begin(PresentRung.Sdr, DisplayColorSpace.RgbFullG22NoneP709, samples: 30, deadlineMilliseconds: 4000);

        Assert.IsFalse(sdr.ExpectsHdrPath, "the SDR rung does not expect an HDR path");
        Assert.AreEqual(PresentSettleOutcome.Settled, sdr.Sample(DisplayColorSpace.RgbFullG22NoneP709, 133));
    }

    [TestMethod]
    public void TheFirstReadSettlesTheWatchWhenThePathAlreadyAgrees()
    {
        // The case that runs on every HDR display, and the one nobody would notice regressing: the
        // ladder already read the path to gate the rung, so that read is the window's first sample. A
        // path already in the mode the rung needs closes the window there and then - no watch, no
        // second query, no per-frame sampling, nothing waiting on a four-second ceiling.
        var already = PresentSettle.Begin(PresentRung.ScRgb, DisplayColorSpace.RgbFullG2084NoneP2020);

        Assert.AreEqual(PresentSettleOutcome.Settled, already.Outcome, "the first read is enough");
        Assert.AreEqual(1, already.Samples, "and it is the only read taken");
        Assert.IsFalse(already.IsPending, "so there is nothing to watch");
        Assert.IsFalse(already.IsSampleDue(0), "and no sample is due at any time afterwards");
        Assert.IsFalse(already.IsSampleDue(5000));

        // The SDR rung never had anything to wait for, and now does not even spend a read on it.
        var sdr = PresentSettle.Begin(PresentRung.Sdr, DisplayColorSpace.RgbFullG22NoneP709);

        Assert.AreEqual(PresentSettleOutcome.Settled, sdr.Outcome);
        Assert.AreEqual(1, sdr.Samples);

        // Disagreement is what opens a window, and only then.
        var disagreeing = PresentSettle.Begin(PresentRung.Hdr10Pq, DisplayColorSpace.RgbFullG22NoneP709);

        Assert.AreEqual(PresentSettleOutcome.Pending, disagreeing.Outcome);
        Assert.AreEqual(1, disagreeing.Samples, "the read that disagreed is recorded");
        Assert.IsTrue(disagreeing.IsSampleDue(0));
    }

    [TestMethod]
    public void AnOpenWindowSamplesEveryFrameAndThenBacksOff()
    {
        // Cadence, because the transition being watched is over within a frame or two once it starts:
        // every present while the window is young, then every back-off interval, and always bounded by
        // the deadline. Sampling on the old 135 ms grid made an answer that was available immediately
        // take 141 ms to be read.
        var settle = PresentSettle.Begin(PresentRung.ScRgb, DisplayColorSpace.RgbFullG22NoneP709);

        Assert.IsTrue(settle.IsSampleDue(16), "a frame after the window opened");
        settle.Sample(DisplayColorSpace.RgbFullG22NoneP709, 16);

        Assert.IsTrue(settle.IsSampleDue(33), "still per frame");
        settle.Sample(DisplayColorSpace.RgbFullG22NoneP709, 33);

        Assert.IsFalse(settle.IsSampleDue(300), "the young window is over and the back-off has not elapsed");
        Assert.IsTrue(settle.IsSampleDue(533), "half a second after the last read it is due again");

        // The ceiling still closes a window that never agrees, whatever the budget.
        var expired = PresentSettle.Begin(PresentRung.ScRgb, DisplayColorSpace.RgbFullG22NoneP709);

        Assert.AreEqual(PresentSettleOutcome.Diverged, expired.Sample(DisplayColorSpace.RgbFullG22NoneP709, PresentSettle.DefaultDeadlineMilliseconds));
        Assert.IsFalse(expired.IsPending);
        Assert.IsFalse(expired.IsSampleDue(PresentSettle.DefaultDeadlineMilliseconds + 1), "a closed window asks for nothing more");
    }

    [TestMethod]
    public void EveryRefusalDescribesItselfDistinctly()
    {
        // The hole this closes: PathNotHdr was added to the enum and left out of the describer, whose
        // wildcard arm said "a measurement switch asked for another rung" - so a display refused by a
        // gate printed as if a switch had overridden the ladder. A wildcard that renders plausible
        // prose turns every future member into a lie, so the check is over the whole enum.
        var names = Enum.GetValues<PresentRefusal>();
        var texts = new List<string>();

        foreach (var refusal in names)
        {
            string text = PresentNegotiation.PresentRefusalText(refusal);

            Assert.IsFalse(text.Contains("unclassified", StringComparison.Ordinal), $"{refusal} has no description");
            Assert.IsFalse(string.IsNullOrWhiteSpace(text), $"{refusal} describes itself");
            texts.Add(text);
        }

        Assert.AreEqual(names.Length, texts.Distinct().Count(), "every refusal reads differently");

        Assert.AreEqual(
            "the display path is not in an HDR mode, so an HDR rung would buy nothing",
            PresentNegotiation.PresentRefusalText(PresentRefusal.PathNotHdr));

        Assert.AreEqual(
            "a measurement switch asked for another rung",
            PresentNegotiation.PresentRefusalText(PresentRefusal.Forced));
    }

    [TestMethod]
    public void AnHdrRungIsNotOfferedOnAnSdrPath()
    {
        // DISPLAY2 on the machine this was tested against reports colour space 0, 8 bits and a peak of
        // 80 nits: an SDR path with no headroom. An F16 chain there costs double the memory and gains
        // nothing, so the ladder falls through to the SDR rung and says why.
        var onSdrPath = Choose(AllSupported, pathIsHdr: false);

        Assert.AreEqual(PresentRung.Sdr, onSdrPath.Rung);
        Assert.AreEqual(PresentRefusal.PathNotHdr, RefusalFor(onSdrPath, PresentRung.ScRgb));
        Assert.AreEqual(PresentRefusal.PathNotHdr, RefusalFor(onSdrPath, PresentRung.Hdr10Pq));

        // The path's mode is read from the descriptor's colour space, and the HDR transfers are 12-16.
        foreach (var space in (DisplayColorSpace[])[DisplayColorSpace.RgbFullG2084NoneP2020, (DisplayColorSpace)13, (DisplayColorSpace)14, (DisplayColorSpace)15, (DisplayColorSpace)16])
        {
            Assert.IsTrue(DisplayPath.IsHdr(space), $"{(int)space} is an HDR path mode");
        }

        foreach (var space in (DisplayColorSpace[])[DisplayColorSpace.RgbFullG22NoneP709, DisplayColorSpace.RgbFullG10NoneP709, DisplayColorSpace.YcbcrStudioG22LeftP2020, DisplayColorSpace.Unknown])
        {
            Assert.IsFalse(DisplayPath.IsHdr(space), $"{(int)space} is not an HDR path mode");
        }
    }

    [TestMethod]
    public void TheScRgbRungScalesIntoTheChainsEightyNitWhite()
    {
        // scRGB's 1.0 is 80 cd/m2 - not the desktop's white. On a 204-nit path, working-space white
        // must reach the chain as 2.55; handed 1.0 the display shows 80 nits, 39% of desktop white,
        // which is "dim even at pure white".
        Assert.AreEqual(2.55, Win32PresentConversion.ScRgbScale(204), 0.0001, "204 over scRGB's 80 is 2.55");
        Assert.AreEqual(1.0, Win32PresentConversion.ScRgbScale(80), 0.0001, "an 80-nit path needs no scale at all");

        var scRgb = Choose(AllSupported);

        SKColorFilter? identity = Win32PresentConversion.Filter(scRgb, ToneMap.Identity, White);
        Assert.IsNotNull(identity, "the scRGB rung is handed a filter even when the tone map is the identity");

        Assert.AreEqual(2.55, PresentLight(scRgb, 1.0f, identity), 0.02, "working white arrives as 2.55 in scRGB units");
        Assert.AreEqual(5.10, PresentLight(scRgb, 2.0f, identity), 0.05, "and twice white arrives as 5.10: the chain carries it");

        // With the shoulder fitted, the operator still runs in working-space multiples and the scale
        // applies after it, so headroom above white survives the conversion instead of being clipped.
        SKColorFilter? shoulder = Win32PresentConversion.Filter(scRgb, ToneMap.For(PanelCapabilities()), White);
        Assert.IsNotNull(shoulder);

        double atTheCeiling = PresentLight(scRgb, 2.0f, shoulder);
        Assert.IsTrue(
            atTheCeiling > 2.55 && atTheCeiling < 2.55 * 2,
            $"2x white maps inside the shoulder and arrives at {atTheCeiling:F2}, above white and under the panel's ceiling");
    }

    /// <summary>The QD-OLED's capabilities, which is the ceiling the tone map is fitted from.</summary>
    private static DisplayCapabilities PanelCapabilities() =>
        new(AllSupported, Panel, DisplayColorDescription.Unknown, White);

    [TestMethod]
    public void PqCodesNameLuminances()
    {
        // The standard's formula does not land exactly on zero at zero nits: it lands on 7.3e-7,
        // which is the published curve's own black offset and below one 10-bit code.
        Assert.AreEqual(0.0, Win32PqEncode.Encode(0), 1e-6, "zero nits is code zero");
        Assert.AreEqual(1.0, Win32PqEncode.Encode(10000), 1e-9, "10 000 nits is code one");
        Assert.AreEqual(10_000.0, Win32PqEncode.PeakNits);

        // Two published anchors, and then the whole curve against the standard written out again
        // here: a second copy of the arithmetic is what makes this a check rather than a restatement.
        Assert.AreEqual(0.5081, Win32PqEncode.Encode(100), 5e-5);
        Assert.AreEqual(0.7518, Win32PqEncode.Encode(1000), 5e-5);

        foreach (var nits in (double[])[1, 50, 100, 203, 390, 430, 1000, 4000, 9999])
        {
            Assert.AreEqual(Reference(nits), Win32PqEncode.Encode(nits), 1e-9, $"the encode matches ST 2084 at {nits} nits");
            Assert.AreEqual(nits, Win32PqEncode.Decode(Win32PqEncode.Encode(nits)), 1e-6, $"the decode is the encode's inverse at {nits} nits");
        }

        // The panels measured 390 and 430 nits: neither is near 10 000, which is what an absolute
        // encoding means - the top third of the code range is empty on this hardware.
        Assert.AreEqual(0.649864, Win32PqEncode.Encode(390), 1e-6);
        Assert.AreEqual(0.660343, Win32PqEncode.Encode(430), 1e-6);

        // Monotone, so a brighter pixel is never a darker code.
        double previous = -1;

        for (var nits = 0.0; nits <= 4000; nits += 10)
        {
            double code = Win32PqEncode.Encode(nits);

            Assert.IsTrue(code > previous, $"the encode is monotone at {nits} nits");
            previous = code;
        }
    }

    /// <summary>ST 2084 written out from the standard, for the encode to be checked against.</summary>
    /// <param name="nits">The luminance to encode.</param>
    private static double Reference(double nits)
    {
        const double M1 = 2610.0 / 16384.0;
        const double M2 = (2523.0 / 4096.0) * 128.0;
        const double C1 = 3424.0 / 4096.0;
        const double C2 = (2413.0 / 4096.0) * 32.0;
        const double C3 = (2392.0 / 4096.0) * 32.0;

        double n = Math.Pow(nits / 10000.0, M1);
        return Math.Pow((C1 + (C2 * n)) / (1 + (C3 * n)), M2);
    }

    [TestMethod]
    public void ThePqFilterCarriesTheNumbersItUses()
    {
        string source = Win32PqEncode.FilterSource(knee: 1.0, span: 0.92, sdrWhiteLevelNits: 204);

        StringAssert.Contains(source, "1", "the knee is a literal in the source");
        StringAssert.Contains(source, "0.92", "the span is a literal in the source");
        StringAssert.Contains(source, "204", "the path's white is a literal in the source");
        StringAssert.Contains(source, "0.1593017578125", "ST 2084's m1");
        StringAssert.Contains(source, "78.84375", "ST 2084's m2");
        StringAssert.Contains(source, "18.8515625", "ST 2084's c2");
        StringAssert.Contains(source, "18.6875", "ST 2084's c3");

        // The primaries matrix is the part this container change made necessary: the chain is Rec.2020
        // and the working surface is Rec.709, so the codes have to cross the triangles in light. Every
        // row has to sum to one or white would come out grey, and the coefficients are BT.709 to
        // BT.2020's own - the shader must be using the same numbers the tests can see.
        var rows = new (string Name, (double R, double G, double B) Row)[]
        {
            ("red", Win32PqEncode.To2020R),
            ("green", Win32PqEncode.To2020G),
            ("blue", Win32PqEncode.To2020B),
        };

        foreach (var (name, row) in rows)
        {
            Assert.AreEqual(1.0, row.R + row.G + row.B, 1e-4, $"the {name} row carries white to white");
            Assert.IsTrue(row.R >= 0 && row.G >= 0 && row.B >= 0, $"the {name} row is not a negation of the other primaries");

            foreach (double coefficient in (double[])[row.R, row.G, row.B])
            {
                StringAssert.Contains(source, coefficient.ToString("R", CultureInfo.InvariantCulture), $"the {name} row's {coefficient} is a literal in the source");
            }
        }

        // The identity operator has no shoulder to bake in, and still has to encode.
        string identity = Win32PqEncode.IdentityFilterSource(204);

        Assert.IsFalse(identity.Contains("exp(", StringComparison.Ordinal), "the identity operator has no shoulder");
        StringAssert.Contains(identity, "204");
        StringAssert.Contains(identity, "78.84375");

        // Both variants have to compile. The shader is generated text, so a compile failure would
        // otherwise show up only as a frame with no conversion applied to it.
        Assert.IsNotNull(Win32PqEncode.CreateFilter(source, out string shoulderError), shoulderError);
        Assert.IsNotNull(Win32PqEncode.CreateFilter(identity, out string identityError), identityError);
    }

    [TestMethod]
    public void TheHdrMetadataIsFittedToWhatWasReported()
    {
        Assert.IsNull(Win32HdrMetadata.For(DisplayLuminance.Unknown), "no luminance, no block - nothing is invented");

        var metadata = Win32HdrMetadata.For(Panel);

        Assert.IsTrue(metadata.HasValue);
        Assert.AreEqual(0u, metadata!.Value.MinMasteringLuminance);
        Assert.AreEqual(390u, metadata.Value.MaxMasteringLuminance, "the panel's reported peak");
        Assert.AreEqual((ushort)390, metadata.Value.MaxContentLightLevel, "the tone map makes the peak an enforced bound");
        Assert.AreEqual((ushort)390, metadata.Value.MaxFrameAverageLightLevel);

        // Rec.2020's primaries in the 1/50000 units DXGI reads, because that is the container the
        // chain presents in and therefore the space the content is described in.
        Assert.AreEqual((ushort)35400, metadata.Value.RedPrimaryX);
        Assert.AreEqual((ushort)14600, metadata.Value.RedPrimaryY);
        Assert.AreEqual((ushort)8500, metadata.Value.GreenPrimaryX);
        Assert.AreEqual((ushort)39850, metadata.Value.GreenPrimaryY);
        Assert.AreEqual((ushort)6550, metadata.Value.BluePrimaryX);
        Assert.AreEqual((ushort)2300, metadata.Value.BluePrimaryY);
        Assert.AreEqual((ushort)15635, metadata.Value.WhitePointX);
        Assert.AreEqual((ushort)16450, metadata.Value.WhitePointY);

        // The other panel in the pair, to show the figures move with the output rather than the code.
        Assert.AreEqual(430u, Win32HdrMetadata.For(new DisplayLuminance(0.0005, 430, 430))!.Value.MaxMasteringLuminance);
    }

    [TestMethod]
    public void TheSdrRungIsHandedNoFilterEvenWithACeiling()
    {
        // Stage 2's guarantee, kept: an 8-bit target has already clipped at white, so the shoulder has
        // nowhere to act and applying it would be cost with no effect.
        var capabilities = new DisplayCapabilities(
            AllSupported,
            Panel,
            DisplayColorDescription.Unknown,
            White);
        var toneMap = ToneMap.For(capabilities);

        Assert.IsFalse(toneMap.IsIdentity, "the fixture really does have a ceiling to apply");

        var sdr = Choose(NoneSupported);
        Assert.IsNull(Win32PresentConversion.Filter(sdr, toneMap, White), "the 8-bit present is handed no filter");
        Assert.IsTrue(
            SKColorSpace.Equal(SKColorSpace.CreateSrgb(), Win32PresentConversion.DestinationSpace(sdr.Rung)),
            "and its target is tagged sRGB, which is the space the working surface already holds");
        Assert.AreEqual(SKColorType.Bgra8888, Win32PresentConversion.FrameColorType(sdr.Format));

        // On the float rung the operator is in linear light, which is its own domain.
        var scRgb = Choose(AllSupported);
        Assert.IsNotNull(Win32PresentConversion.Filter(scRgb, toneMap, White));
        Assert.IsTrue(SKColorSpace.Equal(Win32PresentConversion.ScRgbSpace, Win32PresentConversion.DestinationSpace(scRgb.Rung)));
        Assert.AreEqual(SKColorType.RgbaF16, Win32PresentConversion.FrameColorType(scRgb.Format));

        // On the PQ rung the encode is folded in after the same operator, and the target is the
        // working space so Skia hands the filter unconverted codes.
        var pq = Choose(new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Supported));
        Assert.IsNotNull(Win32PresentConversion.Filter(pq, toneMap, White));
        Assert.IsTrue(SKColorSpace.Equal(WorkingColorSpace.ExtendedColorSpace, Win32PresentConversion.DestinationSpace(pq.Rung)));
        Assert.AreEqual(SKColorType.Rgba1010102, Win32PresentConversion.FrameColorType(pq.Format));

        // A PQ chain with no white level would have no conversion to apply and no rung to be on: the
        // ladder refuses that combination, and the conversion refuses it too rather than half-applying.
        Assert.IsNull(Win32PresentConversion.Filter(pq, toneMap, sdrWhiteLevelNits: null));
    }

    [TestMethod]
    public void TheSdrPresentPassesTheEncodingThroughUntouched()
    {
        // The SDR rung's guarantee, checked at the rung rather than at the surface: what the working
        // surface holds reaches the 8-bit chain as the same codes. Stage 2 made the working surface
        // sRGB-encoded Rec.709, which is what the 8-bit chain's own space is, so the conversion is an
        // identity and there is no curve for the rung to get wrong - it either passes the codes through
        // or it does not. A rung that decoded and re-encoded them would move 119 and 188 by a code or
        // two; one that decoded and stopped would put them near 48 and 128, seventy codes away.
        var sdr = Choose(NoneSupported);

        int backdrop = PresentCode(sdr, 0.1877f);
        int midGrey = PresentCode(sdr, 0.5f);
        int white = PresentCode(sdr, 1.0f);

        Console.WriteLine($"present codes (SDR rung): light 0.1877 -> {backdrop}, 0.5 -> {midGrey}, 1.0 -> {white}");

        // The helpers write the working surface's encoding and read the chain's codes, so these are the
        // codes the same light gets on the working surface itself: no conversion in either direction.
        Assert.AreEqual(Code(0.1877f), backdrop, "the backdrop's code is the code the working surface holds");
        Assert.AreEqual(Code(0.5f), midGrey, "and so is mid grey's");
        Assert.AreEqual(255, white, "white is 255 on both, which is the invariant that pins the direction");
    }

    [TestMethod]
    public void TheOtherTwoRungsNeverHandSkiaATargetItCannotConvertInto()
    {
        // The same class of question the SDR target asks, put to the two rungs above it: what is the
        // target tagged, and does the value that arrives prove the pairing is right?
        var scRgb = Choose(AllSupported);
        Assert.IsTrue(
            SKColorSpace.Equal(Win32PresentConversion.ScRgbSpace, Win32PresentConversion.DestinationSpace(scRgb.Rung)),
            "scRGB's target is linear Rec.709, which is what colour space 1 means");

        // Linear Rec.709 has no transfer curve, so light survives it: 1.5 stays 1.5 rather than being
        // clipped to white or encoded, which is the whole point of the float chain.
        Assert.AreEqual(1.5, PresentLight(scRgb, 1.5f), 0.01, "light above white reaches the float chain intact");

        // PQ's target is the working space itself, which makes Skia's conversion an identity and hands
        // the filter the working surface's own codes; the filter is what does the whole conversion. If
        // the target were tagged PQ instead, Skia would encode against its own 203-nit reference and its
        // own matrix, and the filter would be handed codes it cannot tone map.
        var pq = Choose(new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Unsupported, ColorSpaceSupport.Supported));

        Assert.IsTrue(
            SKColorSpace.Equal(WorkingColorSpace.ExtendedColorSpace, Win32PresentConversion.DestinationSpace(pq.Rung)),
            "the PQ target is tagged with the working space, so Skia converts nothing");

        Assert.AreEqual(0.25, PresentLight(pq, 0.25f), 0.002, "the PQ target stores the working surface's codes unconverted");
    }

    /// <summary>
    /// Presents one pixel of the working space through a rung's own target - the colour type and the
    /// colour space the ladder would hand Skia - and returns the surface the chain would hold.
    /// </summary>
    /// <param name="negotiation">The rung presenting.</param>
    /// <param name="light">The light to present, in multiples of SDR white.</param>
    /// <param name="filter">The rung's filter, if it has one.</param>
    /// <remarks>
    /// The source is the working surface, which holds sRGB-<em>encoded</em> values, so a light multiple
    /// is encoded on the way in and decoded again by <see cref="PresentLight"/> on the way out. The
    /// tests below are written in light multiples because that is what the operators are defined in.
    /// </remarks>
    private static SKSurface PresentThrough(PresentNegotiation negotiation, float light, SKColorFilter? filter = null)
    {
        var sourceInfo = new SKImageInfo(1, 1, WorkingColorSpace.ColorType, SKAlphaType.Premul, WorkingColorSpace.ExtendedColorSpace);
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];

        for (int channel = 0; channel < 3; channel++)
        {
            BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(channel * 2), (Half)Srgb.Encode(light));
        }

        BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(6), (Half)1f);

        using var pixmap = new SKPixmap(sourceInfo, Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0), WorkingColorSpace.BytesPerPixel);
        using SKImage source = SKImage.FromPixels(pixmap);

        SKSurface target = SKSurface.Create(new SKImageInfo(
            1,
            1,
            Win32PresentConversion.FrameColorType(negotiation.Format),
            SKAlphaType.Premul,
            Win32PresentConversion.DestinationSpace(negotiation.Rung)))!;

        target.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { ColorFilter = filter };
        target.Canvas.DrawImage(source, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), paint);
        return target;
    }

    /// <summary>The sRGB code a light multiple is held as, with no rung involved.</summary>
    /// <param name="light">The light, in multiples of SDR white.</param>
    private static int Code(float light) => (int)Math.Round(Srgb.Encode(light) * 255.0);

    /// <summary>Linear light presented through a rung, read back as the sRGB code the chain holds.</summary>
    private static int PresentCode(PresentNegotiation negotiation, float light)
    {
        using SKSurface screen = PresentThrough(negotiation, light);
        using SKImage image = screen.Snapshot();

        var info = new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(info);
        image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);
        return bitmap.GetPixel(0, 0).Red;
    }

    /// <summary>Linear light presented through a rung, read back in the working space's own units.</summary>
    private static double PresentLight(PresentNegotiation negotiation, float light, SKColorFilter? filter = null)
    {
        using SKSurface screen = PresentThrough(negotiation, light, filter);
        using SKImage image = screen.Snapshot();

        var info = new SKImageInfo(1, 1, SKColorType.RgbaF16, SKAlphaType.Unpremul, WorkingColorSpace.ExtendedColorSpace);
        var bytes = new byte[WorkingColorSpace.BytesPerPixel];
        image.ReadPixels(info, Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0), WorkingColorSpace.BytesPerPixel, 0, 0);
        return Srgb.Decode((double)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(0)));
    }

    [TestMethod]
    public void EachRungPresentsInItsOwnFormatAndIsProbedThere()
    {
        // A colour space is only presentable on a chain that can carry it, so the pairing is the whole
        // point: scRGB is a float chain, HDR10 a 10-bit one, sRGB the 8-bit default. The diagnostic
        // samples PresentRungSpecs.All, so pinning the table pins what it asks and in what format - an
        // 8-bit chain would answer "not presentable" about scRGB whatever the hardware is.
        var specs = PresentRungSpecs.All;

        Assert.AreEqual(3, specs.Count, "three rungs, and none is probed twice");

        Assert.AreEqual(PresentRung.ScRgb, specs[0].Rung);
        Assert.AreEqual(PresentChainFormat.Rgba16Float, specs[0].Format, "scRGB needs the float chain, which is what carries the extended range");
        Assert.AreEqual(10, specs[0].Format.DxgiFormat(), "DXGI_FORMAT_R16G16B16A16_FLOAT");
        Assert.AreEqual(DisplayColorSpace.RgbFullG10NoneP709, specs[0].ColorSpace);

        Assert.AreEqual(PresentRung.Hdr10Pq, specs[1].Rung);
        Assert.AreEqual(PresentChainFormat.Rgb10a2Unorm, specs[1].Format, "HDR10 needs the 10-bit chain");
        Assert.AreEqual(24, specs[1].Format.DxgiFormat(), "DXGI_FORMAT_R10G10B10A2_UNORM");
        Assert.AreEqual(DisplayColorSpace.RgbFullG2084NoneP2020, specs[1].ColorSpace);

        Assert.AreEqual(PresentRung.Sdr, specs[2].Rung);
        Assert.AreEqual(PresentChainFormat.Bgra8Unorm, specs[2].Format);
        Assert.AreEqual(87, specs[2].Format.DxgiFormat(), "DXGI_FORMAT_B8G8R8A8_UNORM");
        Assert.AreEqual(DisplayColorSpace.RgbFullG22NoneP709, specs[2].ColorSpace);

        Assert.AreEqual(
            specs.Count,
            specs.Select(spec => spec.Format).Distinct().Count(),
            "every rung has a format of its own to be asked on");
    }

    [TestMethod]
    public void TheDiagnosticAsksEachColorSpaceOnTheRungsOwnFormat()
    {
        // The question the diagnostic used to get wrong: it built one 8-bit chain and asked about all
        // three colour spaces on it, so its answer about scRGB was about the format rather than about
        // the display. This drives the sampling against a real chain and asserts what was asked where.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir present sample", 0x00CF0000, 0, 0, 320, 200, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var device = Win32D3D12Device.TryCreate(hwnd, adapterKey: null, out string failure);

            if (device is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                IntPtr factory = D3D12.CreateFactory1(out _);
                Assert.AreNotEqual(IntPtr.Zero, factory, "a DXGI factory exists");

                IntPtr chain = IntPtr.Zero;

                try
                {
                    chain = D3D12.CreateSwapChainForHwnd(factory, device.Queue, hwnd, 64, 64, D3D12.SwapEffectFlipDiscard, 3, 0, out int chainResult);

                    if (chain == IntPtr.Zero)
                    {
                        Assert.Inconclusive($"the chain could not be created on this adapter (0x{chainResult:X8})");
                        return;
                    }

                    var answers = Win32PresentProbe.Sample(chain, 3, 64, 64);

                    Assert.AreEqual(PresentRungSpecs.All.Count, answers.Count, "one answer per rung");

                    for (int index = 0; index < answers.Count; index++)
                    {
                        Assert.AreEqual(PresentRungSpecs.All[index].Rung, answers[index].Rung);
                        Assert.AreEqual(PresentRungSpecs.All[index].Format, answers[index].Format, $"{answers[index].Rung} was asked in its own format");
                    }

                    var asked = answers.Where(answer => answer.ResizeResult >= 0).ToList();
                    Assert.IsTrue(asked.Count > 0, "any device accepts at least the 8-bit chain");

                    foreach (var answer in asked)
                    {
                        CollectionAssert.AreEqual(
                            new[] { 0, 1, 12 },
                            answer.Answers.Select(space => space.ColorSpace).ToArray(),
                            $"colour spaces 0, 1 and 12 were all asked on {answer.Format}");
                    }

                    // The chain is handed back in the default format, which is the state a probe built
                    // over it assumes it is in.
                    Assert.AreEqual(
                        (int)PresentChainFormat.Bgra8Unorm.DxgiFormat(),
                        D3D12.DescribeChain(chain).Format,
                        "the sampling puts the chain back in DXGI_FORMAT_B8G8R8A8_UNORM");
                }
                finally
                {
                    if (chain != IntPtr.Zero)
                    {
                        D3D12.Release(ref chain);
                    }

                    if (factory != IntPtr.Zero)
                    {
                        IntPtr released = factory;
                        D3D12.Release(ref released);
                    }
                }
            }
            finally
            {
                device.Dispose();
            }
        }
        finally
        {
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    [TestMethod]
    public void AutoIsFreeOnAnSdrDisplayAndFloatOnAnHdrOne()
    {
        // The asymmetry the default exists to serve, and the defect that made creation and the switch
        // disagree: creation passed "this backend can present HDR", which on Direct3D 12 is always true, so
        // Auto built a half-float surface on a display reporting gamma 2.2.
        Assert.AreSame(
            WorkingColorSpace.Extended,
            DisplayPath.WorkingSurface(HdrPreference.Auto, backendCanPresentHdr: true, displayHasHdrPath: true),
            "opting in where the display reports an HDR path buys the surface that can carry light");

        Assert.AreSame(
            WorkingColorSpace.Sdr,
            DisplayPath.WorkingSurface(HdrPreference.Auto, backendCanPresentHdr: true, displayHasHdrPath: false),
            "and costs nothing where the display reports gamma 2.2, which is the user's 1024x600 panel");

        Assert.AreSame(
            WorkingColorSpace.Extended,
            DisplayPath.WorkingSurface(HdrPreference.Auto, backendCanPresentHdr: true, displayHasHdrPath: DisplayPath.MayPresentHdr(known: false, DisplayColorSpace.Unknown)),
            "an unknown display allows it, which is the conservative direction for memory rather than for light");

        Assert.AreSame(
            WorkingColorSpace.Sdr,
            DisplayPath.WorkingSurface(HdrPreference.SdrOnly, backendCanPresentHdr: true, displayHasHdrPath: true),
            "and an application that asked for SDR never pays for the float surface");
    }
    [TestMethod]
    public void SoftwareIsUsedWhenTheMachineHasNothingElseAndSkippedWhenItDoes()
    {
        // The three cases the fallback exists for. None of them sets AllowSoftwareAdapter: a test that sets
        // it measures the escape hatch and never the fallback, which is why the inverted predicate passed.
        Assert.IsFalse(
            D3D12.SkipAdapter(isSoftware: true, machineHasHardware: false, allowSoftware: false),
            "a machine with no adapter draws through WARP rather than the DIB");

        Assert.IsTrue(
            D3D12.SkipAdapter(isSoftware: true, machineHasHardware: true, allowSoftware: false),
            "a machine with a real adapter uses it, whatever order the adapters came in");

        Assert.IsFalse(
            D3D12.SkipAdapter(isSoftware: true, machineHasHardware: true, allowSoftware: true),
            "and the explicit escape hatch still lets a measurement force software");

        Assert.IsFalse(
            D3D12.SkipAdapter(isSoftware: false, machineHasHardware: true, allowSoftware: false),
            "hardware is never skipped");
    }

    [TestMethod]
    public void AnAdapterNamedForSoftwareIsRecognisedEitherWay()
    {
        Assert.IsTrue(D3D12.IsSoftware(0, "Microsoft Basic Render Driver"), "the GPU-less name counts");
        Assert.IsTrue(D3D12.IsSoftware(D3D12.AdapterFlagSoftware, "NVIDIA Whatever"), "and so does the flag");
        Assert.IsFalse(D3D12.IsSoftware(0, "NVIDIA GeForce RTX 5090"), "and real hardware is neither");
    }
    [TestMethod]
    public void ThePreferenceRoundTripEndsWhereItStarted()
    {
        // A toggle that only ever works one way passes every test that only ever goes one way. The user
        // pressed it to check the feature and found the down direction worked and the up direction did
        // not, so the assertion that matters is that the second automatic step is the first one again.
        var support = new PresentColorSpaceSupport(ColorSpaceSupport.Supported, ColorSpaceSupport.Supported, ColorSpaceSupport.Supported);

        PresentNegotiation first = Choose(support, preference: HdrPreference.Auto);
        PresentNegotiation sdr = Choose(support, preference: HdrPreference.SdrOnly);
        PresentNegotiation second = Choose(support, preference: HdrPreference.Auto);

        Assert.AreEqual(PresentRung.ScRgb, first.Rung, "opting in on a display that offers scRGB presents through it");
        Assert.AreEqual(PresentRung.Sdr, sdr.Rung, "opting out drops to the SDR rung");
        Assert.AreEqual(first.Rung, second.Rung, "and coming back is the same rung, not a latched refusal");
        Assert.AreEqual(
            PresentRefusal.SdrRequested,
            RefusalFor(sdr, PresentRung.ScRgb),
            "the step down refuses rung 1 because the application asked for SDR, not because the display changed");
        Assert.AreEqual(
            PresentRefusal.SdrRequested,
            RefusalFor(sdr, PresentRung.Hdr10Pq),
            "and rung 2 for the same reason, so the refusal is the preference rather than the answer");
    }

    [TestMethod]
    public void AnUnknownDisplayAllowsTheAutomaticSurfaceAndAKnownSdrOneDoesNot()
    {
        // The defect this pins: an output that could not be described was treated as an output that said
        // no, so the half-float surface was never built and the rung could never be negotiated - which
        // reads on screen as a toggle that switches to SDR and never back.
        Assert.IsTrue(
            DisplayPath.MayPresentHdr(known: false, DisplayColorSpace.Unknown),
            "an unknown answer is not a refusal");

        Assert.IsFalse(
            DisplayPath.MayPresentHdr(known: true, DisplayColorSpace.RgbFullG22NoneP709),
            "a known gamma 2.2 path does refuse the HDR rungs");

        Assert.IsTrue(
            DisplayPath.MayPresentHdr(known: true, DisplayColorSpace.RgbFullG2084NoneP2020),
            "and a path already in PQ allows them");
    }
    [TestMethod]
    public void TheResizeTraceReportsTheDragAndTheSettledFramesSeparately()
    {
        // The reader's question is which of the two is late, so the report has to answer it without the
        // reader interpreting a single column of numbers.
        Win32ResizeTrace.Enable();

        try
        {
            Win32ResizeTrace.Painted(3.5);
            Win32ResizeTrace.Frame(1920, 1080, 3.5, 0.2, 2.0, waitHitBound: true, presentMilliseconds: 18.0, resizing: true, presented: true);
            Win32ResizeTrace.Frame(1920, 1080, 0.4, 0.2, 0.0, waitHitBound: false, presentMilliseconds: 0.3, resizing: false, presented: true);
            Win32ResizeTrace.Frame(1920, 1080, 0.4, 0.2, 0.0, waitHitBound: false, presentMilliseconds: 0.3, resizing: true, presented: false);

            string report = Win32ResizeTrace.Describe();

            StringAssert.Contains(report, "during the drag", "the drag column must be its own line");
            StringAssert.Contains(report, "after it settled", "and so must the settled one");
            StringAssert.Contains(report, "wait hit its bound", "a bounded wait is counted rather than averaged away");
            StringAssert.Contains(report, "present worst", "and the present's own duration is reported");
        }
        finally
        {
            Win32ResizeTrace.Disable();
        }
    }
    [TestMethod]
    public void OnlyASurfaceChangeOnADisplayThatCanPresentItRebuildsTheWindow()
    {
        // The three rules of the preference change, as a decision rather than as an implementation.
        Assert.IsFalse(
            DisplayPath.NeedsSurfaceRebuild(HdrPreference.SdrOnly, HdrPreference.Auto, displayHasHdrPath: false),
            "asking for the automatic path on a display with no HDR path buys a surface nothing can present");

        Assert.IsTrue(
            DisplayPath.NeedsSurfaceRebuild(HdrPreference.SdrOnly, HdrPreference.Auto, displayHasHdrPath: true),
            "opting in where the display can present HDR is a surface rebuild");

        Assert.IsTrue(
            DisplayPath.NeedsSurfaceRebuild(HdrPreference.Auto, HdrPreference.SdrOnly, displayHasHdrPath: true),
            "and opting out is one too, because the surface is what carries the memory");

        Assert.IsFalse(
            DisplayPath.NeedsSurfaceRebuild(HdrPreference.SdrOnly, HdrPreference.SdrOnly, displayHasHdrPath: true),
            "a preference that did not change rebuilds nothing");
    }

    [TestMethod]
    public void TheDefaultPreferenceIsTheSurfaceEveryApplicationStartsOn()
    {
        Assert.IsFalse(
            DisplayPath.NeedsSurfaceRebuild(HdrPreference.SdrOnly, HdrPreference.Auto, displayHasHdrPath: false),
            "a display with no HDR path resolves Auto to the surface SdrOnly already had, so nothing is rebuilt");

        Assert.AreEqual(
            WorkingColorSpace.Sdr,
            WorkingColorSpace.Resolve(HdrPreference.Auto, backendCanPresentHdr: false),
            "which is the SDR surface, so a window on such a display is never float");
    }

    [TestMethod]
    public void AnSdrPreferenceDropsTheHdrRungsForItsOwnReason()
    {
        // The default. Rungs 1 and 2 are dropped because the application asked for it, which is a
        // choice rather than a refusal and reads differently in a report from either a path that is
        // not in HDR or a chain that said no.
        var chosen = Choose(AllSupported, pathIsHdr: true, preference: HdrPreference.SdrOnly);

        Assert.AreEqual(PresentRung.Sdr, chosen.Rung);
        Assert.AreEqual(PresentRefusal.SdrRequested, RefusalFor(chosen, PresentRung.ScRgb));
        Assert.AreEqual(PresentRefusal.SdrRequested, RefusalFor(chosen, PresentRung.Hdr10Pq));
        Assert.AreNotEqual(PresentRefusal.PathNotHdr, RefusalFor(chosen, PresentRung.ScRgb), "a choice is not a path that cannot");

        // And the text says what happened rather than what a wildcard guessed.
        Assert.AreEqual("the application asked for an SDR present path", PresentNegotiation.PresentRefusalText(PresentRefusal.SdrRequested));

        // Opting in is what puts them back within reach.
        Assert.AreEqual(PresentRung.ScRgb, Choose(AllSupported, pathIsHdr: true, preference: HdrPreference.Auto).Rung);
    }

    [TestMethod]
    public void APreferenceChangeIsAdoptedBetweenFramesAndSurvivesARenegotiation()
    {
        // The toggle follows the frame rule: setting it does not touch the chain, and the frames in
        // between are presented on the chain that already works. And it is not forgotten by the next
        // thing that renegotiates, which is what makes it a preference rather than a one-off request.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir preference", 0x00CF0000, 0, 0, 640, 480, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, 640, 480, out var failure);

            if (surface is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                int working = surface.ChainFormat;

                // The preference is a field, not a chain change: nothing is reallocated by setting it.
                surface.HdrPreference = HdrPreference.Auto;
                Assert.AreEqual(working, surface.ChainFormat, "setting the preference does not touch the chain");

                surface.RenegotiateOutput();
                Assert.AreEqual(PresentRefusal.PathNotHdr, Refusal(surface, PresentRung.ScRgb), "this machine has no HDR path, so the path is why");

                // And it is still the preference that gets there, not a forgotten answer.
                surface.HdrPreference = HdrPreference.SdrOnly;
                surface.RenegotiateOutput();
                Assert.AreEqual(PresentRefusal.SdrRequested, Refusal(surface, PresentRung.ScRgb), "the renegotiation used the preference");

                double worst = 0;

                for (int frame = 0; frame < 8; frame++)
                {
                    // wall-clock-exempt: the 1500 ms ceiling below catches a frame wedged behind the
                    // settle window, not a slow runner - a software-rasterised frame here is single-digit
                    // milliseconds, so the margin is two orders of magnitude.
                    var present = Stopwatch.StartNew();
                    Assert.AreEqual(Win32PresentResult.Presented, surface.Present(), $"frame {frame} went out");
                    present.Stop();
                    worst = Math.Max(worst, present.Elapsed.TotalMilliseconds);
                }

                Console.WriteLine($"8 frames after a preference change: worst {worst:F2} ms");
                Assert.IsTrue(worst < 1500, $"a frame took {worst:F2} ms while the preference settled");
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    /// <summary>The refusal recorded against one rung by the live surface, or null.</summary>
    private static PresentRefusal? Refusal(Win32D3D12Surface surface, PresentRung rung) =>
        surface.Negotiation.Rejections.FirstOrDefault(rejection => rejection.Rung == rung) is { } rejection &&
        surface.Negotiation.Rejections.Any(item => item.Rung == rung && item.Refusal == rejection.Refusal)
            ? rejection.Refusal
            : null;

    [TestMethod]
    public void ASizeBurstNeverBlocksTheMessagePump()
    {
        // The rule next to the frame rule: the message pump is never blocked by the renderer. A slow
        // renderer drops frames and looks choppy; a blocked pump stops the window being moved, stops
        // hover states and stops clicks - which is what the reader described. So the assertion is not
        // that a resize is fast, it is that messages keep being serviced throughout a burst.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir size burst", 0x00CF0000, 0, 0, 640, 480, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, 1024, 600, out var failure);

            if (surface is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                const int Burst = 120;
                const uint Tick = 0x0400 + 1;

                // wall-clock-exempt: printed, never asserted - the burst's total is a figure for the
                // design note rather than a threshold.
                var ticked = Stopwatch.StartNew();
                double worstGap = 0;
                long lastTick = 0;
                double worstSize = 0;

                for (int step = 0; step < Burst; step++)
                {
                    // A message that stands in for input: if the renderer is holding the thread, this
                    // is what does not arrive while the user drags an edge.
                    PostMessageW(hwnd, Tick, IntPtr.Zero, IntPtr.Zero);

                    var resize = Stopwatch.StartNew(); // wall-clock-exempt: printed, never asserted
                    Assert.IsTrue(surface.Resize(1024 + (step * 4), 600 + (step * 2)), $"size change {step} succeeded");
                    resize.Stop();

                    worstSize = Math.Max(worstSize, resize.Elapsed.TotalMilliseconds);

                    // Pump what is waiting, the way a real loop does between frames.
                    while (PeekMessageW(out var message, hwnd, 0, 0, 1))
                    {
                        if (message.message == Tick)
                        {
                            // wall-clock-exempt: the 250 ms bound below is a pump that stopped being
                            // serviced, not a slow machine - a serviced message costs microseconds.
                            long now = Stopwatch.GetTimestamp();
                            if (lastTick != 0)
                            {
                                worstGap = Math.Max(worstGap, (now - lastTick) * 1000.0 / Stopwatch.Frequency);
                            }

                            lastTick = now;
                        }

                        TranslateMessage(ref message);
                        DispatchMessageW(ref message);
                    }
                }

                ticked.Stop();

                Console.WriteLine($"burst: {Burst} size changes in {ticked.Elapsed.TotalMilliseconds:F0} ms, worst size change {worstSize:F1} ms, worst gap between serviced messages {worstGap:F1} ms");

                // The interval a stuck pump would show up in: a blocked thread produces gaps the length
                // of the block, so 250 ms of silence in the middle of a burst is the failure this pins.
                Assert.IsTrue(worstGap < 250, $"messages went unserviced for {worstGap:F1} ms");
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    [TestMethod]
    public void EveryColourInsideTheSdrGamutSurvivesTheHdrChain()
    {
        // The requirement this layer has to meet, in the reader's terms: a colour an application can paint
        // today must not move when the window opts into HDR. The whole chain is a round trip on the SDR
        // range - sRGB into the working surface, the tone map, the scRGB scale, the chain - and that round
        // trip has to be the identity to within one 8-bit code. Above 1x there is no SDR reference, so
        // headroom is the only place HDR is allowed to differ.
        //
        // A palette rather than a few samples, because the colour that exposed this was a blue-grey and
        // every earlier test used a neutral or a saturated primary - and a saturated primary is nearly
        // invariant under the very mistake that moved it. The catalogue test in
        // EveryPagePaintsTheSameColourInBothSurfaces is what closes the gap this palette leaves.
        var capabilities = new DisplayCapabilities(
            PresentColorSpaceSupport.Unknown,
            new DisplayLuminance(80, 390, 390),
            new DisplayColorDescription(
                bitsPerColor: 10,
                DisplayColorSpace.RgbFullG10NoneP709,
                new DisplayChromaticity(0.708, 0.292),
                new DisplayChromaticity(0.170, 0.797),
                new DisplayChromaticity(0.131, 0.046),
                new DisplayChromaticity(0.3127, 0.3290)),
            sdrWhiteLevelNits: 204);

        var toneMap = ToneMap.For(capabilities);
        var scRgb = PresentNegotiation.Of(PresentRung.ScRgb, PresentColorSpaceSupport.Unknown, []);
        using var filter = Win32PresentConversion.Filter(scRgb, toneMap, capabilities.SdrWhiteLevelNits);
        Assert.IsNotNull(filter, "the scRGB rung's filter compiles");

        double scale = Win32PresentConversion.ScRgbScale(capabilities.SdrWhiteLevelNits!.Value);
        var palette = Palette();

        foreach (var colour in palette)
        {
            byte[] sdr = ThroughSdr(colour);
            byte[] hdr = ThroughScRgb(colour, filter!, scale);

            // One assertion for every alpha, including the translucent ones: the container change is what
            // makes this true. A scrim used to blend in linear light on the working surface and therefore
            // legitimately land somewhere else than the same scrim on an 8-bit surface; now the working
            // surface holds the same sRGB encoding as the surface being compared against, so a 50% scrim is
            // the same half-and-half it always was, and the round trip through the tone map, the scale and
            // the chain is the identity for it too.
            Assert.IsTrue(
                Math.Abs(hdr[0] - sdr[0]) <= 1 && Math.Abs(hdr[1] - sdr[1]) <= 1 && Math.Abs(hdr[2] - sdr[2]) <= 1,
                $"{Describe(colour)} came back as {sdr[0]},{sdr[1]},{sdr[2]} on the SDR rung and {hdr[0]},{hdr[1]},{hdr[2]} through the HDR chain");
        }
    }

    /// <summary>The colours every application can paint today, and the ones that exposed this.</summary>
    private static SKColor[] Palette()
    {
        var colours = new List<SKColor>
        {
            new(49, 54, 61),
            new(54, 54, 61),
            new(61, 54, 49),
            new(0, 0, 255),
            new(128, 128, 128),
        };

        foreach (byte step in (byte[])[0, 64, 128, 191, 255])
        {
            colours.Add(new SKColor(step, step, step));
            colours.Add(new SKColor(step, step, (byte)Math.Min(255, step + 12)));
            colours.Add(new SKColor(step, step, (byte)Math.Max(0, step - 12)));
        }

        colours.AddRange(
        [
            new SKColor(255, 0, 0), new SKColor(0, 255, 0), new SKColor(0, 0, 255),
            new SKColor(255, 255, 0), new SKColor(0, 255, 255), new SKColor(255, 0, 255),
        ]);

        // Every colour again under the alphas the translucent chrome uses.
        return [.. colours, .. colours.Select(c => c.WithAlpha(128)), .. colours.Select(c => c.WithAlpha(64))];
    }

    private static string Describe(SKColor colour) => $"{colour.Red},{colour.Green},{colour.Blue} at alpha {colour.Alpha}";

    /// <summary>The colour through the SDR rung: an 8-bit sRGB surface presented into an sRGB chain.</summary>
    private static byte[] ThroughSdr(SKColor colour)
    {
        using var working = SKSurface.Create(WorkingColorSpace.Sdr.CreateImageInfo(16, 16));
        Assert.IsNotNull(working, "the SDR working surface was created");

        working!.Canvas.Clear(SKColors.Black);
        working.Canvas.DrawRect(new SKRect(0, 0, 16, 16), new SKPaint { Color = colour, IsAntialias = false });

        using var target = SKSurface.Create(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        Assert.IsNotNull(target, "the SDR chain's target was created");

        target!.Canvas.Clear(SKColors.Black);
        target.Canvas.DrawImage(working.Snapshot(), 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), new SKPaint { BlendMode = SKBlendMode.Src });
        return Bytes(target);
    }

    /// <summary>
    /// The colour through the HDR chain: the half-float working surface, the tone map and the scRGB scale
    /// into a chain tagged the way scRGB is, and then back out the way the display reads it.
    /// </summary>
    private static byte[] ThroughScRgb(SKColor colour, SKColorFilter filter, double scale)
    {
        using var working = SKSurface.Create(WorkingColorSpace.ExtendedColorSpace is null
            ? default
            : new SKImageInfo(16, 16, WorkingColorSpace.ColorType, SKAlphaType.Premul, WorkingColorSpace.ExtendedColorSpace));
        Assert.IsNotNull(working, "the half-float working surface was created");

        working!.Canvas.Clear(SKColors.Black);
        working.Canvas.DrawRect(new SKRect(0, 0, 16, 16), new SKPaint { Color = colour, IsAntialias = false });

        using var target = SKSurface.Create(new SKImageInfo(16, 16, SKColorType.RgbaF16, SKAlphaType.Premul, Win32PresentConversion.ScRgbSpace));
        Assert.IsNotNull(target, "the scRGB target was created");

        target!.Canvas.Clear(SKColors.Black);
        target.Canvas.DrawImage(
            working.Snapshot(),
            0f,
            0f,
            new SKSamplingOptions(SKFilterMode.Nearest),
            new SKPaint { BlendMode = SKBlendMode.Src, ColorFilter = filter });

        // What the display does with those values: one scRGB unit is 80 nits, so the chain's value over
        // the path's own white is the light the reader sees, and this is where the scale is undone. The
        // pixels are read raw rather than through GetPixel, which would convert them to sRGB bytes first
        // and hide the value the chain actually holds.
        using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.RgbaF16, SKAlphaType.Premul, Win32PresentConversion.ScRgbSpace));
        target.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);

        ReadOnlySpan<byte> pixels = bitmap.GetPixelSpan();
        int offset = ((8 * 16) + 8) * 8;

        float red = (float)BitConverter.Int16BitsToHalf(BitConverter.ToInt16(pixels.Slice(offset, 2)));
        float green = (float)BitConverter.Int16BitsToHalf(BitConverter.ToInt16(pixels.Slice(offset + 2, 2)));
        float blue = (float)BitConverter.Int16BitsToHalf(BitConverter.ToInt16(pixels.Slice(offset + 4, 2)));

        return
        [
            Encode(red / (float)scale),
            Encode(green / (float)scale),
            Encode(blue / (float)scale),
        ];
    }

    private static byte[] Bytes(SKSurface surface)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        surface.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);
        var pixel = bitmap.GetPixel(8, 8);
        return [pixel.Red, pixel.Green, pixel.Blue];
    }

    /// <summary>The sRGB transfer function, applied the way a display applies it.</summary>
    private static byte Encode(float linear)
    {
        double value = Math.Clamp(linear, 0f, 1f);
        double encoded = value <= 0.0031308 ? 12.92 * value : (1.055 * Math.Pow(value, 1.0 / 2.4)) - 0.055;
        return (byte)Math.Round(Math.Clamp(encoded, 0.0, 1.0) * 255.0);
    }
    [TestMethod]
    public void AWindowMovedBetweenOutputsKeepsPaintingWhicheverWayItGoes()
    {
        // The reader's own matrix: every move that worked was a move that changed nothing or moved down,
        // and the one that failed was the first move that had to upgrade. The cause is structural - a
        // chain reallocation releases the window's retained surface before the driver will let the
        // chain's buffers go, and the renegotiation path never rebuilt it, so the window kept a chain it
        // could present through and had nothing to present - and this test asserts the guarantee rather
        // than the cause: frames keep going out across the move, in both directions, and the working
        // surface ends where the preference and the destination display say it should.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir move both ways", 0x00CF0000, 0, 0, 640, 480, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        PresentChainFormat? forcedBefore = Win32D3D12Surface.ForcedPresentChain;

        D3D12.AllowSoftwareAdapter = true;

        try
        {
            // Created on a display that reports no HDR path with the preference on automatic: the surface
            // is the 8-bit one, because that is all this display can use. This is the reader's third case.
            Win32D3D12Surface.ForcedPresentChain = null;
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, adapterKey: null, 640, 480, HdrPreference.Auto, displayCanPresentHdr: false, out var failure);

            if (surface is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                Assert.AreEqual(WorkingColorSpace.Sdr.Name, surface.WorkingSurfaceName, "auto buys nothing on a display with no HDR path");

                for (int frame = 0; frame < 3; frame++)
                {
                    Assert.AreEqual(Win32PresentResult.Presented, surface.Present(), $"frame {frame} went out before the move");
                }

                // The upgrade. Which higher chain this machine can build is its own question - a software
                // rasteriser is not obliged to give one - so it is measured here and reported, and the
                // upgrade direction is asserted only where there is something to upgrade to.
                PresentChainFormat? higher = null;

                foreach (var candidate in (PresentChainFormat[])[PresentChainFormat.Rgb10a2Unorm, PresentChainFormat.Rgba16Float])
                {
                    Win32D3D12Surface.ForcedPresentChain = candidate;
                    var probe = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, adapterKey: null, 64, 64, HdrPreference.Auto, displayCanPresentHdr: true, out _);

                    if (probe is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (probe.ChainFormat == candidate.DxgiFormat())
                        {
                            higher = candidate;
                        }
                    }
                    finally
                    {
                        probe.Dispose();
                    }

                    if (higher is not null)
                    {
                        break;
                    }
                }

                Console.WriteLine(higher is { } format
                    ? $"this adapter builds a {PresentNegotiation.FormatName(format)} flip chain, so both directions are exercised"
                    : "this adapter builds no chain above 8-bit, so only the downgrade direction is exercised");

                if (higher is { } target)
                {
                    // Arriving on a display with an HDR path. The chain changes format, which releases the
                    // retained surface, and the surface must come back in the linear space.
                    Win32D3D12Surface.ForcedPresentChain = target;
                    surface.RenegotiateOutput(displayCanPresentHdr: true);

                    for (int frame = 0; frame < 8; frame++)
                    {
                        Assert.AreEqual(
                            Win32PresentResult.Presented,
                            surface.Present(),
                            $"frame {frame} went out after the move onto a display with an HDR path");
                    }

                    Assert.AreEqual(
                        WorkingColorSpace.Extended.Name,
                        surface.WorkingSurfaceName,
                        "the rung and the working surface upgrade together: an automatic window on an HDR display is linear");
                }
                else
                {
                    // No chain above 8-bit on this adapter, so the move cannot reallocate the chain here at
                    // all: what is exercised is that the rung keeps presenting through it and that the
                    // surface decision follows the display rather than being skipped when the chain cannot
                    // change. The reallocation's own failure path is the other half of the same rule and is
                    // covered where a machine can build a second format.
                    Win32D3D12Surface.ForcedPresentChain = PresentChainFormat.Rgba16Float;
                    surface.RenegotiateOutput(displayCanPresentHdr: true);

                    for (int frame = 0; frame < 8; frame++)
                    {
                        Assert.AreEqual(
                            Win32PresentResult.Presented,
                            surface.Present(),
                            $"frame {frame} went out after an upgrade this adapter could not build a chain for");
                    }
                }

                Win32D3D12Surface.ForcedPresentChain = null;

                // And back, which the reader reports working - and which is the direction that stays a
                // reallocation even when this machine cannot build the other one.
                surface.RenegotiateOutput(displayCanPresentHdr: false);
                surface.RenegotiateOutput(displayCanPresentHdr: true);

                Assert.AreEqual(WorkingColorSpace.Extended.Name, surface.WorkingSurfaceName, "a display with an HDR path buys the float surface back");

                for (int frame = 0; frame < 8; frame++)
                {
                    Assert.AreEqual(Win32PresentResult.Presented, surface.Present(), $"frame {frame} went out after the move back onto the HDR display");
                }

                surface.RenegotiateOutput(displayCanPresentHdr: false);

                Assert.AreEqual(WorkingColorSpace.Sdr.Name, surface.WorkingSurfaceName, "moving to a display with no HDR path releases the float surface");

                for (int frame = 0; frame < 8; frame++)
                {
                    Assert.AreEqual(Win32PresentResult.Presented, surface.Present(), $"frame {frame} went out after leaving the HDR display");
                }
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            Win32D3D12Surface.ForcedPresentChain = forcedBefore;
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }
    [TestMethod]
    public void AnUpgradeThatCannotBeAdoptedNeverStopsTheFrames()
    {
        // The rule: frames are never delayed by capability negotiation. Here the ladder is pointed at a
        // rung this machine cannot build a chain in, so every attempt falls back to the chain that
        // already works. Frames must keep going out on it, at their own pace, and the chain must not
        // flicker to something unverified in between - an SDR frame is a valid steady state for as long
        // as the upgrade takes, and a wrong-colour frame is worse than an old one.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir upgrade", 0x00CF0000, 0, 0, 640, 480, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;
        var forced = Win32D3D12Surface.ForcedPresentChain;
        Win32D3D12Surface.ForcedPresentChain = PresentChainFormat.Rgba16Float;

        try
        {
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, 640, 480, out var failure);

            if (surface is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                int working = surface.ChainFormat;
                double slowest = 0;

                for (int frame = 0; frame < 12; frame++)
                {
                    // wall-clock-exempt: the 1500 ms ceiling below catches a frame held up by the
                    // settle window, not a slow runner.
                    var present = System.Diagnostics.Stopwatch.StartNew();
                    var result = surface.Present();
                    present.Stop();

                    slowest = Math.Max(slowest, present.Elapsed.TotalMilliseconds);

                    Assert.AreEqual(Win32PresentResult.Presented, result, $"frame {frame} went out");
                    Assert.AreEqual(working, surface.ChainFormat, $"frame {frame} presented on the chain that works");

                    // The posted renegotiation, between frames, exactly where the window backend runs
                    // it. It cannot adopt anything here, and that must not cost a frame.
                    surface.RenegotiateOutput();
                }

                Console.WriteLine($"12 frames with an unadoptable upgrade between each: slowest {slowest:F2} ms");

                // Above a software rasteriser's own pacing wait and well below the settle window's
                // ceiling, so a frame held up by the watch would fail this and pacing would not.
                Assert.IsTrue(slowest < 1500, $"the slowest frame took {slowest:F2} ms");
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            Win32D3D12Surface.ForcedPresentChain = forced;
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    [TestMethod]
    public void ASizeChangeDecidesNothingAndCreatesNoChain()
    {
        // A resize drag delivers one WM_SIZE per step. The size path must reallocate the chain in the
        // format it already has and decide nothing: it once re-entered the ladder, and the ladder asks
        // the output by building a throwaway chain per rung, so every step of every resize drag created
        // and destroyed three chains on top of the reallocation it was going to do anyway.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir resize cost", 0x00CF0000, 0, 0, 640, 480, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, 1024, 600, out var failure);

            if (surface is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                // What one ladder evaluation costs, measured: one throwaway chain, reshaped into each
                // rung's format, plus the output query. This is what a resize drag used to pay per
                // WM_SIZE.
                int created = Win32D3D12Surface.SwapChainsCreated;
                Win32PresentProbe.ResetCounters();
                surface.RenegotiateOutput();

                Assert.AreEqual(1, Win32PresentProbe.ChainProbes, "one ladder evaluation makes one throwaway chain");
                Assert.AreEqual(1, Win32PresentProbe.LadderEvaluations, "and evaluates the ladder once");
                Assert.AreEqual(1, Win32PresentProbe.ChainsCreated, "which is one chain creation");
                Assert.AreEqual(created, Win32D3D12Surface.SwapChainsCreated, "and none on the window's own chain");

                // And what a hundred size changes cost: one reallocation each, no chain, no decision.
                Win32PresentProbe.ResetCounters();
                created = Win32D3D12Surface.SwapChainsCreated;

                // wall-clock-exempt: printed, never asserted - the cost of a hundred size changes is
                // a figure that goes in the log, and the assertions beside it count chains.
                var timer = System.Diagnostics.Stopwatch.StartNew();

                for (int step = 0; step < 100; step++)
                {
                    Assert.IsTrue(surface.Resize(1024 + (step * 8), 600 + (step * 4)), $"resize {step} succeeded");
                }

                timer.Stop();

                Console.WriteLine($"100 size changes at 1024x600: {timer.Elapsed.TotalMilliseconds:F1} ms total, {timer.Elapsed.TotalMilliseconds / 100:F2} ms each");
                Assert.AreEqual(0, Win32PresentProbe.ChainProbes, "a size change probes nothing");
                Assert.AreEqual(0, Win32PresentProbe.LadderEvaluations, "a size change decides nothing");
                Assert.AreEqual(0, Win32PresentProbe.ChainsCreated, "and creates none of its own");
                Assert.AreEqual(created, Win32D3D12Surface.SwapChainsCreated, "a size change creates no chain");
                Assert.AreEqual(87, surface.ChainFormat, "and keeps the format it already presented in");

                // The figure the table quotes: one size change at 4K on this machine.
                var large = System.Diagnostics.Stopwatch.StartNew(); // wall-clock-exempt: printed, never asserted
                Assert.IsTrue(surface.Resize(3840, 2160), "the 4K resize succeeded");
                large.Stop();

                Console.WriteLine($"one size change to 3840x2160: {large.Elapsed.TotalMilliseconds:F2} ms");
                Assert.AreEqual(0, Win32PresentProbe.ChainProbes, "and still probes nothing at 4K");
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    [TestMethod]
    public void ADragAcrossASeamAsksForOneRenegotiation()
    {
        // The rule the drag fix rests on: WM_MOVE fires for every step of a drag, so the decision to
        // renegotiate is taken on hundreds of them and must be free. Only the first move that lands on
        // a different monitor may ask for the ladder, and a drag back and forth across the seam asks
        // once per crossing.
        var gate = new Win32PresentMoveGate();
        var left = new IntPtr(0x1001);
        var right = new IntPtr(0x1002);

        gate.Reset(left);

        int asked = 0;

        for (int step = 0; step < 400; step++)
        {
            if (gate.Move(left))
            {
                asked++;
            }
        }

        Assert.AreEqual(0, asked, "a drag within one display asks for nothing");

        for (int step = 0; step < 400; step++)
        {
            if (gate.Move(right))
            {
                asked++;
            }
        }

        Assert.AreEqual(1, asked, "a drag onto the other display asks once, not once per move");
        Assert.AreEqual(1, gate.Renegotiations, "and the gate counted the same single change");
        Assert.AreEqual(right, gate.Monitor, "the gate records where the window ended up");

        for (int step = 0; step < 400; step++)
        {
            if (gate.Move(left))
            {
                asked++;
            }
        }

        Assert.AreEqual(2, asked, "dragging back asks once more");
    }

    [TestMethod]
    public void TheMoveGateNoticesASeamBetweenDisplaysOfTheSameSize()
    {
        // Two identical panels side by side have the same rectangle, so only the monitor handle tells
        // them apart. The gate compares handles and nothing else.
        var gate = new Win32PresentMoveGate();

        gate.Reset(new IntPtr(0x2001));

        Assert.IsTrue(gate.Move(new IntPtr(0x2002)), "a different handle is a different display");
        Assert.IsFalse(gate.Move(new IntPtr(0x2002)), "the same handle again is the same display");
    }

    [TestMethod]
    public void ARenegotiationIsCheapEnoughForADrag()
    {
        // A drag across the seam between two displays renegotiates once. What that costs the UI thread
        // is the number this exists to keep honest: the first version probed each rung by resizing the
        // live chain into that rung's format - three release-and-reallocate cycles of three buffers at
        // window size, ~200 MB of churn at 4K in F16 - and then resized a fourth time to land.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir renegotiate cost", 0x00CF0000, 0, 0, 640, 480, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, 3840, 2160, out var failure);

            if (surface is null)
            {
                Assert.Inconclusive(failure);
                return;
            }

            try
            {
                surface.RenegotiateOutput();

                // wall-clock-exempt: the 100 ms bound below catches a per-rung chain rebuild on the UI
                // thread, which was ~200 MB of churn, not a slow runner - one throwaway chain costs a
                // few milliseconds.
                var timer = System.Diagnostics.Stopwatch.StartNew();

                for (int index = 0; index < 5; index++)
                {
                    surface.RenegotiateOutput();
                }

                timer.Stop();

                double each = timer.Elapsed.TotalMilliseconds / 5;

                Console.WriteLine($"renegotiate 3840x2160: {each:F2} ms per call (DXGI format {surface.ChainFormat}), one throwaway chain in three formats, no reallocation");
                Assert.IsTrue(each < 100, $"a renegotiation costs {each:F2} ms on the UI thread");

                // The one reallocation the design still owes, measured rather than described: a chain
                // change releases three buffers and allocates three more, and at 4K in F16 that is the
                // largest single cost anywhere in this path. It now happens once, after the drag has
                // settled, instead of once per rung considered while the pointer is still moving.
                // And the reallocation itself, on its own: going back to 4K from another size is three
                // buffers released and three allocated, with nothing else in the measurement that a
                // rung change does not also pay. A rung change on the drag path costs this once.
                //
                // It is measured in the 8-bit format, not in F16, because this machine cannot make an
                // F16 flip chain at all - Microsoft Basic Render Driver answers E_ACCESSDENIED for
                // every chain description it was offered, including on a window with no chain of its
                // own - so there is no F16 chain here to grow. The F16 case moves exactly twice the
                // bytes through the same call, and the figure below is labelled with the format it was
                // taken in rather than scaled into an estimate.
                surface.Resize(1920, 1080);

                var allocate = System.Diagnostics.Stopwatch.StartNew(); // wall-clock-exempt: printed, never asserted
                bool resized = surface.Resize(3840, 2160);
                allocate.Stop();

                Console.WriteLine($"one 4K 8-bit size change: {allocate.Elapsed.TotalMilliseconds:F2} ms (F16 moves twice the bytes)");
                Assert.IsTrue(resized, "the 4K chain came back");

                // No bound is asserted here, on purpose: this is Microsoft Basic Render Driver, where
                // ResizeBuffers plus the retained-surface rebuild at 4K takes about a second and twice
                // that in F16. What the drag fix promises is not that a reallocation got cheap - it did
                // not - but that it happens once, after the pointer stops, and only when the rung or
                // the size actually changed. The 4.5 ms above is the figure for the negotiation that
                // decides; this one is the figure for the single change it may still ask for.
            }
            finally
            {
                surface.Dispose();
            }
        }
        finally
        {
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    [TestMethod]
    public void TheReportSaysSomethingOnAMachineWithNoDisplay()
    {
        // The deliverable is a command a reader runs on their own hardware, so it must answer on
        // hardware it cannot reach as well: an inconclusive report is still a report.
        string report = Win32PresentReport.Describe();

        Assert.IsFalse(string.IsNullOrWhiteSpace(report));
        StringAssert.Contains(report, "Kolvir present ladder");
        StringAssert.Contains(report, "RGB_FULL_G10_NONE_P709", "the colour spaces the report asks about are named");
    }

    [TestMethod]
    public void AChainKeepsTheNegotiatedFormatAcrossAResize()
    {
        // The memory table's formats, driven on whatever adapter this machine has. A rung that
        // changed the chain's format must not fall back to the default on the next resize, which is
        // the one thing that would silently hand back the memory a higher rung just spent.
        Assert.IsTrue(D3D12.IsAvailable, "dxgi.dll and d3d12.dll are present");

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir present ladder", 0x00CF0000, 0, 0, 320, 200, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        PresentChainFormat? forcedBefore = Win32D3D12Surface.ForcedPresentChain;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            foreach (var format in (PresentChainFormat[])[PresentChainFormat.Bgra8Unorm, PresentChainFormat.Rgb10a2Unorm, PresentChainFormat.Rgba16Float])
            {
                Win32D3D12Surface.ForcedPresentChain = format;

                var surface = Win32D3D12Surface.TryCreate(hwnd, Win32D3D12Probe.Instance, 320, 200, out var failure);

                if (surface is null)
                {
                    Assert.Inconclusive(failure);
                    return;
                }

                try
                {
                    Assert.AreEqual(
                        format.DxgiFormat(),
                        surface.ChainFormat,
                        $"the chain really is in {PresentNegotiation.FormatName(format)}");

                    Assert.AreEqual(format, surface.Negotiation.Format, "and the negotiation says so");
                    StringAssert.Contains(surface.Negotiation.Describe(), "forced");

                    surface.Surface!.Canvas.Clear(new SKColor(20, 40, 90));
                    Assert.AreEqual(Win32PresentResult.Presented, surface.Present(), $"{format} presented a frame");

                    Assert.IsTrue(surface.Resize(360, 220), $"{format} resized");

                    Assert.AreEqual(
                        format.DxgiFormat(),
                        surface.ChainFormat,
                        $"the resize kept {PresentNegotiation.FormatName(format)} rather than reverting to the default");

                    Assert.AreEqual(Win32PresentResult.Presented, surface.Present(), $"{format} presented again after the resize");
                }
                finally
                {
                    surface.Dispose();
                }
            }
        }
        finally
        {
            Win32D3D12Surface.ForcedPresentChain = forcedBefore;
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }
}
