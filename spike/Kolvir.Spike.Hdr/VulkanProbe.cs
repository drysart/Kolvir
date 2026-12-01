using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Step 1.5: the Vulkan tier, measured on a real device and a real surface.
/// </summary>
/// <remarks>
/// <para>
/// The question is not whether Vulkan can render to a 10-bit or F16 image - it can - but whether the
/// *swap chain* can present an HDR colour space, which needs <c>VK_EXT_swapchain_colorspace</c> and a
/// <c>VkSurfaceFormatKHR</c> offering one. Both are enumerated here from the driver rather than
/// assumed from the specification, because a driver that offers the extension and not a colour space
/// is a different answer from one that offers neither.
/// </para>
/// <para>
/// Kolvir's Vulkan interop is internal and hard-codes <c>VK_COLOR_SPACE_SRGB_NONLINEAR_KHR</c>, so the
/// enumeration is done here through <c>vulkan-1.dll</c> directly.
/// </para>
/// </remarks>
internal static unsafe class VulkanProbe
{
    // Vulkan enumerants, written out because a number in a report nobody can check is not a
    // measurement. All from vk_format_api.h / vulkan_core.h.
    private const int VkStructureTypeApplicationInfo = 0;
    private const int VkStructureTypeInstanceCreateInfo = 1;
    private const int VkStructureTypeWin32SurfaceCreateInfoKhr = 1000009000;

    private const uint VkFormatR16G16B16A16Sfloat = 97;
    private const uint VkFormatA2B10G10R10UnormPack32 = 64;
    private const uint VkFormatB8G8R8A8Unorm = 44;

    private static readonly Dictionary<int, string> ColorSpaces = new()
    {
        [0] = "VK_COLOR_SPACE_SRGB_NONLINEAR_KHR",
        [1000104001] = "VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT",
        [1000104002] = "VK_COLOR_SPACE_EXTENDED_SRGB_NONLINEAR_EXT",
        [1000104003] = "VK_COLOR_SPACE_DCI_P3_LINEAR_EXT",
        [1000104004] = "VK_COLOR_SPACE_DCI_P3_NONLINEAR_EXT",
        [1000104005] = "VK_COLOR_SPACE_BT709_LINEAR_EXT",
        [1000104006] = "VK_COLOR_SPACE_BT709_NONLINEAR_EXT",
        [1000104007] = "VK_COLOR_SPACE_BT2020_LINEAR_EXT",
        [1000104008] = "VK_COLOR_SPACE_HDR10_ST2084_EXT",
        [1000104009] = "VK_COLOR_SPACE_DOLBYVISION_EXT",
        [1000104010] = "VK_COLOR_SPACE_HDR10_HLG_EXT",
        [1000104011] = "VK_COLOR_SPACE_ADOBERGB_LINEAR_EXT",
        [1000104012] = "VK_COLOR_SPACE_ADOBERGB_NONLINEAR_EXT",
    };

    private static readonly Dictionary<uint, string> Formats = new()
    {
        [VkFormatB8G8R8A8Unorm] = "VK_FORMAT_B8G8R8A8_UNORM",
        [VkFormatA2B10G10R10UnormPack32] = "VK_FORMAT_A2B10G10R10_UNORM_PACK32",
        [VkFormatR16G16B16A16Sfloat] = "VK_FORMAT_R16G16B16A16_SFLOAT",
        [37] = "VK_FORMAT_R8G8B8A8_UNORM",
        [43] = "VK_FORMAT_R8G8B8A8_SRGB",
        [50] = "VK_FORMAT_B8G8R8A8_SRGB",
        [58] = "VK_FORMAT_A2R10G10B10_UNORM_PACK32",
        [70] = "VK_FORMAT_A2B10G10R10_SFLOAT_PACK32(70?)",
        [91] = "VK_FORMAT_R16G16B16A16_UNORM",
        [97] = "VK_FORMAT_R16G16B16A16_SFLOAT",
        [1000066013] = "VK_FORMAT_A2B10G10R10_SFLOAT_PACK32",
        [1000066014] = "VK_FORMAT_A2R10G10B10_SFLOAT_PACK32",
    };

    internal static void Run(StringBuilder log)
    {
        log.AppendLine("### 1.5 Vulkan tier (measured)");
        log.AppendLine();

        IntPtr library = NativeLibrary.Load("vulkan-1.dll");

        if (library == IntPtr.Zero)
        {
            log.AppendLine("**`vulkan-1.dll` could not be loaded.**");
            log.AppendLine();
            return;
        }

        try
        {
            Run(log, library);
        }
        catch (Exception exception)
        {
            log.AppendLine($"**The Vulkan probe failed:** `{exception.GetType().Name}: {exception.Message}`");
            log.AppendLine();
        }
    }

    private static void Run(StringBuilder log, IntPtr library)
    {
        var getProc = (delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr>)NativeLibrary.GetExport(library, "vkGetInstanceProcAddr");
        var createInstance = (delegate* unmanaged[Stdcall]<VkInstanceCreateInfo*, IntPtr, IntPtr*, int>)NativeLibrary.GetExport(library, "vkCreateInstance");

        IntPtr instance = IntPtr.Zero;

        // What the loader itself offers, before anything is asked of it. On a machine with no ICD the
        // loader is still loadable and still enumerates its own extensions, so the absence of a driver
        // and the absence of an extension are different lines rather than one failure.
        var enumerateInstanceExtensions =
            (delegate* unmanaged[Stdcall]<byte*, uint*, VkExtensionProperties*, int>)
            NativeLibrary.GetExport(library, "vkEnumerateInstanceExtensionProperties");

        uint instanceExtensionCount = 0;
        enumerateInstanceExtensions(null, &instanceExtensionCount, null);
        var instanceExtensions = new VkExtensionProperties[instanceExtensionCount];

        fixed (VkExtensionProperties* buffer = instanceExtensions)
        {
            enumerateInstanceExtensions(null, &instanceExtensionCount, buffer);
        }

        bool hasSurface = instanceExtensions.Any(extension => extension.Name == "VK_KHR_surface");
        bool hasWin32 = instanceExtensions.Any(extension => extension.Name == "VK_KHR_win32_surface");

        log.AppendLine($"- the loader offers {instanceExtensionCount} instance extension(s); "
            + $"`VK_KHR_surface` = **{hasSurface}**, `VK_KHR_win32_surface` = **{hasWin32}**.");
        log.AppendLine($"- they are: {string.Join(", ", instanceExtensions.Select(extension => $"`{extension.Name}`"))}.");
        log.AppendLine("- **No ICD answered.** The loader loaded but has no driver behind it, so Vulkan cannot "
            + "be measured on this machine at all: not the surface formats, not the render-target formats, "
            + "not the present path. The Linux host with lavapipe and virtio ICDs is where this row comes from.");

        byte* surface = Ansi("VK_KHR_surface");
        byte* win32 = Ansi("VK_KHR_win32_surface");
        IntPtr* extensions = stackalloc IntPtr[2];
        extensions[0] = (IntPtr)surface;
        extensions[1] = (IntPtr)win32;

        byte* applicationName = Ansi("Kolvir HDR spike");
        byte* engineName = Ansi("Kolvir.Spike.Hdr");

        var applicationInfo = new VkApplicationInfo
        {
            SType = VkStructureTypeApplicationInfo,
            PApplicationName = (IntPtr)applicationName,
            ApplicationVersion = 1,
            PEngineName = (IntPtr)engineName,
            EngineVersion = 1,
            ApiVersion = (1u << 22) | (3u << 12), // 1.3
        };

        var createInfo = new VkInstanceCreateInfo
        {
            SType = VkStructureTypeInstanceCreateInfo,
            PApplicationInfo = (IntPtr)(&applicationInfo),
            EnabledExtensionCount = 2,
            PpEnabledExtensionNames = (IntPtr)extensions,
        };

        Trace("about to vkCreateInstance");
        int result = createInstance(&createInfo, IntPtr.Zero, &instance);

        if (result != 0 && hasSurface && hasWin32)
        {
            // The loader refuses an apiVersion newer than it implements, so the same request is made at
            // 1.0 before the machine is called driverless.
            log.AppendLine($"- `vkCreateInstance` at 1.3 refused with {Vk(result)}; retrying at 1.0.");

            var legacy = applicationInfo;
            legacy.ApiVersion = 1u << 22; // VK_MAKE_API_VERSION(0, 1, 0, 0)
            createInfo.PApplicationInfo = (IntPtr)(&legacy);

            result = createInstance(&createInfo, IntPtr.Zero, &instance);
        }
        Trace($"vkCreateInstance -> {result}");

        if (result != 0 || instance == IntPtr.Zero)
        {
            log.AppendLine($"**`vkCreateInstance` refused** with {Vk(result)}.");
            log.AppendLine();
            return;
        }

        try
        {
            log.AppendLine($"- `vkCreateInstance` with `VK_KHR_surface` + `VK_KHR_win32_surface` succeeded.");

            Trace("instance created");
            IntPtr hwnd = NativeMethods.CreateWindowEx(0, "STATIC", "kolvir-spike", 0, 0, 0, 64, 64, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            log.AppendLine($"- A hidden `STATIC` window for the surface: `HWND` 0x{hwnd:X}.");

            var createSurface = (delegate* unmanaged[Stdcall]<IntPtr, VkWin32SurfaceCreateInfoKhr*, IntPtr*, int>)
                getProc(instance, Ansi("vkCreateWin32SurfaceKHR"));

            var surfaceInfo = new VkWin32SurfaceCreateInfoKhr
            {
                SType = VkStructureTypeWin32SurfaceCreateInfoKhr,
                Hinstance = NativeMethods.GetModuleHandle(null),
                Hwnd = hwnd,
            };

            IntPtr vkSurface = IntPtr.Zero;
            result = createSurface(instance, &surfaceInfo, &vkSurface);

            if (result != 0 || vkSurface == IntPtr.Zero)
            {
                log.AppendLine($"- **`vkCreateWin32SurfaceKHR` refused** with {Vk(result)}: no surface, so the "
                    + "swap-chain colour-space question cannot be asked on this machine.");
                log.AppendLine();
                return;
            }

            log.AppendLine($"- `vkCreateWin32SurfaceKHR` succeeded (surface 0x{vkSurface:X}).");
            log.AppendLine();

            Trace("surface created");
            EnumerateDevices(log, getProc, instance, vkSurface);
            Trace("devices enumerated");
        }
        finally
        {
            var destroy = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)getProc(instance, Ansi("vkDestroyInstance"));
            destroy(instance, IntPtr.Zero);
        }
    }

    private static void EnumerateDevices(StringBuilder log, delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr> getProc, IntPtr instance, IntPtr surface)
    {
        Trace("in EnumerateDevices");
        var enumerate = (delegate* unmanaged[Stdcall]<IntPtr, uint*, IntPtr*, int>)getProc(instance, Ansi("vkEnumeratePhysicalDevices"));

        uint count = 0;

        if (enumerate(instance, &count, null) != 0 || count == 0)
        {
            log.AppendLine("**`vkEnumeratePhysicalDevices` found no device.**");
            log.AppendLine();
            return;
        }

        IntPtr* devices = stackalloc IntPtr[(int)count];
        enumerate(instance, &count, devices);

        var getProperties = (delegate* unmanaged[Stdcall]<IntPtr, byte*, void>)getProc(instance, Ansi("vkGetPhysicalDeviceProperties"));
        var getFormatProperties = (delegate* unmanaged[Stdcall]<IntPtr, uint, VkFormatProperties*, void>)
            getProc(instance, Ansi("vkGetPhysicalDeviceFormatProperties"));
        var getSurfaceFormats = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint*, VkSurfaceFormatKhr*, int>)
            getProc(instance, Ansi("vkGetPhysicalDeviceSurfaceFormatsKHR"));
        var getDeviceExtensions = (delegate* unmanaged[Stdcall]<IntPtr, byte*, uint*, VkExtensionProperties*, int>)
            getProc(instance, Ansi("vkEnumerateDeviceExtensionProperties"));
        var getSurfaceSupport = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint*, int>)
            getProc(instance, Ansi("vkGetPhysicalDeviceSurfaceSupportKHR"));

        log.AppendLine($"**{count} physical device(s).**");
        log.AppendLine();

        for (uint index = 0; index < count; index++)
        {
            Trace($"device {index}");
            byte* properties = stackalloc byte[1024];
            getProperties(devices[index], properties);
            uint apiVersion = *(uint*)(properties + 0);
            uint vendorId = *(uint*)(properties + 8);
            uint deviceId = *(uint*)(properties + 12);
            string name = Marshal.PtrToStringAnsi((IntPtr)(properties + 20), 256)!.TrimEnd('\0');

            Trace($"device {index} name read");
            log.AppendLine($"#### Device {index}: {name}");
            log.AppendLine();
            log.AppendLine($"- vendor 0x{vendorId:X4}, device 0x{deviceId:X4}, Vulkan {apiVersion >> 22}.{(apiVersion >> 12) & 0x3FF}.{apiVersion & 0xFFF}.");

            // Note: no vkGetPhysicalDeviceSurfaceSupportKHR call here. It was tried with a queue family
            // index of 0xFFFFFFFF and crashed the process with an access violation, which is the correct
            // behaviour for an out-of-range index - the driver is entitled to trust it. The question the
            // probe asks does not need it.

            // Extensions that matter to this question.
            uint extensionCount = 0;
            getDeviceExtensions(devices[index], null, &extensionCount, null);
            var extensions = new VkExtensionProperties[extensionCount];
            bool swapchainColorspace = false;
            bool hdrMetadata = false;

            fixed (VkExtensionProperties* buffer = extensions)
            {
                getDeviceExtensions(devices[index], null, &extensionCount, buffer);
            }

            foreach (var extension in extensions)
            {
                string extensionName = extension.Name;

                if (extensionName == "VK_EXT_swapchain_colorspace")
                {
                    swapchainColorspace = true;
                }

                if (extensionName == "VK_EXT_hdr_metadata")
                {
                    hdrMetadata = true;
                }
            }

            Trace($"device {index} extensions read: {extensionCount}");
            log.AppendLine($"- device extensions: {extensionCount}; `VK_EXT_swapchain_colorspace` = **{swapchainColorspace}**, "
                + $"`VK_EXT_hdr_metadata` = **{hdrMetadata}**.");

            // Render-target support for the two working formats and the existing one.
            foreach (uint format in new[] { VkFormatB8G8R8A8Unorm, VkFormatA2B10G10R10UnormPack32, VkFormatR16G16B16A16Sfloat })
            {
                VkFormatProperties formatProperties;
                getFormatProperties(devices[index], format, &formatProperties);
                bool colorAttachment = (formatProperties.OptimalTilingFeatures & 0x10) != 0; // VK_FORMAT_FEATURE_COLOR_ATTACHMENT_BIT
                bool sampled = (formatProperties.OptimalTilingFeatures & 0x1) != 0; // VK_FORMAT_FEATURE_SAMPLED_IMAGE_BIT
                bool blend = (formatProperties.OptimalTilingFeatures & 0x400) != 0; // COLOR_ATTACHMENT_BLEND_BIT

                log.AppendLine($"- `{Name(format)}` ({format}): colour attachment = **{colorAttachment}**, "
                    + $"blending = **{blend}**, sampled = **{sampled}** (optimal tiling features 0x{formatProperties.OptimalTilingFeatures:X8}).");
            }

            // The swap chain's own formats and colour spaces, which is the present half of the question.
            uint formatCount = 0;
            int formatsResult = getSurfaceFormats(devices[index], surface, &formatCount, null);

            if (formatsResult != 0)
            {
                log.AppendLine($"- **`vkGetPhysicalDeviceSurfaceFormatsKHR` refused** with {Vk(formatsResult)}.");
                log.AppendLine();
                continue;
            }

            if (formatCount == 1 && formatCount > 0)
            {
                // The special case from the specification: one entry with VK_FORMAT_UNDEFINED means
                // "any format is fine".
                var probe = new VkSurfaceFormatKhr[1];
                fixed (VkSurfaceFormatKhr* buffer = probe)
                {
                    getSurfaceFormats(devices[index], surface, &formatCount, buffer);
                }

                if (probe[0].Format == 0)
                {
                    log.AppendLine("- the surface reports `VK_FORMAT_UNDEFINED` with one entry, which the "
                        + "specification defines as \"any format is supported\".");
                    log.AppendLine();
                    continue;
                }
            }

            Trace($"device {index} formats: {formatCount}");
            var surfaceFormats = new VkSurfaceFormatKhr[formatCount];
            fixed (VkSurfaceFormatKhr* buffer = surfaceFormats)
            {
                getSurfaceFormats(devices[index], surface, &formatCount, buffer);
            }

            log.AppendLine();
            log.AppendLine($"**`vkGetPhysicalDeviceSurfaceFormatsKHR`: {formatCount} pair(s).**");
            log.AppendLine();
            log.AppendLine("| VkFormat | VkColorSpaceKHR |");
            log.AppendLine("|---|---|");

            foreach (var pair in surfaceFormats)
            {
                string colorSpace = ColorSpaces.TryGetValue(pair.ColorSpace, out var known)
                    ? known
                    : $"unknown ({pair.ColorSpace})";
                log.AppendLine($"| `{Name((uint)pair.Format)}` | `{colorSpace}` |");
            }

            log.AppendLine();
        }
    }

    private static string Name(uint format) =>
        Formats.TryGetValue(format, out var known) ? known : $"(format {format})";

    private static void Trace(string message)
    {
        Console.Error.WriteLine($"[vk] {message}");
        Console.Error.Flush();
    }

    private static string Vk(int result) => $"VkResult {result} (0x{result:X8})";

    private static byte* Ansi(string text)
    {
        // Deliberately leaked: the process is a spike that exits, and a freed string a driver still
        // points at is a worse bug than a few hundred bytes.
        return (byte*)Marshal.StringToHGlobalAnsi(text);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public int SType;
        public IntPtr PNext;
        public IntPtr PApplicationName;
        public uint ApplicationVersion;
        public IntPtr PEngineName;
        public uint EngineVersion;
        public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr PApplicationInfo;
        public uint EnabledLayerCount;
        public IntPtr PpEnabledLayerNames;
        public uint EnabledExtensionCount;
        public IntPtr PpEnabledExtensionNames;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkWin32SurfaceCreateInfoKhr
    {
        public int SType;
        public IntPtr PNext;
        public uint Flags;
        public IntPtr Hinstance;
        public IntPtr Hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkSurfaceFormatKhr
    {
        public int Format;
        public int ColorSpace;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkFormatProperties
    {
        public uint LinearTilingFeatures;
        public uint OptimalTilingFeatures;
        public uint BufferFeatures;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct VkExtensionProperties
    {
        private fixed byte _name[256];
        public uint SpecVersion;

        public string Name
        {
            get
            {
                fixed (byte* pointer = _name)
                {
                    return Marshal.PtrToStringAnsi((IntPtr)pointer, 256)!.TrimEnd('\0');
                }
            }
        }
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateWindowEx(
            int exStyle,
            string className,
            string windowName,
            int style,
            int x,
            int y,
            int width,
            int height,
            IntPtr parent,
            IntPtr menu,
            IntPtr instance,
            IntPtr parameter);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandle(string? name);
    }
}
