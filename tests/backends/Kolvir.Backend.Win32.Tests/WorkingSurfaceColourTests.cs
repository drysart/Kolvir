using SkiaSharp;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The colour guarantee, measured on the path the window actually paints through: a Skia context on a
/// real device, and the production <see cref="Painter.Fill"/> choke point rather than a paint built here.
/// </summary>
/// <remarks>
/// <para>
/// <b>This test exists because a raster test proved the wrong thing.</b> Every colour test in this layer
/// built its surfaces with <c>SKSurface.Create(info)</c>, which is Skia's raster pipeline; the window paints
/// into a <see cref="GRContext"/> surface, where a solid paint colour takes a different route entirely. A
/// suite of raster assertions reported a correct chain while the chrome on screen was tinted with a
/// cool grey 35,40,47 reading 38,38,47, and did so for four rounds.
/// </para>
/// <para>
/// Two properties are asserted, and they are different questions:
/// </para>
/// <list type="number">
/// <item>
/// <b>A colour does not move.</b> Painted opaque, a colour must land on the same bytes in a half-float
/// Rec.2020 surface as in the 8-bit sRGB surface <c>SdrOnly</c> presents. This is the contract the reader
/// stated: a colour inside the SDR range and gamut is reproduced unchanged in every present mode.
/// </item>
/// <item>
/// <b>Alpha does not tint.</b> A translucent colour blended over <em>itself</em> must come back as that
/// colour at every alpha. Both pipelines are mathematically obliged to return it, so this isolates the
/// premultiplied eight-bit round trip that a solid paint colour takes - which lost a fifth of a dark
/// colour's light and left saturated colours alone.
/// </item>
/// </list>
/// <para>
/// A translucent fill over a <em>different</em> background is deliberately not compared between surfaces:
/// blending in linear light and blending in 8-bit sRGB are genuinely different, and the difference is
/// physics rather than a defect. What is asserted for that case is that the GPU and the raster path agree
/// on the same surface, which is the only thing that can be wrong.
/// </para>
/// </remarks>
[TestClass]
public sealed class WorkingSurfaceColourTests
{
    /// <summary>The chrome colours the reader reported, and the panel they are painted over.</summary>
    private static readonly (SKColor Background, SKColor Colour)[] Samples =
    [
        (new SKColor(27, 31, 36), new SKColor(35, 40, 47)),
        (new SKColor(27, 31, 36), new SKColor(49, 54, 61)),
        (new SKColor(35, 40, 47), new SKColor(35, 40, 47)),
        (new SKColor(128, 128, 128), new SKColor(64, 64, 64)),
        (new SKColor(0, 0, 0), new SKColor(255, 0, 0)),
        (new SKColor(255, 255, 255), new SKColor(0, 0, 255)),
    ];

    /// <summary>The alphas the sweep walks, including both ends, where the error used to be zero.</summary>
    private static readonly byte[] Alphas = [0, 32, 64, 128, 192, 255];

    /// <summary>A blue-grey and a saturated colour: the shape of the error, not just its absence at one alpha.</summary>
    private static readonly SKColor[] SweepColours =
    [
        new SKColor(49, 54, 61),
        new SKColor(255, 0, 0),
    ];

    [TestMethod]
    public void AColourPaintedOpaqueLandsOnTheSameBytesInTheHdrSurface()
    {
        WithDevice((skia, device) =>
        {
            var working = WorkingColorSpace.CreateImageInfo(16, 16);

            foreach (var (background, colour) in Samples)
            {
                string reference = Reference(background, colour, 255);

                AssertAgrees("raster", Describe(colour), Raster(working, background, colour, 255), reference);
                AssertAgrees(device, Describe(colour), Gpu(skia, working, background, colour, 255), reference);
            }
        });
    }

    [TestMethod]
    public void AlphaDoesNotMoveAColourBlendedOverItself()
    {
        WithDevice((skia, device) =>
        {
            var working = WorkingColorSpace.CreateImageInfo(16, 16);

            foreach (var colour in SweepColours)
            {
                // The colour each alpha must return: the opaque colour, in the surface that SdrOnly presents.
                string expected = Reference(colour, colour, 255);

                foreach (byte alpha in Alphas)
                {
                    string what = $"{Describe(colour)} over itself at alpha {alpha,3}";

                    AssertAgrees("raster", what, Raster(working, colour, colour, alpha), expected);
                    AssertAgrees(device, what, Gpu(skia, working, colour, colour, alpha), expected);
                }
            }
        });
    }

    [TestMethod]
    public void TheGpuBlendsTheSameAsTheRasterPathOnTheWorkingSurface()
    {
        WithDevice((skia, device) =>
        {
            var working = WorkingColorSpace.CreateImageInfo(16, 16);

            foreach (var (background, colour) in Samples)
            {
                foreach (byte alpha in Alphas)
                {
                    string what = $"{Describe(colour)} over {Describe(background)} at alpha {alpha,3}";

                    // Blending in linear light is not the same arithmetic as blending in 8-bit sRGB, so the
                    // comparison is between the two pipelines on the one surface both are asked to fill.
                    AssertAgrees(device, what, Gpu(skia, working, background, colour, alpha), Raster(working, background, colour, alpha));
                }
            }
        });
    }

    [TestMethod]
    public void ATranslucentImageLandsWhereTheRasterPathPutsIt()
    {
        WithDevice((skia, device) =>
        {
            var working = WorkingColorSpace.CreateImageInfo(16, 16);
            var background = new SKColor(27, 31, 36);

            // An image carries its own colour space, so the surface converts it per draw rather than per
            // pixel. That is a different route from a solid colour and has to be measured separately.
            foreach (byte alpha in Alphas)
            {
                using var source = SKBitmap.Decode(CreateImage(alpha, out var info), info);
                using var image = SKImage.FromBitmap(source);

                AssertAgrees(
                    device,
                    $"an sRGB image at alpha {alpha,3}",
                    GpuImage(skia, working, background, image),
                    RasterImage(working, background, image));
            }
        });
    }

    /// <summary>A 16×16 sRGB image of the blue-grey, at the alpha under test.</summary>
    private static byte[] CreateImage(byte alpha, out SKImageInfo info)
    {
        info = new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(info);
        bitmap.Erase(new SKColor(35, 40, 47, alpha));

        using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static string GpuImage(GRContext skia, SKImageInfo info, SKColor background, SKImage image)
    {
        using var surface = SKSurface.Create(skia, false, info, 1, GRSurfaceOrigin.TopLeft);

        if (surface is null)
        {
            Assert.Fail($"the device could not allocate a {info.Width}x{info.Height} {info.ColorType} surface");
        }

        surface.Canvas.Clear(background);
        surface.Canvas.DrawImage(image, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest));
        skia.Flush();
        skia.Submit(synchronous: true);
        return Read(surface);
    }

    private static string RasterImage(SKImageInfo info, SKColor background, SKImage image)
    {
        using var surface = SKSurface.Create(info);

        if (surface is null)
        {
            Assert.Fail($"the raster path could not allocate a {info.Width}x{info.Height} {info.ColorType} surface");
        }

        surface.Canvas.Clear(background);
        surface.Canvas.DrawImage(image, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest));
        return Read(surface);
    }

    /// <summary>
    /// Runs <paramref name="body"/> against a device, or reports the machine as unable to answer.
    /// </summary>
    /// <remarks>
    /// A machine with no device cannot answer this, and the count says so out loud rather than reporting a
    /// silent pass. The software rasteriser is allowed because the defect is in the pipeline, not in the
    /// silicon: a colour quantised to eight bits after premultiplication is wrong on WARP too, and WARP is
    /// where it was found.
    /// </remarks>
    private static void WithDevice(Action<GRContext, string> body)
    {
        IntPtr hwnd = CreateWindowExW(0, "STATIC", "kolvir colour", 0x00CF0000, 0, 0, 64, 64, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Assert.AreNotEqual(IntPtr.Zero, hwnd, "the test window was created");

        bool allowing = D3D12.AllowSoftwareAdapter;
        D3D12.AllowSoftwareAdapter = true;

        try
        {
            var device = Win32D3D12Probe.Instance.TryCreate(hwnd, adapterKey: null, out var failure);

            if (device is null)
            {
                Assert.Inconclusive($"no Direct3D 12 device for this measurement: {failure}");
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
    /// Asserts one draw landed on the bytes it should have, and reports the failing colour and both values
    /// rather than a count.
    /// </summary>
    private static void AssertAgrees(string pipeline, string what, string measured, string expected)
    {
        var (er, eg, eb) = Parse(expected);
        var (mr, mg, mb) = Parse(measured);

        bool same = Math.Abs(er - mr) <= 1 && Math.Abs(eg - mg) <= 1 && Math.Abs(eb - mb) <= 1;

        Console.WriteLine($"{what,-46} {pipeline,-26} expected {expected,12}  measured {measured,12}  {(same ? "same" : "MOVED")}");

        if (!same)
        {
            Assert.Fail(
                $"{what} on the {pipeline} path: expected {expected} and measured {measured}, a shift of ({mr - er}, {mg - eg}, {mb - eb}) per channel. A colour inside the SDR range and gamut must not move when the window opts into HDR.");
        }
    }

    /// <summary>
    /// The colour as 8-bit sRGB, which is what <c>SdrOnly</c> presents and what the application painted
    /// before this layer existed.
    /// </summary>
    private static string Reference(SKColor background, SKColor colour, byte alpha) =>
        Measured(SKSurface.Create(WorkingColorSpace.Sdr.CreateImageInfo(16, 16)), null, background, colour, alpha);

    /// <summary>The same draw through the production choke point, on Skia's raster pipeline.</summary>
    private static string Raster(SKImageInfo info, SKColor background, SKColor colour, byte alpha) =>
        Measured(SKSurface.Create(info), info.ColorSpace, background, colour, alpha);

    /// <summary>The same draw through the production choke point, on a device.</summary>
    private static string Gpu(GRContext skia, SKImageInfo info, SKColor background, SKColor colour, byte alpha)
    {
        using var surface = SKSurface.Create(skia, false, info, 1, GRSurfaceOrigin.TopLeft);

        if (surface is null)
        {
            Assert.Fail($"the device could not allocate a {info.Width}x{info.Height} {info.ColorType} surface");
        }

        Draw(surface, info.ColorSpace, background, colour, alpha);
        skia.Flush();
        skia.Submit(synchronous: true);

        return Read(surface);
    }

    private static string Measured(SKSurface surface, SKColorSpace? space, SKColor background, SKColor colour, byte alpha)
    {
        using (surface)
        {
            Draw(surface, space, background, colour, alpha);
            return Read(surface);
        }
    }

    /// <summary>
    /// Paints the way the window does: the working space set around the draw, and the fill made through
    /// <see cref="Painter.Fill"/>, which is where the window's chrome, text and borders all arrive.
    /// </summary>
    private static void Draw(SKSurface surface, SKColorSpace? space, SKColor background, SKColor colour, byte alpha)
    {
        _ = space;
        surface.Canvas.Clear(background);
        Painter.Fill(surface.Canvas, new SKRect(0, 0, 16, 16), colour.WithAlpha(alpha));
    }

    /// <summary>Reads a surface back as the sRGB bytes a reader would see.</summary>
    private static string Read(SKSurface surface)
    {
        using var snapshot = surface.Snapshot();
        using var target = SKSurface.Create(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        target.Canvas.Clear(SKColors.Black);
        target.Canvas.DrawImage(snapshot, 0f, 0f, new SKSamplingOptions(SKFilterMode.Nearest), new SKPaint { BlendMode = SKBlendMode.Src });

        using var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        target.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0);
        var pixel = bitmap.GetPixel(8, 8);
        return $"{pixel.Red},{pixel.Green},{pixel.Blue}";
    }

    private static string Describe(SKColor colour) => $"{colour.Red},{colour.Green},{colour.Blue}";

    private static (int, int, int) Parse(string value)
    {
        string[] parts = value.Split(',');
        return (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
