using static Kolvir.Backend.Win32.D3D12;

namespace Kolvir.Backend.Win32;

/// <summary>
/// What a switch asks the application to do: rebuild every window's drawing surface.
/// </summary>
/// <remarks>
/// The service knows what the machine offers and which choice is in use; the application backend owns the
/// windows. This is the seam between them, so the service never has to know what a window is.
/// </remarks>
internal interface IWin32AccelerationTarget
{
    /// <summary>Switches every open window to <paramref name="option"/>.</summary>
    /// <param name="option">The choice, already known to be one this machine offers.</param>
    /// <param name="reason">One sentence saying what happened. Never null.</param>
    /// <returns>True when the windows are drawing with <paramref name="option"/> afterwards.</returns>
    bool Apply(GpuAccelerationOption option, out string reason);
}

/// <summary>
/// The Win32 answer to <see cref="IGpuAccelerationService"/>: Direct3D 12, Vulkan and OpenGL, each with
/// the GPUs that can actually serve it, and the CPU path underneath.
/// </summary>
/// <remarks>
/// <para>
/// A family is listed only when something under it works. Direct3D 12 is asked for its hardware
/// adapters and each one is tried with a device and a command queue before it is offered; Vulkan is
/// asked for its physical devices and one without a graphics queue family is dropped; OpenGL is
/// offered when <c>opengl32.dll</c> is present, because a WGL context cannot be made without a window
/// and an application may ask this before it has one. <c>KOLVIR_NO_D3D12</c> and <c>KOLVIR_NO_VULKAN</c>
/// remove their family too: a process told never to use a tier cannot use it.
/// </para>
/// <para>
/// The lists are the families' own enumeration order, and a device's index in its family is what the
/// device suffix on a value names: <c>d3d:10de-2504-1616</c> is the adapter with that PCI identity.
/// </para>
/// </remarks>
internal sealed class Win32GpuAccelerationService : GpuAccelerationService
{
    /// <summary>The name a settings list shows for the Direct3D 12 family.</summary>
    private const string Direct3D12Name = "Direct3D 12";

    /// <summary>The name a settings list shows for the Vulkan family.</summary>
    private const string VulkanName = "Vulkan";

    /// <summary>The name a settings list shows for the OpenGL family.</summary>
    private const string OpenGlName = "OpenGL";

    private readonly IWin32AccelerationTarget? _target;

    /// <summary>Creates the service a Win32 application resolves.</summary>
    /// <param name="target">
    /// What actually rebuilds the windows, or null when there is nothing to switch - the case a test or a
    /// backend built outside an application reaches.
    /// </param>
    internal Win32GpuAccelerationService(IWin32AccelerationTarget? target = null) => _target = target;

    /// <summary>
    /// The value a window created from now on should use, or null when nothing has been switched and the
    /// application's own option decides.
    /// </summary>
    /// <remarks>
    /// This is deliberately not <see cref="IGpuAccelerationService.Current"/>: Current is what a window
    /// actually built, which starts on the CPU path because nothing has drawn yet and may be the CPU path
    /// because the requested tier failed. What a new window needs is the request, not its outcome.
    /// </remarks>
    internal string? Requested { get; private set; }

    /// <inheritdoc />
    protected override bool ApplyCurrent(GpuAccelerationOption option, out string reason)
    {
        if (_target is null)
        {
            reason = "This application has no windows that can be switched.";
            return false;
        }

        if (!_target.Apply(option, out reason))
        {
            return false;
        }

        // Only a switch that took becomes what the next window asks for: a request that had to fall back
        // leaves the old value in place, so a second window does not inherit a failure.
        Requested = option.Value;
        return true;
    }

    /// <inheritdoc />
    protected override IReadOnlyList<GpuAccelerationType> Enumerate()
    {
        List<GpuAccelerationType> types = [];

        if (!Win32Gfx.Direct3D12Disabled)
        {
            var adapters = EnumerateAdapters();

            if (adapters.Count > 0)
            {
                types.Add(new GpuAccelerationType(GpuAccelerationKind.Direct3D12, Direct3D12Name, adapters));
            }
        }

        if (!Win32Gfx.VulkanDisabled)
        {
            var devices = Win32VulkanDevice.EnumerateDevices();

            if (devices.Count > 0)
            {
                types.Add(new GpuAccelerationType(GpuAccelerationKind.Vulkan, VulkanName, devices));
            }
        }

        if (OpenGlIsPresent())
        {
            types.Add(new GpuAccelerationType(GpuAccelerationKind.OpenGl, OpenGlName));
        }

        return types;
    }

    /// <summary>
    /// Records what a window came up with, which is what <see cref="IGpuAccelerationService.Current"/>
    /// reports. Null - the window is on its DIB - is the CPU path.
    /// </summary>
    /// <param name="surface">The tier the window built, or null for the CPU path.</param>
    internal void Report(IWin32GpuSurface? surface)
    {
        if (surface is null)
        {
            ReportCurrent(GpuAccelerationSyntax.CpuValue);
            return;
        }

        var kind = KindOf(surface.Tier);
        var value = GpuAccelerationSyntax.Format(kind, surface.DeviceKey);

        // The tier may have fallen back to a device the enumeration did not list - an adapter that
        // could not make a device when it was asked, or one that arrived since. Reporting the family's
        // first device keeps Current pointing at something a settings list can select.
        ReportCurrent(TryFindOption(value, out _) ? value : GpuAccelerationSyntax.Format(kind));    }

    /// <summary>Which family a tier's diagnostic name belongs to.</summary>
    /// <param name="tier">The tier's name: <c>d3d12</c>, <c>vulkan</c> or <c>gl</c>.</param>
    internal static GpuAccelerationKind KindOf(string tier) => tier switch
    {
        "d3d12" => GpuAccelerationKind.Direct3D12,
        "vulkan" => GpuAccelerationKind.Vulkan,
        "gl" => GpuAccelerationKind.OpenGl,
        _ => GpuAccelerationKind.Cpu,
    };

    /// <summary>
    /// The machine's hardware adapters, each one tried with a device and a command queue so that an
    /// adapter that cannot be drawn on is not offered.
    /// </summary>
    private static List<GpuAccelerationDevice> EnumerateAdapters()
    {
        List<GpuAccelerationDevice> adapters = [];

        if (!IsAvailable)
        {
            return adapters;
        }

        IntPtr factory = CreateFactory1(out _);

        if (factory == IntPtr.Zero)
        {
            return adapters;
        }

        try
        {
            // Every adapter first, then the decision: whether a software adapter is a fallback or a lie
            // depends on the whole list, and WARP is usually adapter 0 while a GPU is usually adapter 1.
            List<(IntPtr Adapter, DxgiAdapterDesc1 Description, bool IsSoftware)> found = [];

            for (uint index = 0; index < 16; index++)
            {
                IntPtr adapter = EnumAdapters1(factory, index);

                if (adapter == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    if (GetAdapterDesc1(adapter, out var description) && CanDrawOn(adapter))
                    {
                        found.Add((adapter, description, IsSoftware(description.Flags, Describe(description))));
                    }
                    else
                    {
                        // Nothing to keep: the handle is released with the rest of the list below.
                    }
                }
                finally
                {
                    // Released here rather than in the branch above: the tuple keeps the handle until the
                    // whole list has been read, and a released handle cannot be described later.
                }
            }

            bool machineHasHardware = found.Any(candidate => !candidate.IsSoftware);

            foreach (var (handle, description, isSoftware) in found)
            {
                IntPtr adapter = handle;

                try
                {
                    if (SkipAdapter(isSoftware, machineHasHardware, AllowSoftwareAdapter))
                    {
                        continue;
                    }

                    adapters.Add(new GpuAccelerationDevice(AdapterKey(description), Describe(description)));
                }
                finally
                {
                    Release(ref adapter);
                }
            }
        }
        finally
        {
            Release(ref factory);
        }

        return adapters;
    }

    /// <summary>True when a device and a direct queue can be made on this adapter.</summary>
    /// <param name="adapter">The <c>IDXGIAdapter1</c> to try.</param>
    private static bool CanDrawOn(IntPtr adapter)
    {
        IntPtr device = CreateDevice(adapter, out _);

        if (device == IntPtr.Zero)
        {
            return false;
        }

        IntPtr queue = IntPtr.Zero;

        try
        {
            queue = CreateCommandQueue(device, out _);
            return queue != IntPtr.Zero;
        }
        finally
        {
            Release(ref queue);
            Release(ref device);
        }
    }

    /// <summary>
    /// True when this machine has an OpenGL driver to make a context from. The context itself needs a
    /// window, so this is the most a listing can honestly say before one exists.
    /// </summary>
    private static bool OpenGlIsPresent()
    {
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad("opengl32.dll", out var handle))
        {
            return false;
        }

        System.Runtime.InteropServices.NativeLibrary.Free(handle);
        return true;
    }
}
