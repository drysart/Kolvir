using System.Runtime.InteropServices;

namespace Kolvir.Backend.Win32;

/// <summary>
/// The slice of Vulkan a windowed presenter needs: instance, surface, device, swapchain, and the
/// handful of calls that acquire and present an image. Everything else stays in the header files.
/// </summary>
/// <remarks>
/// <para>
/// Entry points are reached through the loader rather than by import, because <c>vulkan-1.dll</c> is
/// the only stable export set and the rest live behind <c>vkGetInstanceProcAddr</c>. The loader
/// itself is nullable: a machine with no Vulkan leaves <see cref="VulkanLoader.TryLoad"/> returning
/// null and the window stays on whatever tier it had.
/// </para>
/// <para>
/// Struct layouts follow the C headers exactly. They are written out by hand because the managed
/// side has no equivalent of the SDK, and a wrong field here is a silent corruption rather than a
/// compile error: VkPhysicalDeviceProperties, for instance, is about 824 bytes and must never be
/// described by a shorter struct.
/// </para>
/// </remarks>
internal static unsafe class Vulkan
{
    internal const int StructureTypeApplicationInfo = 0;
    internal const int StructureTypeInstanceCreateInfo = 1;
    internal const int StructureTypeDeviceQueueCreateInfo = 2;
    internal const int StructureTypeDeviceCreateInfo = 3;
    internal const int StructureTypeFenceCreateInfo = 8;
    internal const int StructureTypeWin32SurfaceCreateInfoKhr = 1000009000;
    internal const int StructureTypeSwapchainCreateInfoKhr = 1000001000;
    internal const int StructureTypePresentInfoKhr = 1000001002;

    internal const int StructureTypeSubmitInfo = 4;
    internal const int StructureTypeCommandPoolCreateInfo = 39;
    internal const int StructureTypeCommandBufferAllocateInfo = 40;
    internal const int StructureTypeCommandBufferBeginInfo = 42;
    internal const int StructureTypeImageMemoryBarrier = 45;
    internal const int StructureTypeSemaphoreCreateInfo = 9;
    internal const int StructureTypePhysicalDeviceProperties2 = 1000059001;
    internal const int StructureTypePhysicalDeviceIdProperties = 1000071004;
    internal const int FormatBgra8Unorm = 44;
    internal const int FormatBgra8Srgb = 50;
    internal const int FormatRgba8Unorm = 37;
    internal const int FormatRgba8Srgb = 43;

    internal const int ColorSpaceSrgbNonLinear = 0;
    internal const int PresentModeFifo = 2;
    internal const int SharingModeExclusive = 0;
    internal const int ImageTilingOptimal = 0;
    internal const int ImageLayoutUndefined = 0;
    internal const int ImageLayoutColorAttachment = 2;
    internal const int ImageLayoutPresentSrc = 1000001002;

    internal const uint QueueFamilyIgnored = 0xFFFFFFFF;
    internal const uint QueueFlagGraphics = 0x1;
    internal const uint CompositeAlphaOpaque = 0x1;

    // COLOR_ATTACHMENT is what presenting needs. Skia also inspects the usage flags of a texture it
    // wraps, so the swapchain asks for these alongside it, filtered by what the surface allows.
    internal const uint ImageUsageTransferSrc = 0x1;
    internal const uint ImageUsageTransferDst = 0x2;
    internal const uint ImageUsageSampled = 0x4;
    internal const uint ImageUsageColorAttachment = 0x10;

    internal const ulong TimeoutInfinite = 0xFFFFFFFFFFFFFFFF;

    // A swapchain that no longer matches its window: recreate it and present again.
    internal const int ErrorOutOfDateKhr = -1000001004;
    internal const int SuboptimalKhr = 1000001003;
    internal const int ErrorIncompatibleDriver = -9;

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkApplicationInfo
    {
        public int sType;
        public IntPtr pNext;
        public IntPtr pApplicationName;
        public uint applicationVersion;
        public IntPtr pEngineName;
        public uint engineVersion;
        public uint apiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkInstanceCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr pApplicationInfo;
        public uint enabledLayerCount;
        public IntPtr ppEnabledLayerNames;
        public uint enabledExtensionCount;
        public IntPtr ppEnabledExtensionNames;
    }

    /// <summary>
    /// <c>VkPhysicalDeviceProperties2</c>: the version-1 properties with room for a <c>pNext</c> chain.
    /// </summary>
    /// <remarks>
    /// <c>VkPhysicalDeviceProperties</c> is about 824 bytes - a struct this code only ever lets the
    /// driver write, never walks - so the block after <c>pNext</c> is declared as storage. The two fields
    /// read out of it by this project, the vendor and device ids, are the third and fourth words of that
    /// block: the header puts <c>apiVersion</c> and <c>driverVersion</c> first. The device name is
    /// deliberately not read from here, because the version-1 call already returns it and has been in
    /// use since the tier was written.
    /// </remarks>
    [StructLayout(LayoutKind.Explicit, Size = 16 + 824)]
    internal struct VkPhysicalDeviceProperties2
    {
        [FieldOffset(0)]
        public int sType;

        [FieldOffset(8)]
        public IntPtr pNext;

        [FieldOffset(16 + 8)]
        public uint vendorID;

        [FieldOffset(16 + 12)]
        public uint deviceID;
    }

    /// <summary>
    /// <c>VkPhysicalDeviceIDProperties</c>: the identities of one physical device.
    /// </summary>
    /// <remarks>
    /// <c>deviceUUID</c> is the one that matters here: the header requires it to be immutable for a given
    /// device across instances, processes, driver APIs, driver versions and system reboots, which is
    /// exactly what a saved setting needs. <c>driverUUID</c> and <c>deviceLUID</c> are not used - the
    /// first changes with the driver, and the second is only defined for the life of a boot session.
    /// </remarks>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct VkPhysicalDeviceIdProperties
    {
        [FieldOffset(0)]
        public int sType;

        [FieldOffset(8)]
        public IntPtr pNext;

        /// <summary>The first eight bytes of <c>deviceUUID</c>.</summary>
        [FieldOffset(16)]
        public ulong deviceUuidLow;

        /// <summary>The second eight bytes of <c>deviceUUID</c>.</summary>
        [FieldOffset(24)]
        public ulong deviceUuidHigh;

        [FieldOffset(32)]
        public ulong driverUuidLow;

        [FieldOffset(40)]
        public ulong driverUuidHigh;

        [FieldOffset(48)]
        public ulong deviceLUID;

        [FieldOffset(56)]
        public uint deviceNodeMask;

        [FieldOffset(60)]
        public int deviceLUIDValid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkQueueFamilyProperties
    {
        public uint queueFlags;
        public uint queueCount;
        public uint timestampValidBits;
        public uint minImageTransferGranularityWidth;
        public uint minImageTransferGranularityHeight;
        public uint minImageTransferGranularityDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDeviceQueueCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public uint queueFamilyIndex;
        public uint queueCount;
        public IntPtr pQueuePriorities;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkDeviceCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public uint queueCreateInfoCount;
        public IntPtr pQueueCreateInfos;
        public uint enabledLayerCount;
        public IntPtr ppEnabledLayerNames;
        public uint enabledExtensionCount;
        public IntPtr ppEnabledExtensionNames;
        public IntPtr pEnabledFeatures;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkWin32SurfaceCreateInfoKhr
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr hinstance;
        public IntPtr hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkExtent2D
    {
        public uint width;
        public uint height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSurfaceFormatKhr
    {
        public int format;
        public int colorSpace;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSurfaceCapabilitiesKhr
    {
        public uint minImageCount;
        public uint maxImageCount;
        public VkExtent2D currentExtent;
        public VkExtent2D minImageExtent;
        public VkExtent2D maxImageExtent;
        public uint maxImageArrayLayers;
        public uint supportedTransforms;
        public int currentTransform;
        public uint supportedCompositeAlpha;
        public uint supportedUsageFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSwapchainCreateInfoKhr
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr surface;
        public uint minImageCount;
        public int imageFormat;
        public int imageColorSpace;
        public VkExtent2D imageExtent;
        public uint imageArrayLayers;
        public uint imageUsage;
        public int imageSharingMode;
        public uint queueFamilyIndexCount;
        public IntPtr pQueueFamilyIndices;
        public int preTransform;
        public uint compositeAlpha;
        public int presentMode;
        public uint clipped;
        public IntPtr oldSwapchain;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkPresentInfoKhr
    {
        public int sType;
        public IntPtr pNext;
        public uint waitSemaphoreCount;
        public IntPtr pWaitSemaphores;
        public uint swapchainCount;
        public IntPtr pSwapchains;
        public IntPtr pImageIndices;
        public IntPtr pResults;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkFenceCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
    }

    /// <summary>Nothing to say: a binary semaphore is created with no flags and no pNext chain.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSemaphoreCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageSubresourceRange
    {
        public uint aspectMask;
        public uint baseMipLevel;
        public uint levelCount;
        public uint baseArrayLayer;
        public uint layerCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkImageMemoryBarrier
    {
        public int sType;
        public IntPtr pNext;
        public uint srcAccessMask;
        public uint dstAccessMask;
        public int oldLayout;
        public int newLayout;
        public uint srcQueueFamilyIndex;
        public uint dstQueueFamilyIndex;
        public IntPtr image;
        public VkImageSubresourceRange subresourceRange;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkSubmitInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint waitSemaphoreCount;
        public IntPtr pWaitSemaphores;
        public IntPtr pWaitDstStageMask;
        public uint commandBufferCount;
        public IntPtr pCommandBuffers;
        public uint signalSemaphoreCount;
        public IntPtr pSignalSemaphores;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandPoolCreateInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public uint queueFamilyIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandBufferAllocateInfo
    {
        public int sType;
        public IntPtr pNext;
        public IntPtr commandPool;
        public int level;
        public uint commandBufferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VkCommandBufferBeginInfo
    {
        public int sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr pInheritanceInfo;
    }

    /// <summary>The loader and the two entry points every other call is reached through.</summary>
    internal sealed unsafe class VulkanLoader
    {
        private VulkanLoader(IntPtr module, IntPtr getInstanceProcAddress, IntPtr getDeviceProcAddress)
        {
            Module = module;
            _getInstanceProcAddress = (delegate* unmanaged<IntPtr, byte*, IntPtr>)getInstanceProcAddress;
            _getDeviceProcAddress = (delegate* unmanaged<IntPtr, byte*, IntPtr>)getDeviceProcAddress;
        }

        internal IntPtr Module { get; }

        private readonly delegate* unmanaged<IntPtr, byte*, IntPtr> _getInstanceProcAddress;
        private readonly delegate* unmanaged<IntPtr, byte*, IntPtr> _getDeviceProcAddress;

        // A proc address is valid for the lifetime of its instance/device, which outlives every
        // caller here, so the per-frame lookups in Present/record are cached by (handle, name)
        // instead of re-marshalling the name and re-asking the driver every frame. Instance-level
        // entries are also valid with a null instance (loader entry points like vkCreateInstance),
        // which is what the (0, name) key covers. Lookups happen on the UI thread, so no lock.
        private readonly Dictionary<(IntPtr Handle, string Name), IntPtr> _instanceProcs = [];
        private readonly Dictionary<(IntPtr Handle, string Name), IntPtr> _deviceProcs = [];

        /// <summary>Loads <c>vulkan-1.dll</c> once; null means the machine has no Vulkan at all.</summary>
        internal static VulkanLoader? TryLoad()
        {
            if (Instance is not null)
            {
                return Instance;
            }

            if (Attempted)
            {
                return null;
            }

            Attempted = true;

            var module = NativeMethods.LoadLibraryW("vulkan-1.dll");

            if (module == IntPtr.Zero)
            {
                return null;
            }

            var getInstance = NativeMethods.GetProcAddress(module, "vkGetInstanceProcAddr");
            var getDevice = NativeMethods.GetProcAddress(module, "vkGetDeviceProcAddr");

            if (getInstance == IntPtr.Zero)
            {
                return null;
            }

            Instance = new VulkanLoader(module, getInstance, getDevice);
            return Instance;
        }

        private static VulkanLoader? Instance;
        private static bool Attempted;

        /// <summary>Resolves an instance-level entry point, or zero when this loader has none.</summary>
        internal IntPtr InstanceProc(IntPtr instance, string name)
        {
            if (_instanceProcs.TryGetValue((instance, name), out var cached))
            {
                return cached;
            }

            var bytes = Marshal.StringToCoTaskMemUTF8(name);

            try
            {
                var resolved = _getInstanceProcAddress(instance, (byte*)bytes);
                _instanceProcs[(instance, name)] = resolved;
                return resolved;
            }
            finally
            {
                Marshal.FreeCoTaskMem(bytes);
            }
        }

        /// <summary>Resolves a device-level entry point, falling back to the instance level.</summary>
        internal IntPtr DeviceProc(IntPtr device, IntPtr instance, string name)
        {
            if (device != IntPtr.Zero && _getDeviceProcAddress != null)
            {
                if (_deviceProcs.TryGetValue((device, name), out var cached))
                {
                    return cached;
                }

                var bytes = Marshal.StringToCoTaskMemUTF8(name);

                try
                {
                    var fromDevice = _getDeviceProcAddress(device, (byte*)bytes);

                    if (fromDevice != IntPtr.Zero)
                    {
                        _deviceProcs[(device, name)] = fromDevice;
                        return fromDevice;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(bytes);
                }
            }

            return InstanceProc(instance, name);
        }
    }
}
