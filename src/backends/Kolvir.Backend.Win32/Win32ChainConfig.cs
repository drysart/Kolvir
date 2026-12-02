namespace Kolvir.Backend.Win32;

/// <summary>
/// The one place a swap chain's pacing is configured: its maximum frame latency and the waitable object
/// that both bounds the queue and tells a present when it may go.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because the configuration is chain state and chains are made in more than one
/// place.</b> A window's chain is created once, then reallocated on every size change, and a window
/// that is rebuilt - for the graphics tier, for the HDR preference, for a new surface - gets another
/// one. A handle cached from the first chain and left in a field is a handle that may no longer belong
/// to anything: a wait on it never signals, so every present runs its whole bound and repaints arrive
/// frames apart with the message pump perfectly free. That is a fault that reads as "the UI is laggy"
/// rather than as a broken chain, which is why it must be impossible to have a stale one.
/// </para>
/// <para>
/// So there is exactly one function, it is called wherever a chain comes into being or is reallocated,
/// and it reports the handle it produced rather than leaving a caller to remember to ask for it.
/// </para>
/// </remarks>
internal static class Win32ChainConfig
{
    /// <summary>What a chain is configured with now.</summary>
    /// <param name="Waitable">The frame-latency waitable object, or zero when the chain has none.</param>
    /// <param name="MaximumFrameLatency">The latency the chain was set to, or zero when it was not set.</param>
    /// <param name="BufferCount">How many buffers the chain has, which bounds the queue with the latency.</param>
    internal readonly record struct Result(IntPtr Waitable, uint MaximumFrameLatency, uint BufferCount);

    /// <summary>
    /// The latency a window asks for: one frame in flight, which is the lowest the API allows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One is the right default for a window that follows input - it is what keeps a drag attached to the
    /// pointer - and it is also a throttle: with three buffers, a latency of one lets the CPU be exactly one
    /// frame ahead, so the next present can block in the driver until the previous frame retires whatever
    /// the waitable says. That is a configuration cost rather than a defect, and it is measurable:
    /// </para>
    /// <para>
    /// <c>KOLVIR_FRAME_LATENCY=2</c> (or 3) raises it for a run, so the two can be compared on the machine
    /// that feels slow instead of being argued about here.
    /// </para>
    /// </remarks>
    internal static readonly uint WindowLatency = ResolveLatency();

    private static uint ResolveLatency()
    {
        string? value = Environment.GetEnvironmentVariable("KOLVIR_FRAME_LATENCY");

        return value is "2" or "3" ? uint.Parse(value) : 1;
    }

    /// <summary>
    /// Configures <paramref name="swapChain"/> for a window that follows input, and returns what it now
    /// has.
    /// </summary>
    /// <param name="swapChain">The chain, just created or just reallocated.</param>
    /// <param name="bufferCount">How many buffers it has.</param>
    /// <remarks>
    /// A chain that cannot be configured is still a usable chain - the caller presents anyway and does
    /// not wait - so this never fails: it reports a zero handle and the callers treat that as unpaced.
    /// The latency is set before the handle is asked for, because the handle is what the driver throttles
    /// against that setting.
    /// </remarks>
    internal static Result Apply(IntPtr swapChain, uint bufferCount)
    {
        if (swapChain == IntPtr.Zero)
        {
            return new Result(IntPtr.Zero, 0, bufferCount);
        }

        int latency = D3D12.SetMaximumFrameLatency(swapChain, WindowLatency);
        IntPtr waitable = latency >= 0 ? D3D12.GetFrameLatencyWaitableObject(swapChain) : IntPtr.Zero;

        return new Result(waitable, latency >= 0 ? WindowLatency : 0, bufferCount);
    }
}
