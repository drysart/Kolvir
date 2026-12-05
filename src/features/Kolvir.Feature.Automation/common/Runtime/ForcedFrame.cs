using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One window painted into a bitmap by <see cref="ForcedRenderer"/>: the pixels a forced frame
/// produced, and the size it produced them at. The caller owns the bitmap and disposes it.
/// </summary>
/// <remarks>
/// This is what a forced settle counts, and it is also the shape a screenshot needs, which is why
/// the renderer hands its product out rather than counting and discarding it.
/// </remarks>
internal sealed class ForcedFrame : IDisposable
{
    public ForcedFrame(Window window, SKSize size, SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(bitmap);

        Window = window;
        Size = size;
        Bitmap = bitmap;
    }

    /// <summary>The window that was painted.</summary>
    public Window Window { get; }

    /// <summary>The logical size the window was arranged and painted at.</summary>
    public SKSize Size { get; }

    /// <summary>The pixels. Disposed with this frame.</summary>
    public SKBitmap Bitmap { get; }

    public void Dispose() => Bitmap.Dispose();
}
