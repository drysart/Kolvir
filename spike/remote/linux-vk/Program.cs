// The Vulkan half of the HDR working-space spike, for a Linux host with a real ICD and no display.
// Format support and the device's extension list are answered without a surface, so they are
// measured. The one thing this cannot answer is the swap chain's own VkSurfaceFormatKHR list,
// because creating a surface needs a display server.
using System.Runtime.InteropServices;

const int FormatB8G8R8A8Unorm = 44;
const int FormatA2R10G10B10UnormPack32 = 58;
const int FormatA2B10G10R10UnormPack32 = 64;
const int FormatR16G16B16A16Float = 97;

const uint FeatureSampledImage = 0x1;
const uint FeatureColorAttachment = 0x80;
const uint FeatureStorageImage = 0x2;
const uint FeatureColorAttachmentBlend = 0x100;

var names = new Dictionary<int, string>
{
    [FormatB8G8R8A8Unorm] = "VK_FORMAT_B8G8R8A8_UNORM",
    [FormatA2R10G10B10UnormPack32] = "VK_FORMAT_A2R10G10B10_UNORM_PACK32",
    [FormatA2B10G10R10UnormPack32] = "VK_FORMAT_A2B10G10R10_UNORM_PACK32",
    [FormatR16G16B16A16Float] = "VK_FORMAT_R16G16B16A16_SFLOAT",
};

unsafe
{
    var library = NativeLibrary.Load("libvulkan.so.1");
    var getProc = (delegate* unmanaged<IntPtr, byte*, IntPtr>)NativeLibrary.GetExport(library, "vkGetInstanceProcAddr");
    var createInstance = (delegate* unmanaged<VkInstanceCreateInfo*, IntPtr, IntPtr*, int>)NativeLibrary.GetExport(library, "vkCreateInstance");
    var enumerateInstanceExtensions = (delegate* unmanaged<byte*, uint*, VkExtensionProperties*, int>)NativeLibrary.GetExport(library, "vkEnumerateInstanceExtensionProperties");

    uint instanceExtensionCount = 0;
    enumerateInstanceExtensions(null, &instanceExtensionCount, null);
    var instanceExtensions = new VkExtensionProperties[instanceExtensionCount];

    fixed (VkExtensionProperties* buffer = instanceExtensions)
    {
        enumerateInstanceExtensions(null, &instanceExtensionCount, buffer);
    }

    Console.WriteLine($"instance extensions ({instanceExtensionCount}):");
    foreach (var extension in instanceExtensions)
    {
        Console.WriteLine($"  {extension.Name}");
    }

    Console.WriteLine();

    var applicationName = Ansi("Kolvir HDR spike");
    var engineName = Ansi("Kolvir.Spike.Hdr");

    var applicationInfo = new VkApplicationInfo
    {
        SType = 0,
        PApplicationName = (IntPtr)applicationName,
        ApplicationVersion = 1,
        PEngineName = (IntPtr)engineName,
        EngineVersion = 1,
        ApiVersion = (1u << 22) | (1u << 12),
    };

    var createInfo = new VkInstanceCreateInfo
    {
        SType = 1,
        PApplicationInfo = (IntPtr)(&applicationInfo),
    };

    // VK_EXT_headless_surface is how the surface-format list can be asked for without a display:
    // a headless surface has no window, but it still has formats and colour spaces.
    if (instanceExtensions.Any(extension => extension.Name == "VK_EXT_headless_surface"))
    {
        var headless = Ansi("VK_EXT_headless_surface");
        var enabled = stackalloc IntPtr[1];
        enabled[0] = (IntPtr)headless;
        createInfo.EnabledExtensionCount = 1;
        createInfo.PpEnabledExtensionNames = (IntPtr)enabled;
    }

    IntPtr instance = IntPtr.Zero;
    int result = createInstance(&createInfo, IntPtr.Zero, &instance);

    if (result != 0)
    {
        Console.WriteLine($"vkCreateInstance refused: {result}");
        return;
    }

    var enumerateDevices = (delegate* unmanaged<IntPtr, uint*, IntPtr*, int>)getProc(instance, Ansi("vkEnumeratePhysicalDevices"));
    var getProperties = (delegate* unmanaged<IntPtr, byte*, void>)getProc(instance, Ansi("vkGetPhysicalDeviceProperties"));
    var getFormatProperties = (delegate* unmanaged<IntPtr, int, VkFormatProperties*, void>)getProc(instance, Ansi("vkGetPhysicalDeviceFormatProperties"));
    var getDeviceExtensions = (delegate* unmanaged<IntPtr, byte*, uint*, VkExtensionProperties*, int>)getProc(instance, Ansi("vkEnumerateDeviceExtensionProperties"));

    uint count = 0;
    enumerateDevices(instance, &count, null);

    if (count == 0)
    {
        Console.WriteLine("no physical devices");
        return;
    }

    var devices = stackalloc IntPtr[(int)count];
    enumerateDevices(instance, &count, devices);

    Console.WriteLine($"{count} physical device(s)");
    Console.WriteLine();

    for (uint index = 0; index < count; index++)
    {
        var properties = stackalloc byte[1024];
        getProperties(devices[index], properties);

        uint apiVersion = *(uint*)(properties + 0);
        uint vendorId = *(uint*)(properties + 8);
        uint deviceId = *(uint*)(properties + 12);
        uint deviceType = *(uint*)(properties + 16);
        string name = Marshal.PtrToStringAnsi((IntPtr)(properties + 20), 256)!.TrimEnd('\0');

        Console.WriteLine($"device {index}: {name}");
        Console.WriteLine($"  vendor 0x{vendorId:X4} device 0x{deviceId:X4} type {DeviceType(deviceType)} Vulkan {apiVersion >> 22}.{(apiVersion >> 12) & 0x3FF}.{apiVersion & 0xFFF}");

        uint extensionCount = 0;
        getDeviceExtensions(devices[index], null, &extensionCount, null);
        var extensions = new VkExtensionProperties[extensionCount];

        fixed (VkExtensionProperties* buffer = extensions)
        {
            getDeviceExtensions(devices[index], null, &extensionCount, buffer);
        }

        var extensionNames = extensions.Select(extension => extension.Name).ToHashSet();
        Console.WriteLine($"  device extensions: {extensionCount}");
        Console.WriteLine($"  VK_EXT_swapchain_colorspace = {extensionNames.Contains("VK_EXT_swapchain_colorspace")}");
        Console.WriteLine($"  VK_EXT_hdr_metadata        = {extensionNames.Contains("VK_EXT_hdr_metadata")}");
        Console.WriteLine($"  VK_KHR_swapchain           = {extensionNames.Contains("VK_KHR_swapchain")}");

        foreach (int format in new[] { FormatB8G8R8A8Unorm, FormatA2B10G10R10UnormPack32, FormatA2R10G10B10UnormPack32, FormatR16G16B16A16Float })
        {
            VkFormatProperties formatProperties;
            getFormatProperties(devices[index], format, &formatProperties);
            uint features = formatProperties.OptimalTilingFeatures;

            Console.WriteLine($"  {names[format]} ({format}): colour attachment {Flag(features, FeatureColorAttachment)}, "
                + $"blend {Flag(features, FeatureColorAttachmentBlend)}, sampled {Flag(features, FeatureSampledImage)}, "
                + $"storage {Flag(features, FeatureStorageImage)} (0x{features:X8})");
        }

        Console.WriteLine();
    }
}

static string Flag(uint features, uint flag) => (features & flag) != 0 ? "yes" : "NO";

static string DeviceType(uint type) => type switch
{
    1 => "integrated",
    2 => "discrete",
    3 => "virtual",
    4 => "cpu",
    _ => $"other({type})",
};

static unsafe byte* Ansi(string text) => (byte*)Marshal.StringToHGlobalAnsi(text);

[StructLayout(LayoutKind.Sequential)]
internal struct VkApplicationInfo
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
internal struct VkInstanceCreateInfo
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
internal struct VkHeadlessSurfaceCreateInfoExt
{
    public int SType;
    public IntPtr PNext;
    public uint Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkSurfaceFormatKhr
{
    public int Format;
    public int ColorSpace;
}

[StructLayout(LayoutKind.Sequential)]
internal struct VkFormatProperties
{
    public uint LinearTilingFeatures;
    public uint OptimalTilingFeatures;
    public uint BufferFeatures;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct VkExtensionProperties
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
