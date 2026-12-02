using SkiaSharp;

namespace Kolvir.Backend.Win32.HdrDiagnostics;

/// <summary>
/// What the demo and the tests install to watch the present path: the resize trace, and the colour probe
/// that prints one pixel per frame.
/// </summary>
/// <remarks>
/// <para>
/// This type is the whole of <c>Kolvir.Backend.Win32.HdrDiagnostics</c>' side of the seam. <c>Kolvir.Backend.Win32</c>
/// measures and calls; this formats and prints; and because nothing that ships references the assembly
/// this file is in, an application that installs no observer has none of it in its image.
/// </para>
/// <para>
/// The colour probe is a switch rather than a default for the reason it always was: it prints a line per
/// frame, which is worth reading when a colour is being chased and noise in any other run.
/// </para>
/// </remarks>
internal sealed class Win32PresentDiagnosticsObserver : IWin32PresentObserver
{
    private readonly bool _frameColours = IsFrameColours();

    /// <inheritdoc />
    public bool WantsFrameColours => _frameColours;

    /// <inheritdoc />
    public void Sized() => Win32ResizeTrace.Sized();

    /// <inheritdoc />
    public void Queued() => Win32ResizeTrace.Queued();

    /// <inheritdoc />
    public void Frame(
        int width,
        int height,
        double paintMilliseconds,
        double submitMilliseconds,
        double waitMilliseconds,
        bool waitHitBound,
        double presentMilliseconds,
        bool resizing,
        bool presented) =>
        Win32ResizeTrace.Frame(width, height, paintMilliseconds, submitMilliseconds, waitMilliseconds, waitHitBound, presentMilliseconds, resizing, presented);

    /// <inheritdoc />
    public void Painted(double milliseconds) => Win32ResizeTrace.Painted(milliseconds);

    /// <inheritdoc />
    public void Presented(double milliseconds) => Win32ResizeTrace.Presented(milliseconds);

    /// <inheritdoc />
    public void Moved(string from, string to, string previous, string chosen, bool reallocated, bool retained, bool chain) =>
        Win32ResizeTrace.Moved(from, to, previous, chosen, reallocated, retained, chain);

    /// <inheritdoc />
    public void Started(HdrPreference preference, string surface, string? note) =>
        Win32ResizeTrace.Started(preference, surface, note);

    /// <inheritdoc />
    public void Preference(HdrPreference from, HdrPreference to, bool adopted, string? surfaceBefore, string? surfaceAfter, string? note) =>
        Win32ResizeTrace.Preference(from, to, adopted, surfaceBefore, surfaceAfter, note);

    /// <inheritdoc />
    public void Configured(IntPtr waitable, uint maximumFrameLatency, uint bufferCount, string how) =>
        Win32ResizeTrace.Configured(waitable, maximumFrameLatency, bufferCount, how);

    /// <inheritdoc />
    public void Applied(int width, int height, string format, double waitMilliseconds, double resizeMilliseconds, double retainedMilliseconds) =>
        Win32ResizeTrace.Applied(width, height, format, waitMilliseconds, resizeMilliseconds, retainedMilliseconds);

    /// <inheritdoc />
    public void FrameColour(int frame, int rung, string surface, int x, int y, SKSurface working, SKSurface chain)
    {
        // Printed rather than traced: this switch exists to be read out of a console without a debugger,
        // and a trace switch left unset would silence the one measurement that was asked for.
        Console.WriteLine(
            $"kolvir colour probe | frame {frame} | rung {rung} | surface {surface} | working {ReadPixel(working, x, y)} | chain {ReadPixel(chain, x, y)}");
    }

    /// <summary>One pixel of a surface, as the sRGB bytes a reader would see.</summary>
    /// <param name="surface">The surface to read.</param>
    /// <param name="x">The column to read.</param>
    /// <param name="y">The row to read.</param>
    /// <remarks>
    /// Both surfaces are read back as sRGB bytes, so the two numbers are comparable whatever each holds:
    /// the working surface's readback undoes its own tag, and the frame's is the chain's target. A
    /// difference is the present conversion; agreement means the stage after the back buffer, which no
    /// code in this process can measure.
    /// </remarks>
    private static string ReadPixel(SKSurface surface, int x, int y)
    {
        var info = new SKImageInfo(1, 1, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(info);

        return surface.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, x, y)
            ? $"{bitmap.GetPixel(0, 0).Red},{bitmap.GetPixel(0, 0).Green},{bitmap.GetPixel(0, 0).Blue}"
            : "unreadable";
    }

    /// <summary>Reads <c>KOLVIR_COLOUR_PROBE</c>: <c>1</c> turns the per-frame pixel line on.</summary>
    private static bool IsFrameColours() => Environment.GetEnvironmentVariable("KOLVIR_COLOUR_PROBE") == "1";
}
