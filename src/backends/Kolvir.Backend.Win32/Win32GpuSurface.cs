using SkiaSharp;

namespace Kolvir.Backend.Win32;

/// <summary>How a present ended, for whichever GPU tier served it.</summary>
internal enum Win32PresentResult
{
    /// <summary>The frame reached the window.</summary>
    Presented,

    /// <summary>The retained buffer failed; repaint once against the frame target and present again.</summary>
    RetryDirect,

    /// <summary>The context or the swap chain was lost; the window must fall back to its DIB.</summary>
    Lost,
}

/// <summary>Why an on-demand Skia cache purge did not run.</summary>
internal enum Win32SkiaCacheRefusal
{
    /// <summary>The purge ran.</summary>
    None,

    /// <summary>This window has no GPU tier at all: it draws on the CPU path.</summary>
    CpuPath,

    /// <summary>A frame was being painted, and the paint owns the context until it returns.</summary>
    Painting,

    /// <summary>The caller does not own the window's thread, which the context is bound to.</summary>
    WrongThread,

    /// <summary>The tier's context is gone, so there is nothing left to purge.</summary>
    NoContext,
}

/// <summary>
/// The window's drawing seam: whichever GPU tier is in use, it hands the host a Skia surface to paint
/// into and turns what was painted into a frame on screen.
/// </summary>
/// <remarks>
/// The two implementations answer the same questions differently. The GL tier wraps the window's
/// default framebuffer and keeps a retained offscreen buffer that it blits in; the Vulkan tier has no
/// default framebuffer to wrap, so it renders into a retained GPU texture and draws that into an
/// image the swap chain handed it. The host does not know which is in front of it, which is what lets
/// a window fall from one to the other without changing anything above this line.
/// </remarks>
internal interface IWin32GpuSurface : IDisposable
{
    /// <summary>What the host paints into: the retained buffer when there is one.</summary>
    SKSurface? Surface { get; }

    /// <summary>True while the retained buffer is the paint target.</summary>
    bool HasRetainedBuffer { get; }

    /// <summary>True when the retained contents are undefined and a full paint is owed.</summary>
    bool NeedsFullRepaint { get; }

    /// <summary>Consumes the full-repaint flag; the frame that asks is the one that clears it.</summary>
    bool TakeNeedsFull();

    /// <summary>The tier's name, which is also the word its diagnostic line starts with.</summary>
    string Tier { get; }

    /// <summary>The adapter this tier is drawing on, for the window's diagnostic line.</summary>
    string Renderer { get; }

    /// <summary>
    /// The GPU's identity within its family, which is what a <see cref="GpuAccelerationOption"/> device
    /// suffix names. Empty when the family has one implicit device, which is the case for the GL tier.
    /// </summary>
    string DeviceKey { get; }

    /// <summary>
    /// The DXGI swap chain a display capability query asks about present colour spaces, or zero for a
    /// tier that has no DXGI chain.
    /// </summary>
    /// <remarks>
    /// Borrowed, not owned: the query must not release it, and the surface remains its owner. The GL
    /// and Vulkan tiers answer zero, which makes their present answers unknown rather than inventing
    /// them.
    /// </remarks>
    IntPtr PresentChain => IntPtr.Zero;

    /// <summary>Binds the drawing context to the calling (UI) thread, where the tier needs that.</summary>
    bool MakeCurrent();

    /// <summary>
    /// Re-reads the output and re-negotiates whatever depends on it, for a display that can have
    /// changed under the window: another monitor, a mode change, a DPI change, a resize.
    /// </summary>
    /// <remarks>
    /// A tier whose present target has nothing to negotiate - the GL and Vulkan tiers hand their
    /// frames to a platform-owned surface - leaves this empty.
    /// </remarks>
    void RenegotiateOutput()
    {
    }

    /// <summary>Resizes the drawing surface; false means the tier must be dropped.</summary>
    bool Resize(int width, int height);

    /// <summary>Puts what was painted on screen.</summary>
    Win32PresentResult Present();

    /// <summary>Drops the retained buffer so the next frame paints against the frame target.</summary>
    void DropRetainedBuffer();

    /// <summary>
    /// What Skia's GPU resource cache holds right now, in bytes, and the most it may hold - the pair a
    /// drag-resize either keeps bounded or does not.
    /// </summary>
    /// <returns>False on a tier with no <c>GRContext</c> to ask.</returns>
    bool TryGetSkiaCacheUsage(out long bytes, out long limit);

    /// <summary>
    /// Flushes and purges the tier's Skia context, the same sequence a resize uses, so what it was
    /// holding can go back to the driver. The retained contents are then treated as undefined: a
    /// purge can release the resources the painted frame was made from.
    /// </summary>
    /// <returns>False when the tier has no context to purge.</returns>
    bool PurgeSkiaCache();
}
