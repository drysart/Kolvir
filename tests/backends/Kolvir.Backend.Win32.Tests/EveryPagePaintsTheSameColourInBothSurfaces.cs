using SkiaSharp;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// Every page the sample can draw, painted through a real device in both working surfaces and compared
/// pixel by pixel against the 8-bit sRGB frame the application paints today.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because a palette asserts the colours someone thought of.</b> The colour contract — a
/// colour inside the SDR range and gamut must not move when a window opts into HDR — was held by
/// <c>EveryColourInsideTheSdrGamut</c> and by a seven-colour palette in <see cref="WorkingSurfaceColourTests"/>,
/// and both passed while three separate colours on screen were wrong: the chrome, then the menu bar, then
/// the page list's selection. Every one of those was a colour somebody had not thought of. A full-frame
/// comparison over every page asserts the property for everything the toolkit can actually draw, which is
/// the difference between the two approaches, and it is the reason this test is a catalogue rather than
/// another palette: a new control that paints wrongly is caught here, by CI, instead of by a reader who
/// notices one more difference.
/// </para>
/// <para>
/// Both frames are rendered on the same device and compared against each other, so the only thing that
/// differs is the working surface. Raster is not the reference: an 8-bit raster frame and an 8-bit device
/// frame already differ on a thousand pixels of a blurred panel, which is a pipeline difference rather
/// than a colour one, and comparing across pipelines was itself a wrong reading once.
/// </para>
/// <para>
/// A failure names the page, the number of pixels that moved, the box they moved in and the worst pair of
/// codes, so the report points at a control rather than at a colour. It fails rather than reporting: the
/// container change removed the defect this test was written to tolerate.
/// </para>
/// </remarks>
[TestClass]
public sealed class EveryPagePaintsTheSameColourInBothSurfaces
{
    /// <summary>Big enough to lay out every control on every page the way a reader sees it.</summary>
    private const int Width = 1000;
    private const int Height = 700;

    /// <summary>
    /// One code per channel, plus the coverage rounding an antialiased edge is allowed. Measured across
    /// every page this compares - 74 of the 77 the sample has, the three exclusions above being animated or
    /// surface-dependent rather than colours: the worst any page moves is two codes, and it moves there on
    /// the antialiased edges of the caption-button glyphs - sixteen pixels of the chrome, opaque, all three
    /// channels by one or two - because the 8-bit path quantises a partial-coverage blend to whole codes and
    /// the half-float path keeps the fraction and rounds once. A solid fill, a scrim and a border all land on
    /// zero. Three codes anywhere is therefore a colour and not this, which is why the test fails rather
    /// than reports.
    /// </summary>
    private const int Tolerance = 2;

    /// <summary>
    /// Pages whose content moves between two captures, so a frame-to-frame comparison measures the clock
    /// rather than the colour. Named rather than skipped quietly, so the exclusion is visible.
    /// <c>gif-out-of-view</c> belongs here too: its GIF is playing while the page is shown, so the two
    /// captures can land on different spinner frames even before its scroll cycle moves.
    /// </summary>
    private static readonly string[] Animated = ["animated-gif", "animated-webp", "gif-out-of-view"];

    /// <summary>
    /// Pages whose content carries the wall clock, so two captures at different moments are different
    /// pictures by design. The lazy layout page stamps each row with the time it first laid out.
    /// </summary>
    private static readonly string[] TimeDependent = ["lazy-layout"];

    /// <summary>
    /// Pages whose content is the answer about the working surface, so they are required to differ: this
    /// one draws the present negotiation it is running on, which is a different picture by design.
    /// </summary>
    private static readonly string[] DrawnFromTheSurface = ["hdr-present-path"];

    [TestMethod]
    public void NoPagePaintsAColourDifferentlyOnTheHalfFloatSurface()
    {
        WithDevice((skia, device) =>
        {
            var moved = new List<string>();
            var excluded = new List<string>();

            for (int index = 0; index < Kolvir.Demo.DemoUi.Pages.Count; index++)
            {
                string page = Kolvir.Demo.DemoUi.Pages[index];

                if (Animated.Contains(page) || DrawnFromTheSurface.Contains(page) || TimeDependent.Contains(page))
                {
                    excluded.Add($"{page}: {(Animated.Contains(page) ? "frames move between captures" : TimeDependent.Contains(page) ? "timestamps are taken when each row first lays out" : "draws the surface it is running on")}");
                    continue;
                }

                // Both frames on the device, so the only thing that differs is the working surface: this is
                // the reader's own comparison, SdrOnly against Auto on one display. Raster is not the
                // reference here - an 8-bit raster frame and an 8-bit device frame already differ on a
                // thousand pixels of a blurred panel, which is a pipeline difference, not a colour one.
                byte[] expected = Kolvir.Demo.DemoUi.CapturePixels(Width, Height, index, WorkingColorSpace.Sdr, HdrPreference.SdrOnly, info => Device(skia, info));
                byte[] measured = Kolvir.Demo.DemoUi.CapturePixels(Width, Height, index, WorkingColorSpace.Extended, HdrPreference.Auto, info => Device(skia, info));

                if (Describe(page, expected, measured) is { } report)
                {
                    Console.WriteLine(report);
                    moved.Add(report);
                }
            }

            foreach (string line in excluded)
            {
                Console.WriteLine($"excluded {line}");
            }

            // Asserted, not reported. The extended surface holds the same sRGB encoding as the 8-bit one, so
            // a colour, a blend and an antialiased edge are the arithmetic they always were and the identity
            // stops depending on any conversion of ours.
            if (moved.Count > 0)
            {
                Assert.Fail(
                    $"{moved.Count} page(s) paint differently on the extended surface, on {device}:" +
                    Environment.NewLine + string.Join(Environment.NewLine, moved));
            }
        });
    }


    private static SKSurface Device(GRContext skia, SKImageInfo info) =>
        SKSurface.Create(skia, false, info, 1, GRSurfaceOrigin.TopLeft)
        ?? throw new InvalidOperationException($"the device could not allocate a {info.Width}x{info.Height} {info.ColorType} surface");

    /// <summary>
    /// Runs <paramref name="body"/> against a device, or reports the machine as unable to answer.
    /// </summary>
    /// <remarks>
    /// A machine with no device cannot answer this, and the count says so out loud rather than reporting a
    /// silent pass.
    /// </remarks>
    private static void WithDevice(Action<GRContext, string> body)
    {
        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir catalogue", 0x00CF0000, 0, 0, 64, 64, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var device = Win32D3D12Probe.Instance.TryCreate(hwnd, adapterKey: null, out var failure);

            if (device is null)
            {
                Assert.Inconclusive($"no Direct3D 12 device for this comparison: {failure}");
                return;
            }

            using (device)
            using (var skia = GRContext.CreateDirect3D(new GRD3DBackendContext
            {
                Adapter = device.Adapter,
                Device = device.Device,
                Queue = device.Queue,
            }))
            {
                if (skia is null)
                {
                    Assert.Inconclusive("the Skia context could not be created on this device");
                    return;
                }

                body(skia, device.Renderer);
            }
        }
        finally
        {
            D3D12.AllowSoftwareAdapter = allowing;
            DestroyWindow(hwnd);
        }
    }

    /// <summary>
    /// Compares two frames and returns a line naming the page, the count of moved pixels and their box, or
    /// null when they agree.
    /// </summary>
    private static string? Describe(string page, byte[] expected, byte[] measured, int tolerance = Tolerance)
    {
        if (expected.Length != measured.Length)
        {
            return $"{page}: {expected.Length} bytes against {measured.Length}";
        }

        int count = 0;
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        int worst = 0;
        string worstAt = "—";

        for (int index = 0; index + 3 < expected.Length; index += 4)
        {
            int delta = Math.Max(
                Math.Abs(expected[index] - measured[index]),
                Math.Max(Math.Abs(expected[index + 1] - measured[index + 1]), Math.Abs(expected[index + 2] - measured[index + 2])));

            if (delta <= tolerance)
            {
                continue;
            }

            // BGRA, premultiplied, top down, which is what every capture in this repository returns.
            int pixel = index / 4;
            int x = pixel % Width;
            int y = pixel / Width;

            count++;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);

            if (delta > worst)
            {
                worst = delta;
                worstAt = $"({x},{y}) {Colour(expected, index)} -> {Colour(measured, index)}";
            }
        }

        return count == 0
            ? null
            : $"{page}: {count} pixel(s) moved, box ({left},{top})-({right},{bottom}), worst {worst} code(s) at {worstAt}";
    }

    private static string Colour(byte[] frame, int index) => $"{frame[index + 2]},{frame[index + 1]},{frame[index]}";

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
