namespace Kolvir.Backend.Win32;

/// <summary>How a present rung's settle window ended.</summary>
internal enum PresentSettleOutcome
{
    /// <summary>The window is still open: the path has not switched yet and neither limit has passed.</summary>
    Pending,

    /// <summary>The display path is in the mode the rung needs.</summary>
    Settled,

    /// <summary>The window closed with the path still not in that mode.</summary>
    Diverged,
}

/// <summary>
/// The window over which a present rung waits for the display path to be in the mode it needs.
/// </summary>
/// <remarks>
/// <para>
/// <b>The <c>HRESULT</c> is not the answer.</b> <c>SetColorSpace1</c> succeeding means the chain
/// accepted the request; what settles afterwards is the <em>display path</em>, which flips its reported
/// mode asynchronously and which the spike watched a 4 s window (30 samples) for.
/// </para>
/// <para>
/// <b>What is checked is the path, not the chain.</b> <c>GetDesc1</c>'s <c>ColorSpace</c> describes the
/// mode the desktop composites that output in; <c>SetColorSpace1</c> describes the chain handed to the
/// compositor. They are different quantities and are expected to differ - an scRGB chain on a desktop
/// in Windows' HDR mode is colour space 1 presenting into a path reporting 12, with the compositor
/// doing the PQ conversion. Comparing the two as though they were one field is how "output still
/// reports 12" was once read as a divergence when it was the correct answer. What a rung waits for
/// here is the path being in an HDR mode at all.
/// </para>
/// <para>
/// The machine is deliberately pure: samples and elapsed time are handed in, so the whole window can
/// be tested without a display, a clock or a present.
/// </para>
/// </remarks>
internal sealed class PresentSettle
{
    /// <summary>How many re-reads the window takes before it closes with the path still not switched.</summary>
    internal const int DefaultSamples = 30;

    /// <summary>
    /// The ceiling on an open window, in milliseconds.
    /// </summary>
    /// <remarks>
    /// It is a ceiling and not a dwell: a window that agrees closes on its first read, which is the
    /// case on every display this has run on. The bound exists for the case that never agrees, and it
    /// is the spike's own observation - the display path settles within a few seconds of the desktop
    /// switching into HDR, and was watched for 4 s and 30 samples. What it protects against is
    /// claiming "settled" while Windows is still mid-switch; past it, the window reports and stops.
    /// </remarks>
    internal const double DefaultDeadlineMilliseconds = 4000;

    /// <summary>
    /// How long the window samples on every present before backing off.
    /// </summary>
    /// <remarks>
    /// The transition being watched is over within a frame or two of starting, so a window that has
    /// just opened asks every present. 250 ms is long enough to cover a desktop that is switching as
    /// the rung is set and short enough that a window that is not going to agree stops costing a
    /// read per frame quickly.
    /// </remarks>
    internal const double PerFrameMilliseconds = 250;

    /// <summary>How often the window asks once it has backed off, in milliseconds.</summary>
    internal const double BackOffMilliseconds = 500;

    private readonly int _budget;
    private readonly double _deadline;

    private PresentSettle(bool expectsHdrPath, int budget, double deadline)
    {
        ExpectsHdrPath = expectsHdrPath;
        _budget = Math.Max(1, budget);
        _deadline = deadline > 0 && double.IsFinite(deadline) ? deadline : DefaultDeadlineMilliseconds;
        LastReported = DisplayColorSpace.Unknown;
    }

    /// <summary>Whether the rung being presented expects the display path to be in an HDR mode.</summary>
    internal bool ExpectsHdrPath { get; }

    /// <summary>How the window ended, or <see cref="PresentSettleOutcome.Pending"/> while it is open.</summary>
    internal PresentSettleOutcome Outcome { get; private set; }

    /// <summary>How many re-reads were taken.</summary>
    internal int Samples { get; private set; }

    /// <summary>The elapsed time of the last re-read.</summary>
    internal double ElapsedMilliseconds { get; private set; }

    /// <summary>The last colour space the display path reported.</summary>
    internal DisplayColorSpace LastReported { get; private set; }

    /// <summary>True while the window is still open.</summary>
    internal bool IsPending => Outcome == PresentSettleOutcome.Pending;

    /// <summary>Opens a settle window for one rung, with the read taken as the rung was set.</summary>
    /// <param name="rung">The rung being presented.</param>
    /// <param name="firstRead">
    /// What the display path reported at the moment the colour space was set, which the ladder has
    /// already read to gate the rung. Passing it in is what makes the common case cost nothing: the
    /// window closes here and no watch is ever started.
    /// </param>
    /// <param name="samples">How many re-reads before the window closes anyway.</param>
    /// <param name="deadlineMilliseconds">How long the window stays open, in milliseconds.</param>
    internal static PresentSettle Begin(
        PresentRung rung,
        DisplayColorSpace firstRead,
        int samples = DefaultSamples,
        double deadlineMilliseconds = DefaultDeadlineMilliseconds)
    {
        var settle = new PresentSettle(rung != PresentRung.Sdr, samples, deadlineMilliseconds);
        settle.Sample(firstRead, 0);
        return settle;
    }

    /// <summary>
    /// Whether another read is due, given how long the window has been open.
    /// </summary>
    /// <param name="elapsedMilliseconds">Time since the colour space was set.</param>
    /// <remarks>
    /// Every present while the window is young, then every <see cref="BackOffMilliseconds"/>. Nothing
    /// here waits: a caller asks, takes a read if the answer is true, and presents the frame it was
    /// already presenting. A frame withheld for this would be a stall the user can see, and the
    /// display handles a frame presented mid-switch perfectly well.
    /// </remarks>
    internal bool IsSampleDue(double elapsedMilliseconds)
    {
        if (!IsPending)
        {
            return false;
        }

        return Samples == 0
            || elapsedMilliseconds < PerFrameMilliseconds
            || elapsedMilliseconds - ElapsedMilliseconds >= BackOffMilliseconds;
    }

    /// <summary>
    /// Records one re-read of the display path's reported colour space.
    /// </summary>
    /// <param name="reported">
    /// What the output descriptor says the <em>path</em> is in. This is not the chain's colour space
    /// and is not expected to equal it.
    /// </param>
    /// <param name="elapsedMilliseconds">Time since the colour space was set.</param>
    /// <returns>The outcome after this sample; <see cref="PresentSettleOutcome.Pending"/> until one limit passes.</returns>
    internal PresentSettleOutcome Sample(DisplayColorSpace reported, double elapsedMilliseconds)
    {
        if (!IsPending)
        {
            return Outcome;
        }

        Samples++;
        LastReported = reported;
        ElapsedMilliseconds = elapsedMilliseconds;

        if (!ExpectsHdrPath || DisplayPath.IsHdr(reported))
        {
            Outcome = PresentSettleOutcome.Settled;
            return Outcome;
        }

        if (Samples >= _budget || elapsedMilliseconds >= _deadline)
        {
            Outcome = PresentSettleOutcome.Diverged;
        }

        return Outcome;
    }

    /// <summary>The line a log or a report shows for the window.</summary>
    internal string Describe()
    {
        if (!ExpectsHdrPath)
        {
            return $"display path reports {(int)LastReported}; the SDR rung has nothing to wait for";
        }

        string path = $"display path {Describe(LastReported)}";

        return Outcome switch
        {
            PresentSettleOutcome.Settled =>
                $"{path}, in an HDR mode after {Samples} sample(s) in {ElapsedMilliseconds:F0} ms",
            PresentSettleOutcome.Diverged =>
                $"{path}, still not in an HDR mode after {Samples} sample(s) in {ElapsedMilliseconds:F0} ms - the chain accepted its colour space and the desktop did not switch",
            _ =>
                $"{path}, {Samples} sample(s) so far",
        };
    }

    /// <summary>The path's colour space in words, for the line above.</summary>
    private static string Describe(DisplayColorSpace space) =>
        DisplayPath.IsHdr(space)
            ? $"{(int)space} (HDR)"
            : $"{(int)space} (SDR)";
}
