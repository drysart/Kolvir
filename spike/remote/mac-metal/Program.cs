// The Skia half of the Metal row: does Skia accept a Metal render target in the candidate format
// with a colour space attached, and does an ordinary SKColor come back unchanged?
using System.Runtime.InteropServices;
using SkiaSharp;

var library = NativeLibrary.Load("/tmp/mtl/libkolvirmtl.dylib");

var getDevice = NativeLibrary.GetExport(library, "kolvir_mtl_device");
var getQueue = NativeLibrary.GetExport(library, "kolvir_mtl_queue");
var makeTexture = NativeLibrary.GetExport(library, "kolvir_mtl_texture");

IntPtr device;
IntPtr queue;

unsafe
{
    device = ((delegate* unmanaged<IntPtr>)getDevice)();
    queue = ((delegate* unmanaged<IntPtr>)getQueue)();
}

Console.WriteLine($"device 0x{device:X} queue 0x{queue:X}");

using var context = GRContext.CreateMetal(new GRMtlBackendContext { DeviceHandle = device, QueueHandle = queue });

if (context is null)
{
    Console.WriteLine("GRContext.CreateMetal returned null");
    return;
}

Console.WriteLine("GRContext.CreateMetal succeeded");

var pipelines = new (string Name, int MtlFormat, SKColorType ColorType, SKColorSpace? Space)[]
{
    ("P0 BGRA8Unorm / untagged", 80, SKColorType.Bgra8888, null),
    ("P1 RGB10A2Unorm / PQ Rec.2020", 90, SKColorType.Rgba1010102,
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Pq, SKColorSpaceXyz.Rec2020)),
    ("P2 RGBA16Float / linear Rec.2020", 115, SKColorType.RgbaF16,
        SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Rec2020)),
    ("P3 RGBA16Float / untagged", 115, SKColorType.RgbaF16, null),
};

const int Width = 32;
const int Height = 8;

foreach (var (name, mtlFormat, colorType, space) in pipelines)
{
    IntPtr handle;

    unsafe
    {
        handle = ((delegate* unmanaged<int, int, int, IntPtr>)makeTexture)(Width, Height, mtlFormat);
    }

    if (handle == IntPtr.Zero)
    {
        Console.WriteLine($"{name}: Metal refused the texture");
        continue;
    }

    var info = new GRMtlTextureInfo(handle);
    using var backendTexture = new GRBackendTexture(Width, Height, false, info);

    SKSurface? surface;

    try
    {
        surface = SKSurface.Create(context, backendTexture, GRSurfaceOrigin.TopLeft, 1, colorType, space);
    }
    catch (Exception exception)
    {
        Console.WriteLine($"{name}: SKSurface.Create threw {exception.GetType().Name}: {exception.Message}");
        continue;
    }

    if (surface is null)
    {
        Console.WriteLine($"{name}: Skia refused a surface over the Metal texture");
        continue;
    }

    using (surface)
    {
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);

        canvas.DrawRect(new SKRect(0, 0, 8, Height), new SKPaint { Color = new SKColor(255, 255, 255) });
        canvas.DrawRect(new SKRect(8, 0, 16, Height), new SKPaint { Color = new SKColor(128, 128, 128) });
        canvas.DrawRect(new SKRect(16, 0, 24, Height), new SKPaint { Color = new SKColor(64, 64, 64) });
        canvas.DrawRect(new SKRect(24, 0, Width, Height), new SKPaint
        {
            ColorF = new SKColorF(
                (float)LinearToSrgb(4.0), (float)LinearToSrgb(4.0), (float)LinearToSrgb(4.0), 1f),
        });

        canvas.Flush();
        context.Flush();
        context.Submit(synchronous: true);

        using var image = surface.Snapshot();
        using var bitmap = new SKBitmap(new SKImageInfo(Width, Height, colorType, SKAlphaType.Premul, space));

        if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
        {
            Console.WriteLine($"{name}: surface created and drawn into, but ReadPixels was refused");
            continue;
        }

        Console.WriteLine($"{name}: created, drawn into and read back. "
            + $"white={Describe(colorType, bitmap, 4, 4)} grey={Describe(colorType, bitmap, 12, 4)} "
            + $"dark={Describe(colorType, bitmap, 20, 4)} 4x={Describe(colorType, bitmap, 28, 4)}");
    }
}

static string Describe(SKColorType colorType, SKBitmap bitmap, int x, int y)
{
    if (colorType == SKColorType.Rgba1010102)
    {
        unsafe
        {
            uint word = *(uint*)((byte*)bitmap.GetPixels() + (y * bitmap.RowBytes) + (x * 4));
            return $"0x{word:X8}(r={(word & 0x3FF)})";
        }
    }

    if (colorType == SKColorType.RgbaF16)
    {
        unsafe
        {
            ushort* halves = (ushort*)((byte*)bitmap.GetPixels() + (y * bitmap.RowBytes) + (x * 8));
            return $"r={BitConverter.UInt16BitsToHalf(halves[0])}";
        }
    }

    var color = bitmap.GetPixel(x, y);
    return $"({color.Red},{color.Green},{color.Blue})";
}

static double LinearToSrgb(double linear) =>
    linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1.0 / 2.4)) - 0.055;
