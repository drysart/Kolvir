using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>One client area located inside a captured frame, in the frame's own pixels.</summary>
/// <param name="Left">The client area's left edge, in the image's pixels.</param>
/// <param name="Top">The client area's top edge, in the image's pixels.</param>
/// <param name="Width">How wide the client area is, in pixels.</param>
/// <param name="Height">How tall the client area is, in pixels.</param>
/// <param name="Scale">What one global point is worth in this image: the display's backing scale.</param>
/// <param name="FrameMatches">
/// Whether the image's height is the window's frame height at <paramref name="Scale"/>: false means the
/// image is not the frame this arithmetic assumed, and the caller refuses rather than cropping blind.
/// </param>
internal readonly record struct MacCaptureCrop(
    int Left,
    int Top,
    int Width,
    int Height,
    float Scale,
    bool FrameMatches);

/// <summary>
/// The three coordinate systems macOS puts between a request and a window, and the conversions between
/// them.
/// </summary>
/// <remarks>
/// <para>
/// <b>There are three, they disagree, and only one of them is what a request says.</b> Layer 4 hit the
/// same class of bug on Windows as a physical-versus-logical confusion; on macOS it is the same class of
/// bug with an axis flip on top, which is why every step is a named function with a test rather than
/// arithmetic buried in a P/Invoke call.
/// </para>
/// <list type="number">
/// <item>
/// <b>The protocol's space.</b> <c>x</c> and <c>y</c> in a request are logical pixels of what the
/// request names - the window's client area, or a control's own - measured from its top-left corner and
/// growing down. This is the same space Windows takes, and the same space <c>virtual</c> uses
/// everywhere.
/// </item>
/// <item>
/// <b>AppKit's space.</b> A <c>NSWindow</c>'s frame is a rectangle whose origin is the bottom-left of
/// the <em>main</em> display and whose <c>y</c> grows <em>up</em>. A secondary display to the left of the
/// main one therefore has a negative <c>x</c>, and one above it has a <c>y</c> greater than the main
/// display's height. Nothing in a request is ever in this space, and the portable
/// <see cref="Window.Location"/> is already converted out of it - which is why the flip lives here, where
/// it can be tested, rather than in the lookup that needs it.
/// </item>
/// <item>
/// <b>CoreGraphics' global display space.</b> Origin at the top-left of the main display, <c>y</c>
/// growing down, measured in <em>points</em> - the same points AppKit uses, so a 1440-point display is
/// 1440 wide here and 2880 pixels wide on a 2x panel. <c>CGEventPost</c> takes its mouse location in this
/// space, and <c>CGWindowListCopyWindowInfo</c> reports a window's bounds in it, which is what makes the
/// two comparable at all.
/// </item>
/// </list>
/// <para>
/// <b>So a request converts in one direction only.</b> A logical client point becomes a global display
/// point by adding it to the client area's origin, which is the window's frame top-left plus the title
/// bar's height - and no scaling happens on the way, because both ends of that addition are points. The
/// backing scale enters only where pixels do: in a capture's dimensions and crop.
/// </para>
/// </remarks>
internal static class MacCoordinateSpace
{
    /// <summary>
    /// The top edge of an AppKit rectangle, in CoreGraphics' global display space.
    /// </summary>
    /// <param name="primaryDisplayHeight">The main display's height, in points.</param>
    /// <param name="y">The AppKit <c>y</c> of the rectangle's bottom edge, in points.</param>
    /// <param name="height">The rectangle's height, in points.</param>
    /// <remarks>
    /// The flip, in one place. AppKit measures the bottom edge up from the main display's bottom; the
    /// global display space measures the top edge down from the main display's top, so the distance from
    /// the top is the display height minus the rectangle's top edge - and the rectangle's top edge in
    /// AppKit's terms is its origin plus its height. A rectangle whose top is at the top of the main
    /// display therefore converts to 0, which is the sanity check worth keeping in mind.
    /// </remarks>
    public static float AppKitTop(double primaryDisplayHeight, double y, double height) =>
        (float)(primaryDisplayHeight - y - height);

    /// <summary>An AppKit rectangle as a global display rectangle, both in points.</summary>
    public static SKRect AppKitRectToGlobal(
        double x,
        double y,
        double width,
        double height,
        double primaryDisplayHeight)
    {
        float top = AppKitTop(primaryDisplayHeight, y, height);

        return new SKRect((float)x, top, (float)(x + width), top + (float)height);
    }

    /// <summary>
    /// The top-left of a window's client area, in global display points.
    /// </summary>
    /// <param name="windowBounds">The window's frame, in global display points.</param>
    /// <param name="clientSize">The client area, in logical points.</param>
    /// <remarks>
    /// <b>The title bar's height is measured, not assumed.</b> A window's frame is taller than its client
    /// area by whatever chrome the platform draws above it, and on macOS that is the title bar: 28 points
    /// for a standard window, 0 for a borderless one, and not a constant this library may guess. The
    /// frame's own height and the client's height are both known - one from the window server, one from
    /// the portable window - so the difference is the answer, and the client's top edge is the frame's
    /// top edge plus it. That is why <c>AppKitApplicationBackend.ClientOriginOf</c> is not needed here,
    /// and why this does not cross the assembly boundary at all.
    /// </remarks>
    public static SKPoint ClientOrigin(SKRect windowBounds, SKSize clientSize) =>
        new(windowBounds.Left, windowBounds.Bottom - clientSize.Height);

    /// <summary>A logical client point as a global display point: an addition, and no scaling.</summary>
    public static SKPoint ClientToGlobal(SKPoint clientOrigin, SKPoint client) =>
        new(clientOrigin.X + client.X, clientOrigin.Y + client.Y);

    /// <summary>
    /// A global display point in the display's own pixels.
    /// </summary>
    /// <param name="global">The point, in global display points.</param>
    /// <param name="scale">The display's backing scale: 2 on a Retina display.</param>
    /// <remarks>
    /// What a native input reply reports as <c>screen</c>, so it is in the protocol's physical-pixel unit
    /// on both platforms rather than in each platform's own space - see <see cref="NativeScreenPoint"/>.
    /// </remarks>
    public static SKPoint ToPixels(SKPoint global, double scale) =>
        new((float)(global.X * scale), (float)(global.Y * scale));

    /// <summary>
    /// Where the client area lies inside a captured frame.
    /// </summary>
    /// <param name="windowBounds">The window's frame, in global display points.</param>
    /// <param name="clientSize">The client area, in logical points.</param>
    /// <param name="imageWidth">The captured image's width, in pixels.</param>
    /// <param name="imageHeight">The captured image's height, in pixels.</param>
    /// <remarks>
    /// <para>
    /// The scale is measured from the image rather than taken from the window, because those two are the
    /// same number only when the capture really came back at the display's backing scale - and the whole
    /// point of this function is to be right about a Retina display without trusting that. On a 2x
    /// display a 1280 by 820 client area in a frame 20 points taller is a 2560 by 1680 image, and the
    /// client area is its last 1640 rows.
    /// </para>
    /// <para>
    /// <see cref="MacCaptureCrop.FrameMatches"/> is the check that the image is the frame this arithmetic
    /// assumed. A window server that handed back a differently-scaled image would otherwise be cropped
    /// with the wrong offset and produce a picture that is subtly, silently wrong - the failure mode this
    /// layer exists to remove.
    /// </para>
    /// </remarks>
    public static MacCaptureCrop CropClientArea(
        SKRect windowBounds,
        SKSize clientSize,
        int imageWidth,
        int imageHeight)
    {
        if (windowBounds.Width <= 0f || windowBounds.Height <= 0f || imageWidth <= 0)
        {
            return new MacCaptureCrop(0, 0, 0, 0, 1f, false);
        }

        float scale = imageWidth / windowBounds.Width;
        float titleBar = windowBounds.Height - clientSize.Height;

        int top = Math.Max(0, (int)MathF.Round(titleBar * scale));
        int width = Math.Max(0, Math.Min(imageWidth, (int)MathF.Round(clientSize.Width * scale)));
        int height = Math.Max(0, Math.Min(imageHeight - top, (int)MathF.Round(clientSize.Height * scale)));

        // Two pixels of slack: a display at a non-integral scale can round a dimension by one, and a
        // window mid-resize can report a frame one point away from the one it was captured at.
        bool matches = Math.Abs(imageHeight - (windowBounds.Height * scale)) <= 2f;

        return new MacCaptureCrop(0, top, width, height, scale, matches);
    }
}
