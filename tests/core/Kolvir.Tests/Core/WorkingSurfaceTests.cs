using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// What drawing the same page into the extended working surface changes, on the rasteriser: nothing,
/// to within a code or two - and what it costs.
/// </summary>
/// <remarks>
/// <para>
/// <b>The identity assertion is the point of the change.</b> The surface stores sRGB-encoded values, so
/// a fill, a blend and an antialiased edge land on the same codes the 8-bit surface put them on. The
/// device path is where that is decided — <c>Win32ExtendedSurfaceTests</c> runs the same comparison
/// through a real Direct3D 12 context — and this one is the cheap check that catches a mistake before
/// it reaches a machine with a driver.
/// </para>
/// <para>
/// <b>Read the cost ratio with the machine in mind.</b> This runs on the CPU rasteriser, which is the
/// same arrangement the spike measured 3.0-3.2× on before a hardware run showed 1.36× at 4K and 1.40×
/// at 1080p: a CPU rasteriser pays for the eight bytes on every pixel, and a graphics card's
/// fixed-function blend absorbs most of it. The threshold this change is judged against is 1.5×, and
/// the only place it can be evaluated is hardware.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Core")]
public sealed class WorkingSurfaceTests
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const int WarmUpFrames = 2;
    private const int MeasuredFrames = 200;

    [TestMethod]
    public void TheSamePageDrawsTheSameOnBothSurfaces()
    {
        using SKSurface srgb = SKSurface.Create(WorkingColorSpace.Sdr.CreateImageInfo(Width, Height))!;
        using SKSurface extended = SKSurface.Create(WorkingColorSpace.Extended.CreateImageInfo(Width, Height))!;

        DrawScene(srgb.Canvas);
        DrawScene(extended.Canvas);

        var (mean, worst, aboveTwo) = Compare(srgb, extended);

        Console.WriteLine(
            $"render-cost fidelity {Width}x{Height}: mean {mean:F4} codes, worst {worst} codes, {aboveTwo} pixels above 2");

        // Two codes is the measured ceiling of this change: a blend landing on a code boundary that
        // half-float keeps and 8-bit discards. Anything larger is a conversion that should not be
        // there, because both surfaces store the same encoded values.
        Assert.IsTrue(worst <= 2, $"the worst pixel moved {worst} codes, which is more than quantisation");
        Assert.AreEqual(0, aboveTwo, $"{aboveTwo} pixels moved more than two codes");
        Assert.IsTrue(mean < 0.25, $"the mean difference is {mean:F4} codes per pixel, which is more than quantisation");
    }

    [TestMethod]
    public void AGradientMidpointKeepsItsPlaceOnTheExtendedSurface()
    {
        // The thing the surface change could have broken and does not: a black-to-white ramp is
        // interpolated in the encoded values on both surfaces, so mid-grey lands at the middle of the
        // bar. A linear container would have put it in the first fifth, which is why the gradient
        // expansion existed before the container changed and is gone now.
        using SKSurface srgb = SKSurface.Create(WorkingColorSpace.Sdr.CreateImageInfo(Width, 1))!;
        using SKSurface extended = SKSurface.Create(WorkingColorSpace.Extended.CreateImageInfo(Width, 1))!;

        DrawGradient(srgb.Canvas);
        DrawGradient(extended.Canvas);

        int eightBitMiddle = Code(srgb, Width / 2);
        double extendedMiddle = Stored(extended, Width / 2);

        Console.WriteLine(
            $"render-cost gradient midpoint: 8-bit code {eightBitMiddle}, extended {extendedMiddle:F4} " +
            $"(linear light there is {Srgb.Decode(extendedMiddle):F4}x, so a linear container would have read {Srgb.Encode(0.2158):F4})");

        Assert.AreEqual(128, eightBitMiddle, 2, "half-way along an sRGB ramp is code 128, as it always was");
        Assert.AreEqual(eightBitMiddle / 255.0, extendedMiddle, 0.01, "and the extended surface stores the same value");
        Assert.IsTrue(
            Math.Abs(extendedMiddle - 0.2158) > 0.2,
            "a linear container would have put the midpoint at 0.2158x of white, which this is not");
    }

    [TestMethod]
    public void TheWorkingSurfaceFillAndDrawCost()
    {
        using SKSurface srgb = SKSurface.Create(WorkingColorSpace.Sdr.CreateImageInfo(Width, Height))!;
        using SKSurface extended = SKSurface.Create(WorkingColorSpace.Extended.CreateImageInfo(Width, Height))!;

        (double baseline, double baselineP95) = Time(srgb);
        (double candidate, double candidateP95) = Time(extended);

        Console.WriteLine(
            $"render-cost {Width}x{Height} ({MeasuredFrames} frames): 8-bit sRGB p50 {baseline:F3} p95 {baselineP95:F3} ms, " +
            $"extended p50 {candidate:F3} p95 {candidateP95:F3} ms, ratio p50 {candidate / baseline:F2}x p95 {candidateP95 / baselineP95:F2}x " +
            "(CPU rasteriser, which the spike showed is not predictive of hardware)");

        // No timing assertion: a wall-clock threshold on a shared machine is a flaky test, and the
        // number that decides this change is measured on hardware. What is asserted is that the
        // extended surface is finite and repeatable work.
        Assert.IsTrue(candidate > 0 && baseline > 0, "both surfaces drew the page");
    }

    /// <summary>Median and p95 milliseconds per frame for one surface, after two warm-up frames.</summary>
    /// <remarks>
    /// A timing sample that nothing asserts on is not a flake. The numbers are printed because they
    /// are the shape of the change - a 16-bit surface could have cost several times the 8-bit one -
    /// and the assertion beside them is that both surfaces drew at all. No pass or fail anywhere
    /// depends on how long these frames took, so a busy runner changes the log line and not the
    /// result. The measurement carries the exemption marker the rule in TESTING-RUNBOOK.md asks for,
    /// which is what makes that distinction a stated decision rather than an assumption.
    /// </remarks>
    private static (double Median, double P95) Time(SKSurface surface)
    {
        for (int i = 0; i < WarmUpFrames; i++)
        {
            DrawScene(surface.Canvas);
            surface.Canvas.Flush();
        }

        var samples = new List<double>(MeasuredFrames);

        for (int frame = 0; frame < MeasuredFrames; frame++)
        {
            long started = Stopwatch.GetTimestamp(); // wall-clock-exempt: printed, never asserted
            DrawScene(surface.Canvas);
            surface.Canvas.Flush();
            samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds); // wall-clock-exempt: same sample
        }

        samples.Sort();
        return (samples[samples.Count / 2], samples[(int)(samples.Count * 0.95)]);
    }

    /// <summary>
    /// A page's worth of work: forty opaque panels, a two-stop gradient and a hundred antialiased
    /// circles at half alpha. The mix is deliberate - the panels are what an ordinary page is mostly
    /// made of, the gradient is the ramp the surface could have changed, and the circles are the
    /// fractional coverage whose blending is the identity this change exists to keep.
    /// </summary>
    private static void DrawScene(SKCanvas canvas)
    {
        canvas.Clear(SKColors.White);

        using var paint = new SKPaint();

        for (int i = 0; i < 40; i++)
        {
            paint.Color = new SKColor((byte)(i * 6), (byte)(255 - (i * 6)), (byte)(i * 3));
            canvas.DrawRect(new SKRect(i * 8f, i * 6f, Width - (i * 8f), Height - (i * 6f)), paint);
        }

        using (SKShader shader = SKShader.CreateLinearGradient(
                   new SKPoint(0f, 0f), new SKPoint(Width, Height), [SKColors.Black, SKColors.White], SKShaderTileMode.Clamp))
        using (var gradient = new SKPaint { Shader = shader })
        {
            canvas.DrawRect(new SKRect(0f, 0f, Width, 200f), gradient);
        }

        paint.IsAntialias = true;

        for (int i = 0; i < 100; i++)
        {
            paint.Color = new SKColor((byte)(i * 2), (byte)0x40, (byte)0xC0, 0x80);
            canvas.DrawCircle((i * 19f) % Width, (i * 37f) % Height, 24f, paint);
        }
    }

    private static void DrawGradient(SKCanvas canvas)
    {
        canvas.Clear(SKColors.Black);

        using SKShader shader = SKShader.CreateLinearGradient(
            new SKPoint(0f, 0f), new SKPoint(Width, 0f), [SKColors.Black, SKColors.White], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader };
        canvas.DrawRect(new SKRect(0f, 0f, Width, 1f), paint);
    }

    /// <summary>Mean, worst and above-two per-channel difference, in 8-bit codes, between two pages.</summary>
    private static (double Mean, int Worst, int AboveTwo) Compare(SKSurface left, SKSurface right)
    {
        var info = new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var a = new SKBitmap(info);
        using var b = new SKBitmap(info);

        left.ReadPixels(info, a.GetPixels(), a.RowBytes, 0, 0);
        right.ReadPixels(info, b.GetPixels(), b.RowBytes, 0, 0);

        long total = 0;
        int worst = 0;
        int aboveTwo = 0;
        int pixels = Width * Height;

        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                SKColor one = a.GetPixel(x, y);
                SKColor other = b.GetPixel(x, y);

                int deviation = Math.Max(
                    Math.Max(Math.Abs(one.Red - other.Red), Math.Abs(one.Green - other.Green)),
                    Math.Max(Math.Abs(one.Blue - other.Blue), Math.Abs(one.Alpha - other.Alpha)));

                total += deviation;
                worst = Math.Max(worst, deviation);
                aboveTwo += deviation > 2 ? 1 : 0;
            }
        }

        return ((double)total / pixels, worst, aboveTwo);
    }

    private static int Code(SKSurface surface, int x)
    {
        var info = new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(info);
        using SKImage image = surface.Snapshot();
        image.ReadPixels(info, bitmap.GetPixels(), bitmap.RowBytes, x, 0);
        return bitmap.GetPixel(0, 0).Red;
    }

    private static double Stored(SKSurface surface, int x)
    {
        using SKImage image = surface.Snapshot();
        using SKPixmap pixmap = image.PeekPixels();
        return (double)BinaryPrimitives.ReadHalfLittleEndian(
            pixmap.GetPixelSpan()[(x * WorkingColorSpace.BytesPerPixel)..]);
    }
}
