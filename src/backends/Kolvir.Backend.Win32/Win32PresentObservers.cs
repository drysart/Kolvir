using SkiaSharp;

namespace Kolvir.Backend.Win32;

/// <summary>
/// Something outside the shipping assembly that watches this backend's present path and formats what it
/// sees.
/// </summary>
/// <remarks>
/// <para>
/// <b>The backend measures; the observer prints.</b> Nothing in <c>Kolvir.Backend.Win32</c> writes a
/// report, a trace file or a console line about presenting, because a diagnostic is not something an
/// application should pay for. This interface is the seam: the numbers stay here, where they are
/// computed anyway, and the code that turns them into paragraphs lives in <c>Kolvir.Backend.Win32.HdrDiagnostics</c>,
/// which the demo and the tests reference and production does not.
/// </para>
/// <para>
/// The slot is a nullable static rather than a registration callback because NativeAOT trims by
/// reachability: with nothing in the application implementing this interface, the formatting code is not
/// in the image at all, and the only thing production pays is the null check at each call site.
/// </para>
/// <para>
/// It is internal, and <c>Kolvir.Backend.Win32.HdrDiagnostics</c> is a friend assembly. That keeps the public surface of
/// the backend to what an application legitimately wants — its present state — rather than widening it
/// for an instrument.
/// </para>
/// </remarks>
internal interface IWin32PresentObserver
{
    /// <summary>Whether the observer wants each of the first few frames' pixels handed to it.</summary>
    bool WantsFrameColours { get; }

    /// <summary>A size message was seen.</summary>
    void Sized();

    /// <summary>A rebuild was queued by a size message.</summary>
    void Queued();

    /// <summary>One presented frame.</summary>
    /// <param name="width">The client width it was drawn at.</param>
    /// <param name="height">The client height it was drawn at.</param>
    /// <param name="paintMilliseconds">The last paint the UI thread did.</param>
    /// <param name="submitMilliseconds">Time spent submitting the frame.</param>
    /// <param name="waitMilliseconds">Time spent waiting for a paced frame.</param>
    /// <param name="waitHitBound">Whether that wait reached its bound rather than a signal.</param>
    /// <param name="presentMilliseconds">How long <c>Present</c> took.</param>
    /// <param name="resizing">Whether the window is inside a size change.</param>
    /// <param name="presented">Whether the frame actually went out.</param>
    void Frame(
        int width,
        int height,
        double paintMilliseconds,
        double submitMilliseconds,
        double waitMilliseconds,
        bool waitHitBound,
        double presentMilliseconds,
        bool resizing,
        bool presented);

    /// <summary>One paint the UI thread did, so the next frame can report it.</summary>
    /// <param name="milliseconds">How long the paint took.</param>
    void Painted(double milliseconds);

    /// <summary>One present returned, and how long it took.</summary>
    /// <param name="milliseconds">The present's duration.</param>
    void Presented(double milliseconds);

    /// <summary>The window arrived on another output, or the output changed under it.</summary>
    /// <param name="from">The output it left.</param>
    /// <param name="to">The output it arrived on.</param>
    /// <param name="previous">The rung it was presenting through.</param>
    /// <param name="chosen">The rung the ladder chose there.</param>
    /// <param name="reallocated">Whether the chain was rebuilt.</param>
    /// <param name="retained">Whether the retained surface was rebuilt.</param>
    /// <param name="chain">Whether the chain's format changed.</param>
    void Moved(string from, string to, string previous, string chosen, bool reallocated, bool retained, bool chain);

    /// <summary>What creation resolved for this window's working surface.</summary>
    /// <param name="preference">The preference the window was created with.</param>
    /// <param name="surface">The working surface that preference bought, by name.</param>
    /// <param name="note">What the window said about it, or null.</param>
    void Started(HdrPreference preference, string surface, string? note);

    /// <summary>One preference change, in force or refused.</summary>
    /// <param name="from">What the application had asked for.</param>
    /// <param name="to">What the change asked for.</param>
    /// <param name="adopted">Whether the change is in force afterwards.</param>
    /// <param name="surfaceBefore">The working surface before the change, by name.</param>
    /// <param name="surfaceAfter">The working surface after it, by name.</param>
    /// <param name="note">What the window said about it, or null.</param>
    void Preference(HdrPreference from, HdrPreference to, bool adopted, string? surfaceBefore, string? surfaceAfter, string? note);

    /// <summary>A chain's configuration was applied.</summary>
    /// <param name="waitable">The frame-latency waitable object, or zero.</param>
    /// <param name="maximumFrameLatency">The latency it was set to, or zero when it was not set.</param>
    /// <param name="bufferCount">How many buffers the chain has.</param>
    /// <param name="how">What caused it: <c>created</c> or <c>resized</c>.</param>
    void Configured(IntPtr waitable, uint maximumFrameLatency, uint bufferCount, string how);

    /// <summary>One rebuild the size message asked for, with its steps separated.</summary>
    /// <param name="width">The client width it landed at.</param>
    /// <param name="height">The client height it landed at.</param>
    /// <param name="format">The chain's format, by name.</param>
    /// <param name="waitMilliseconds">Time spent waiting for a paced frame before reallocating.</param>
    /// <param name="resizeMilliseconds">Time spent in <c>ResizeBuffers</c>.</param>
    /// <param name="retainedMilliseconds">Time spent rebuilding the retained surface.</param>
    void Applied(int width, int height, string format, double waitMilliseconds, double resizeMilliseconds, double retainedMilliseconds);

    /// <summary>The same pixel as the working surface holds it and as it reaches the chain.</summary>
    /// <param name="frame">Which frame this is.</param>
    /// <param name="rung">The rung presenting, as its number.</param>
    /// <param name="surface">The working surface, by name.</param>
    /// <param name="x">The column to read — the middle of the window.</param>
    /// <param name="y">The row to read, low enough to be inside the page rather than the chrome.</param>
    /// <param name="working">The surface the window draws into.</param>
    /// <param name="chain">The back buffer it is being presented through.</param>
    void FrameColour(int frame, int rung, string surface, int x, int y, SKSurface working, SKSurface chain);
}

/// <summary>
/// The one place the present path reports to whatever is watching it, and the small amount of state the
/// frame path has to keep so that a report can be assembled later.
/// </summary>
/// <remarks>
/// Every member is a null check when nothing is watching, which is the state production runs in: this
/// type is the whole cost of the diagnostic seam to an application that installs no observer.
/// </remarks>
internal static class Win32PresentObservers
{
    /// <summary>What is watching this backend's present path, or null when nothing is.</summary>
    internal static IWin32PresentObserver? Current { get; set; }

    /// <summary>Whether an observer wants the first frames' pixels.</summary>
    internal static bool WantsFrameColours => Current is { WantsFrameColours: true };

    /// <summary>The paint duration the next frame reports.</summary>
    internal static double LastPaintMilliseconds { get; private set; }

    /// <summary>When the last size message was seen, in stopwatch ticks, or zero.</summary>
    private static long _lastSizeTicks;

    /// <summary>
    /// Whether a size message arrived within the last half second, which is how a frame is labelled as
    /// living through a resize rather than one that merely followed it.
    /// </summary>
    internal static bool SizedRecently =>
        _lastSizeTicks != 0
        && (System.Diagnostics.Stopwatch.GetTimestamp() - _lastSizeTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < 500;

    /// <summary>Records a size message, whether or not anything is watching.</summary>
    internal static void Sized()
    {
        _lastSizeTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        Current?.Sized();
    }

    /// <summary>Records a paint duration and forwards it.</summary>
    /// <param name="milliseconds">How long the paint took.</param>
    internal static void Painted(double milliseconds)
    {
        LastPaintMilliseconds = milliseconds;
        Current?.Painted(milliseconds);
    }
}
