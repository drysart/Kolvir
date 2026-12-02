using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Tests;

/// <summary>
/// What drawing the same page into the working surface costs, and what it changes: the fill-and-draw
/// ratio against the 8-bit surface it replaced, and the per-pixel difference between the two.
/// </summary>
/// <remarks>
/// <para>
/// <b>Read the ratio with the machine in mind.</b> This runs on the CPU rasteriser, which is the same
/// arrangement the spike measured 3.0-3.2× on before a hardware run showed 1.36× at 4K and 1.40× at
/// 1080p: a CPU rasteriser pays for the eight bytes and for the conversion on every pixel, and a
/// graphics card's fixed-function blend absorbes most of both. The threshold this change is judged
/// against is 1.5×, and the only place it can be evaluated is hardware.
/// </para>
/// <para>
/// <b>The fidelity assertion is the one that matters here.</b> The same page drawn into the working
/// surface must look like the same page, which is what "ordinary SDR content does not change
/// appearance" means when it is pixels rather than a claim.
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
    public void TheSamePageDrawsTheSameInTheWorkingSurface()
    {
        using SKSurface srgb = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()))!;
        using SKSurface working = SKSurface.Create(WorkingColorSpace.CreateImageInfo(Width, Height))!;

        DrawScene(srgb.Canvas);
        DrawScene(working.Canvas);

        var (mean, worst) = Compare(srgb, working);

        // The same page with every edge opaque, which is what separates "the surface conversion lost
        // something" from "blending is now done in light": the first is a defect, the second is the
        // change working, and they are two different numbers over two different sets of pixels.
        var (opaqueMean, opaqueWorst) = CompareAgain(opaqueCircles: true);

        Console.WriteLine(
            $"render-cost fidelity {Width}x{Height}: mean {mean:F3} codes, worst {worst} codes; " +
            $"with opaque edges mean {opaqueMean:F3}, worst {opaqueWorst} codes");

        Assert.IsTrue(
            mean < 3.0,
            $"the mean difference is {mean:F3} codes per pixel, which is the half-alpha circles blended in light");
        Assert.IsTrue(
            worst <= 100,
            $"the worst pixel moved {worst} codes, which is a half-alpha edge blended in light rather than loss");
        Assert.IsTrue(
            opaqueMean < 0.25 && opaqueMean * 5 < mean,
            $"with opaque edges the mean should collapse to the antialiased edges alone, but it is {opaqueMean:F3} against {mean:F3}");
        Assert.IsTrue(
            opaqueWorst <= 60,
            $"the worst edge is the same antialiased one either way, but it moved {opaqueWorst} codes");
    }

    [TestMethod]
    public void TheWorkingSurfaceFillAndDrawCost()
    {
        using SKSurface srgb = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()))!;
        using SKSurface working = SKSurface.Create(WorkingColorSpace.CreateImageInfo(Width, Height))!;

        (double baseline, double baselineP95) = Time(srgb);
        (double candidate, double candidateP95) = Time(working);

        Console.WriteLine(
            $"render-cost {Width}x{Height} ({MeasuredFrames} frames): 8-bit sRGB p50 {baseline:F3} p95 {baselineP95:F3} ms, " +
            $"working p50 {candidate:F3} p95 {candidateP95:F3} ms, ratio p50 {candidate / baseline:F2}x p95 {candidateP95 / baselineP95:F2}x " +
            "(CPU rasteriser, which the spike showed is not predictive of hardware)");

        // No timing assertion: a wall-clock threshold on a shared machine is a flaky test, and the
        // number that decides this change is measured on hardware. What is asserted is that the
        // working surface is finite and repeatable work.
        Assert.IsTrue(candidate > 0 && baseline > 0, "both surfaces drew the page");
    }

    /// <summary>The same comparison over a freshly drawn page, optionally with every edge opaque.</summary>
    private static (double Mean, int Worst) CompareAgain(bool opaqueCircles)
    {
        using SKSurface srgb = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()))!;
        using SKSurface working = SKSurface.Create(WorkingColorSpace.CreateImageInfo(Width, Height))!;

        DrawScene(srgb.Canvas, opaqueCircles);
        DrawScene(working.Canvas, opaqueCircles);

        return Compare(srgb, working);
    }

    /// <summary>Median and p95 milliseconds per frame for one surface, after two warm-up frames.</summary>
    private static (double Median, double P95) Time(SKSurface surface)
    {
        for (int i = 0; i < WarmUpFrames; i++)
        {
            DrawScene(surface.Canvas);
            surface.Canvas.Flush();
        }

        List<double> samples = FrameTable(surface);
        samples.Sort();
        return (samples[samples.Count / 2], samples[(int)(samples.Count * 0.95)]);
    }

    private static List<double> FrameTable(SKSurface surface)
    {
        var samples = new List<double>(MeasuredFrames);

        for (int frame = 0; frame < MeasuredFrames; frame++)
        {
            long started = Stopwatch.GetTimestamp();
            DrawScene(surface.Canvas);
            surface.Canvas.Flush();
            samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return samples;
    }

    /// <summary>
    /// A page's worth of work: forty opaque panels, a two-stop gradient and a hundred antialiased
    /// circles at half alpha. The mix is deliberate - the panels are what an ordinary page is mostly
    /// made of, the gradient is what the working space changed the appearance of, and the circles are
    /// the fractional coverage whose blending in light is the one intended difference between the two.
    /// </summary>
    private static void DrawScene(SKCanvas canvas, bool opaqueCircles = false)
    {
        canvas.Clear(SKColors.White);

        using var paint = new SKPaint();

        for (int i = 0; i < 40; i++)
        {
            paint.Color = new SKColor((byte)(i * 6), (byte)(255 - (i * 6)), (byte)(i * 3));
            canvas.DrawRect(new SKRect(i * 8f, i * 6f, Width - (i * 8f), Height - (i * 6f)), paint);
        }

        using (SKShader shader = Gradient.CreateLinear(
                   new SKPoint(0f, 0f), new SKPoint(Width, Height), [SKColors.Black, SKColors.White]))
        using (var gradient = new SKPaint { Shader = shader })
        {
            canvas.DrawRect(new SKRect(0f, 0f, Width, 200f), gradient);
        }

        paint.IsAntialias = true;

        for (int i = 0; i < 100; i++)
        {
            paint.Color = new SKColor((byte)(i * 2), (byte)0x40, (byte)0xC0, opaqueCircles ? (byte)0xFF : (byte)0x80);
            canvas.DrawCircle((i * 19f) % Width, (i * 37f) % Height, 24f, paint);
        }
    }

    /// <summary>Mean and worst per-channel difference, in 8-bit codes, between two rendered pages.</summary>
    private static (double Mean, int Worst) Compare(SKSurface left, SKSurface right)
    {
        var info = new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var a = new SKBitmap(info);
        using var b = new SKBitmap(info);

        left.ReadPixels(info, a.GetPixels(), a.RowBytes, 0, 0);
        right.ReadPixels(info, b.GetPixels(), b.RowBytes, 0, 0);

        long total = 0;
        int worst = 0;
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
            }
        }

        return ((double)total / pixels, worst);
    }
}
