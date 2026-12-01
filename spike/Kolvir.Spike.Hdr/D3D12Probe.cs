using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 1 for the Direct3D 12 tier: create a real device through Kolvir's own interop, make textures
/// in the two candidate formats, wrap them with Skia, draw into them and read a pixel back.
/// </summary>
/// <remarks>
/// Kolvir's D3D12 types are <c>internal</c>, so the device is reached by reflection rather than by
/// changing <c>src/</c>. Only the device, the queue and the adapter are borrowed; the texture is
/// created here because the production path has no committed-resource call of its own - it wraps the
/// swap chain's buffers instead.
/// </remarks>
internal static class D3D12Probe
{
    private const int SlotDeviceCreateCommittedResource = 27;
    private const int SlotRelease = 2;

    private const int FormatR10G10B10A2Unorm = 24;
    private const int FormatR16G16B16A16Float = 10;
    private const int FormatB8G8R8A8Unorm = 87;

    /// <summary>The last refusal TryCreate reported, for the log.</summary>
    internal static string LastFailure { get; private set; } = string.Empty;

    /// <summary>Everything the probe borrowed from Kolvir's interop, or null when it could not start.</summary>
    internal sealed class Device : IDisposable
    {
        public required object Owner { get; init; }

        public required IntPtr D3D12Device { get; init; }

        public required IntPtr Queue { get; init; }

        public required IntPtr Adapter { get; init; }

        public required string Renderer { get; init; }

        /// <summary>True when the adapter is a real GPU rather than a CPU rasteriser.</summary>
        public required bool Hardware { get; init; }

        /// <summary>The adapter's <c>DXGI_ADAPTER_DESC1.Flags</c>, so a reader can see why it was called software.</summary>
        public required uint AdapterFlags { get; init; }

        /// <summary>The adapter's LUID, which is what a driver settings panel names it by.</summary>
        public required long LuidLow { get; init; }

        public required uint LuidHigh { get; init; }

        /// <summary>Kolvir's vendor/device/subsystem key for the adapter.</summary>
        public required string AdapterKey { get; init; }

        /// <summary>The LUID as the 64-bit value DXGI defines it as.</summary>
        public ulong Luid => ((ulong)LuidHigh << 32) | (uint)LuidLow;

        /// <summary>One line that identifies the device well enough to paste into a report.</summary>
        public string Describe() =>
            $"{Renderer} — {(Hardware ? "hardware" : "software (WARP)")}, LUID 0x{Luid:X16}, "
            + $"DXGI_ADAPTER_FLAG 0x{AdapterFlags:X}, key {AdapterKey}";

        public void Dispose()
        {
            try
            {
                if (Owner is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch
            {
                // A spike reports failures; it does not throw on the way out.
            }
        }
    }

    internal static void Run(StringBuilder log)
    {
        log.AppendLine("### 1.3 Direct3D 12 tier (measured)");
        log.AppendLine();

        DiagnoseAdapters(log);

        Device? device;

        try
        {
            device = CreateDevice(allowSoftware: true);
        }
        catch (Exception exception)
        {
            log.AppendLine($"**The D3D12 device could not be created:** `{exception.GetType().Name}: {exception.Message}`");
            log.AppendLine();
            return;
        }

        if (device is null)
        {
            log.AppendLine("**The D3D12 device could not be created on a hardware adapter or on WARP.**");
            log.AppendLine();
            return;
        }

        using (device)
        {
            log.AppendLine($"- Device: **{device.Describe()}**.");
            log.AppendLine(device.Hardware
                ? "- Measured on a hardware adapter."
                : "- **Measured on WARP.** This machine is a Hyper-V guest with no hardware display adapter "
                    + "(`Microsoft Hyper-V Video` only), so the hardware adapter list is empty and the only "
                    + "D3D12 device is the software rasteriser. Format support and Skia's acceptance of a "
                    + "tagged surface are device-independent questions; the timings in step 6 are not, and "
                    + "they say so.");

            GRContext? context;

            try
            {
                context = GRContext.CreateDirect3D(new GRD3DBackendContext
                {
                    Device = device.D3D12Device,
                    Queue = device.Queue,
                    Adapter = device.Adapter,
                });
            }
            catch (Exception exception)
            {
                log.AppendLine($"**`GRContext.CreateDirect3D` threw** `{exception.GetType().Name}: {exception.Message}`");
                log.AppendLine();
                return;
            }

            if (context is null)
            {
                log.AppendLine("**`GRContext.CreateDirect3D` returned null: Skia refused the D3D12 device.**");
                log.AppendLine();
                return;
            }

            using (context)
            {
                log.AppendLine($"- `GRContext.CreateDirect3D(device, queue, adapter)` succeeded.");
                log.AppendLine($"- Skia's resource cache limit: {context.GetResourceCacheLimit() / (1024 * 1024)} MiB.");
                log.AppendLine();

                foreach (var pipeline in Pipelines.Build())
                {
                    ProbeTexture(log, device, context, pipeline);
                }

                EncodeCalibration.Run(log);
            }
        }
    }

    /// <summary>
    /// What DXGI actually enumerates on this machine, adapter by adapter. Printed because a tier that
    /// reports "no hardware adapter" is indistinguishable from a broken probe without it.
    /// </summary>
    private static void DiagnoseAdapters(StringBuilder log)
    {
        try
        {
            var assembly = Assembly.Load("Kolvir.Backend.Win32");
            var interop = assembly.GetType("Kolvir.Backend.Win32.D3D12")!;
            var flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            bool available = (bool)interop.GetProperty("IsAvailable", flags)!.GetValue(null)!;

            object?[] factoryArguments = [0];
            IntPtr factory = (IntPtr)interop.GetMethod("CreateFactory1", flags)!.Invoke(null, factoryArguments)!;

            log.AppendLine($"- `D3D12.IsAvailable` = {available}; `IDXGIFactory1` = 0x{factory:X} (hresult 0x{(int)factoryArguments[0]!:X8}).");
            log.AppendLine($"- `AllowSoftwareAdapter` = {interop.GetProperty("AllowSoftwareAdapter", flags)!.GetValue(null)}.");

            if (factory == IntPtr.Zero)
            {
                log.AppendLine();
                return;
            }

            var enumAdapters = interop.GetMethod("EnumAdapters1", flags)!;
            var getDesc = interop.GetMethod("GetAdapterDesc1", flags)!;

            // Two Describe overloads exist (one for a swap chain, one for an adapter description), so
            // the adapter one is selected by its parameter type rather than by name alone.
            var describe = interop.GetMethods(flags).Single(method =>
                method.Name == "Describe"
                && method.GetParameters() is [{ ParameterType.Name: "DxgiAdapterDesc1" }]);

            var isSoftware = interop.GetMethod("IsSoftwareAdapter", flags)!;

            log.AppendLine();
            log.AppendLine("| Adapter | Description | DXGI_ADAPTER_DESC1.Flags | Filtered as software? |");
            log.AppendLine("|---|---|---|---|");

            for (uint index = 0; index < 8; index++)
            {
                IntPtr adapter = (IntPtr)enumAdapters.Invoke(null, [factory, index])!;

                if (adapter == IntPtr.Zero)
                {
                    break;
                }

                object?[] descArguments = [adapter, null];
                bool described = (bool)getDesc.Invoke(null, descArguments)!;

                if (!described)
                {
                    log.AppendLine($"| {index} | (GetAdapterDesc1 refused) | - | - |");
                    continue;
                }

                object description = descArguments[1]!;
                string text = (string)describe.Invoke(null, [description])!;
                uint adapterFlags = (uint)description.GetType().GetField("Flags")!.GetValue(description)!;
                bool filtered = (bool)isSoftware.Invoke(null, [adapterFlags, text])!;
                log.AppendLine($"| {index} | {text} | 0x{adapterFlags:X} | {filtered} |");
            }

            log.AppendLine();
        }
        catch (Exception exception)
        {
            log.AppendLine($"- Adapter diagnosis failed: `{exception.GetType().Name}: {exception.Message}`");
            log.AppendLine();
        }
    }

    internal static Device? CreateDevice(bool allowSoftware, IntPtr hwnd = default)
    {
        // Hardware first, always. The switch below only decides what happens when there is none, so a
        // machine with a GPU can never be talked into WARP by a stale environment variable.
        SetSoftwareAllowed(false);

        var device = TryCreateDevice(hwnd, out string failure);

        if (device is not null)
        {
            return device;
        }

        if (!allowSoftware)
        {
            LastFailure = failure;
            return null;
        }

        SetSoftwareAllowed(true);
        device = TryCreateDevice(hwnd, out failure);

        LastFailure = device is null ? failure : string.Empty;
        return device;
    }

    /// <summary>The <c>IDXGIFactory1</c> Kolvir's own interop creates, for callers that need a swap chain.</summary>
    internal static IntPtr CreateFactory1(out int result)
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        var interop = Assembly.Load("Kolvir.Backend.Win32").GetType("Kolvir.Backend.Win32.D3D12")
            ?? throw new InvalidOperationException("Kolvir.Backend.Win32.D3D12 not found");

        object?[] arguments = [0];
        IntPtr factory = (IntPtr)interop.GetMethod("CreateFactory1", Flags)!.Invoke(null, arguments)!;
        result = (int)arguments[0]!;
        return factory;
    }

    private static void SetSoftwareAllowed(bool allowed)
    {
        var interop = Assembly.Load("Kolvir.Backend.Win32").GetType("Kolvir.Backend.Win32.D3D12")
            ?? throw new InvalidOperationException("Kolvir.Backend.Win32.D3D12 not found");

        interop.GetProperty("AllowSoftwareAdapter", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(null, allowed);
    }

    private static Device? TryCreateDevice(IntPtr hwnd, out string failure)
    {
        var assembly = Assembly.Load("Kolvir.Backend.Win32");
        var type = assembly.GetType("Kolvir.Backend.Win32.Win32D3D12Device")
            ?? throw new InvalidOperationException("Kolvir.Backend.Win32.Win32D3D12Device not found");

        var tryCreate = type.GetMethod("TryCreate", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Win32D3D12Device.TryCreate not found");

        // The handle is only used to ask which display the window is on, so that the adapter that drives
        // it is the one chosen. Zero falls through to the first hardware adapter.
        object?[] arguments = [hwnd, null, null];
        var result = tryCreate.Invoke(null, arguments);

        if (result is null)
        {
            failure = $"{arguments[2]}";
            return null;
        }

        failure = string.Empty;

        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        IntPtr Pointer(string name) => (IntPtr)(type.GetProperty(name, Instance)?.GetValue(result)
            ?? throw new InvalidOperationException($"property {name} not found"));

        string Property(string name, object target) =>
            type.GetProperty(name, Instance)?.GetValue(target)?.ToString()
            ?? throw new InvalidOperationException($"property {name} not found");

        IntPtr adapter = Pointer("Adapter");

        // The LUID and the flags live on the adapter description, which the interop reads for any
        // adapter, so the same call answers for the one that was chosen.
        (bool Hardware, uint Flags, long LuidLow, uint LuidHigh) = ReadAdapterDescription(assembly, adapter);

        return new Device
        {
            Owner = result,
            D3D12Device = Pointer("Device"),
            Queue = Pointer("Queue"),
            Adapter = adapter,
            Renderer = Property("Renderer", result),
            AdapterKey = Property("AdapterKey", result),
            Hardware = Hardware,
            AdapterFlags = Flags,
            LuidLow = LuidLow,
            LuidHigh = LuidHigh,
        };
    }

    private static (bool Hardware, uint Flags, long LuidLow, uint LuidHigh) ReadAdapterDescription(
        Assembly assembly,
        IntPtr adapter)
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        var interop = assembly.GetType("Kolvir.Backend.Win32.D3D12")!;
        var getAdapterDesc = interop.GetMethod("GetAdapterDesc1", Flags)!;
        var descriptionType = getAdapterDesc.GetParameters()[1].ParameterType.GetElementType()!;

        object?[] arguments = [adapter, Activator.CreateInstance(descriptionType)];
        bool described = (bool)getAdapterDesc.Invoke(null, arguments)!;

        if (!described)
        {
            return (false, 0, 0, 0);
        }

        object description = arguments[1]!;
        uint adapterFlags = (uint)descriptionType.GetField("Flags")!.GetValue(description)!;
        long luidLow = (long)descriptionType.GetField("AdapterLuidLow")!.GetValue(description)!;
        uint luidHigh = (uint)descriptionType.GetField("AdapterLuidHigh")!.GetValue(description)!;

        // The interop's own IsSoftwareAdapter short-circuits on AllowSoftwareAdapter, which is exactly
        // the flag enabling software turns on - asking it here would call WARP hardware. The test is
        // repeated instead: the software flag, or the Basic Render Driver, which reports no flag at all.
        var describe = interop.GetMethods(Flags).Single(method =>
            method.Name == "Describe"
            && method.GetParameters() is [{ ParameterType.Name: "DxgiAdapterDesc1" }]);

        string renderer = (string)describe.Invoke(null, [description])!;

        bool software = (adapterFlags & 2) != 0
            || renderer.StartsWith("Microsoft Basic Render", StringComparison.OrdinalIgnoreCase);

        return (!software, adapterFlags, luidLow, luidHigh);
    }

    private static void ProbeTexture(StringBuilder log, Device device, GRContext context, Pipeline pipeline)
    {
        (int Format, SKColorType ColorType) = pipeline.Id switch
        {
            PipelineId.P0 => (FormatB8G8R8A8Unorm, SKColorType.Bgra8888),
            PipelineId.P1 => (FormatR10G10B10A2Unorm, SKColorType.Rgba1010102),
            _ => (FormatR16G16B16A16Float, SKColorType.RgbaF16),
        };

        log.AppendLine($"#### {pipeline.Id} — {pipeline.Name} as D3D12 format {Format} (`{FormatName(Format)}`)");
        log.AppendLine();

        const int Width = 72;
        const int Height = 16;
        IntPtr texture = IntPtr.Zero;

        try
        {
            int createResult = CreateCommittedTexture(device.D3D12Device, Width, Height, Format, out texture);

            if (createResult < 0 || texture == IntPtr.Zero)
            {
                log.AppendLine($"- **Texture creation failed**: `0x{createResult:X8}`, resource 0x{texture:X}.");
                log.AppendLine();
                return;
            }

            log.AppendLine($"- Committed `{FormatName(Format)}` texture {Width}x{Height} created (resource 0x{texture:X}).");

            using var info = new GRD3DTextureResourceInfo
            {
                Resource = texture,
                ResourceState = 0, // D3D12_RESOURCE_STATE_COMMON
                Format = (uint)Format,
                SampleCount = 1,
                LevelCount = 1,
            };

            SKSurface? surface = null;
            string route = "render target";

            try
            {
                using var renderTarget = new GRBackendRenderTarget(Width, Height, info);

                // The render-target overload takes no sample count - the count lives in the backend
                // render target - and its colour space is the fifth argument, after the origin and
                // the colour type. That is the only way a colour space reaches a GPU surface.
                surface = SKSurface.Create(context, renderTarget, GRSurfaceOrigin.TopLeft, pipeline.ColorType, pipeline.ColorSpace);
            }
            catch (Exception exception)
            {
                log.AppendLine($"- `GRBackendRenderTarget` + `SKSurface.Create(context, target, TopLeft, colorType, colorSpace)` threw `{exception.GetType().Name}: {exception.Message}`");
            }

            if (surface is null)
            {
                route = "texture";

                try
                {
                    using var backendTexture = new GRBackendTexture(Width, Height, info);
                    surface = SKSurface.Create(context, backendTexture, GRSurfaceOrigin.TopLeft, 1, pipeline.ColorType, pipeline.ColorSpace);
                }
                catch (Exception exception)
                {
                    log.AppendLine($"- `GRBackendTexture` + `SKSurface.Create(context, texture, TopLeft, 1, colorType, colorSpace)` threw `{exception.GetType().Name}: {exception.Message}`");
                }
            }

            if (surface is null)
            {
                log.AppendLine("- **Skia refused a surface over that texture in both routes.**");
                log.AppendLine();
                return;
            }

            using (surface)
            {
                log.AppendLine($"- Skia accepted it as a **{route}** with `{pipeline.ColorType}` and "
                    + $"{(pipeline.ColorSpace is null ? "a null colour space" : "the tagged colour space")}.");

                var canvas = surface.Canvas;
                canvas.Clear(SKColors.Black);

                // Ordinary SKColor swatches, four wide each, so the same reading as the raster probe
                // can be taken from a GPU-resident target.
                SKColor[] swatches =
                [
                    new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 255),
                    new(128, 128, 128), new(64, 64, 64), new(1, 1, 1), new(0, 0, 0),
                ];

                for (var index = 0; index < swatches.Length; index++)
                {
                    using var paint = new SKPaint { Color = swatches[index] };
                    canvas.DrawRect(new SKRect(index * 8, 0, (index * 8) + 8, Height), paint);
                }

                // A value above SDR white, which is the whole point of the two extended formats.
                using (var bright = HdrEncoder.Nits(pipeline, 4.0))
                {
                    canvas.DrawRect(new SKRect(Width - 8, 0, Width, Height), bright);
                }

                canvas.Flush();
                context.Flush();
                context.Submit(synchronous: true);

                using var image = surface.Snapshot();

                if (image is null)
                {
                    log.AppendLine("- **`Snapshot()` returned null.**");
                    log.AppendLine();
                    return;
                }

                using var bitmap = new SKBitmap(pipeline.Info(Width, Height));

                if (!image.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes, 0, 0))
                {
                    log.AppendLine("- **`ReadPixels` refused: the GPU-resident pixel could not be read back.**");
                    log.AppendLine();
                    return;
                }

                log.AppendLine();
                log.AppendLine("| Painted | Read back (raw) | Decoded linear (x SDR white) |");
                log.AppendLine("|---|---|---|");

                string[] names = ["red", "green", "blue", "white", "50% grey", "25% grey", "near black", "black"];

                for (var index = 0; index < swatches.Length; index++)
                {
                    var (r, g, b) = PixelReader.Linear(pipeline, bitmap, (index * 8) + 4, Height / 2);
                    log.AppendLine($"| {names[index]} | {PixelReader.DescribeRaw(pipeline, bitmap, (index * 8) + 4, Height / 2)} | ({r:F5}, {g:F5}, {b:F5}) |");
                }

                var (hr, hg, hb) = PixelReader.Linear(pipeline, bitmap, Width - 4, Height / 2);
                log.AppendLine($"| 4x SDR white | {PixelReader.DescribeRaw(pipeline, bitmap, Width - 4, Height / 2)} | ({hr:F5}, {hg:F5}, {hb:F5}) |");
                log.AppendLine();
            }
        }
        finally
        {
            if (texture != IntPtr.Zero)
            {
                Release(texture);
            }
        }
    }

    private static string FormatName(int format) => format switch
    {
        FormatR10G10B10A2Unorm => "R10G10B10A2_UNORM",
        FormatR16G16B16A16Float => "R16G16B16A16_FLOAT",
        _ => "B8G8R8A8_UNORM",
    };

    // ---------- direct3d 12 interop, only the three calls the probe needs ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct HeapProperties
    {
        public int Type;
        public int CpuPageProperty;
        public int MemoryPoolPreference;
        public uint CreationNodeMask;
        public uint VisibleNodeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleDesc
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceDesc
    {
        public int Dimension;
        public ulong Alignment;
        public ulong Width;
        public uint Height;
        public ushort DepthOrArraySize;
        public ushort MipLevels;
        public int Format;
        public SampleDesc SampleDesc;
        public int Layout;
    }

    internal static unsafe int CreateCommittedTexture(
        IntPtr device,
        int width,
        int height,
        int format,
        out IntPtr resource)
    {
        resource = IntPtr.Zero;

        var heap = new HeapProperties { Type = 1 }; // D3D12_HEAP_TYPE_DEFAULT
        var description = new ResourceDesc
        {
            Dimension = 3, // D3D12_RESOURCE_DIMENSION_TEXTURE2D
            Alignment = 0,
            Width = (ulong)width,
            Height = (uint)height,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = format,
            SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
            Layout = 0, // D3D12_TEXTURE_LAYOUT_UNKNOWN
        };

        // RENDER_TARGET is the state a newly created texture is allowed to be in, and it is the state
        // Skia is told about through GRD3DTextureResourceInfo. COMMON is used here instead so Skia
        // does the transition itself, which is what the present path relies on.
        var create = (delegate* unmanaged[Stdcall]<IntPtr, HeapProperties*, int, ResourceDesc*, int, IntPtr*, Guid*, IntPtr*, int>)
            (*(IntPtr**)device)[SlotDeviceCreateCommittedResource];

        var resourceInterface = new Guid("696442BE-A72E-4059-BC79-5B5C98040FAD");
        IntPtr created;

        int result = create(
            device,
            &heap,
            0, // D3D12_HEAP_FLAG_NONE
            &description,
            0, // D3D12_RESOURCE_STATE_COMMON
            null, // no optimized clear value
            &resourceInterface,
            &created);

        resource = created;
        return result;
    }

    internal static unsafe void Release(IntPtr unknown)
    {
        uint release = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)unknown)[SlotRelease])(unknown);
        _ = release;
    }
}
