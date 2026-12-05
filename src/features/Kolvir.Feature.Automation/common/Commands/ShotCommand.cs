using System.Security.Cryptography;
using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>shot</c>: a window or a control as a PNG, in either mode.
/// </summary>
/// <remarks>
/// <para>
/// <b><c>virtual</c> paints the control tree into an <see cref="SKBitmap"/> with no window and no
/// compositor involved.</b> It calls <see cref="UiHost.Paint"/>, which is the same paint the headless
/// backend's <c>RenderTo</c> and the sample's <c>--render</c> go through, rather than a second painting
/// path that would have to be kept in step with the first. A control shot is the same paint with the
/// canvas translated by the control's position, so the result is the control's subtree in its own
/// coordinates and at its own size.
/// </para>
/// <para>
/// <b><c>native</c> prints the window.</b> On Windows that is <c>PrintWindow</c> with
/// <c>PW_RENDERFULLCONTENT</c>, cropped to the client area; see <see cref="IPlatformInput.Capture"/> and
/// the Windows half for why the window DC is not used. A native control shot is that capture cropped to
/// the control.
/// </para>
/// <para>
/// <b>The two modes report different pixel counts, deliberately and on purpose.</b> A virtual shot is
/// the size of the control tree in <em>logical</em> pixels, because that is the unit the tree is laid
/// out and painted in; a native shot is the client area in <em>physical</em> pixels, because that is
/// what the compositor presents. A 1280 by 820 window at 150% is a 1280 by 820 image virtually and a
/// 1920 by 1230 one natively, and the reply's <c>scaleFactor</c> is how a script knows which it has. The
/// alternative - multiplying the virtual paint by the scale - would mean inventing a device transform
/// for a tree that has none, and the numbers would still not match what the screen shows.
/// </para>
/// <para>
/// <b>A large image is a continuation, not a bigger line.</b> The protocol caps a line at
/// <see cref="AutomationProtocol.MaxLineLength"/> bytes and a 1080p PNG in base64 is past it, so the
/// reply may be several response lines with the same id: the first carries the header and says how many
/// slices there are, and each slice carries a <c>chunk</c> index, a <c>data</c> string and whether it is
/// the last. A client concatenates the <c>data</c> strings in <c>chunk</c> order and base64-decodes the
/// result. <c>sha256</c> is over the encoded PNG, so a client can prove the reassembly before it decodes
/// it. Nothing about this changes any existing command's reply, which is why the protocol version does
/// not move: a client written against version 1 cannot send <c>shot</c>, so no such client can be
/// handed a continuation it does not understand.
/// </para>
/// </remarks>
internal static class ShotCommand
{
    internal const string Name = "shot";

    /// <summary>
    /// The most base64 characters one continuation line carries.
    /// </summary>
    /// <remarks>
    /// A quarter of <see cref="AutomationProtocol.MaxLineLength"/>: large enough that an ordinary shot is
    /// two or three lines rather than fifty, small enough that a line plus its envelope has eight times
    /// the cap's room to spare. A multiple of four so that a client that chose to decode a slice on its
    /// own would find whole base64 quanta, even though the documented contract is to concatenate first.
    /// </remarks>
    internal const int ChunkChars = AutomationProtocol.MaxLineLength / 4;

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        AutomationInputMode mode = InputModes.Read(context, request);
        InputModes.Require(mode, Name);
        InputModes.RequireFacility(mode, Name, PlatformInput.Current.Availability.Screenshots, "a screenshot");

        Window window = Resolve(context, request, out Control? control, out string? controlId);

        Capture capture = mode == AutomationInputMode.Native
            ? CaptureNative(context, window, control, request)
            : CaptureVirtual(context, window, control);

        using SKBitmap bitmap = capture.Bitmap;
        byte[] png = Encode(bitmap, capture.Width, capture.Height);
        string base64 = Convert.ToBase64String(png);
        int chunks = Math.Max(1, (base64.Length + ChunkChars - 1) / ChunkChars);

        result.WriteStartObject();
        result.WriteString("window", context.Windows.IdOf(window));

        if (controlId is not null)
        {
            result.WriteString("control", controlId);
        }

        result.WriteString("mode", ProtocolText.ModeName(mode));
        result.WriteString("format", "png");
        result.WriteNumber("width", capture.Width);
        result.WriteNumber("height", capture.Height);
        result.WriteNumber("bytes", png.Length);
        result.WriteString("sha256", Convert.ToHexStringLower(SHA256.HashData(png)));

        // What one logical pixel is worth in the image, so a script can tell a 1x capture from a 2x one
        // without guessing from the dimensions. It is 1 in virtual mode by construction and the window's
        // own scale natively.
        result.WriteNumber("scaleFactor", capture.ScaleFactor);
        result.WriteBoolean("chunked", chunks > 1);
        result.WriteNumber("chunks", chunks);

        // The header is slice zero, so every chunked reply and every single-line one have the same
        // shape: a chunk index, a slice of base64, and whether it was the last. A client either finds
        // `last` true on the line it read and decodes, or reads on until it does.
        result.WriteNumber("chunk", 0);
        result.WriteString("data", base64.AsSpan(0, Math.Min(ChunkChars, base64.Length)));
        result.WriteBoolean("last", chunks == 1);
        result.WriteEndObject();

        // The remaining slices, as response lines with the same id, written immediately after the
        // header and before anything else on this connection: the session writes everything a request
        // produced in one go.
        for (int index = 1; index < chunks; index++)
        {
            int slice = index;
            int from = slice * ChunkChars;
            int length = Math.Min(ChunkChars, base64.Length - from);

            context.AddContinuation(
                id => ResponseWriter.Result(
                    id,
                    chunk =>
                    {
                        chunk.WriteStartObject();
                        chunk.WriteNumber("chunk", slice);
                        chunk.WriteString("data", base64.AsSpan(from, length));
                        chunk.WriteBoolean("last", slice == chunks - 1);
                        chunk.WriteEndObject();
                    }));
        }
    }

    /// <summary>Paints the tree into a bitmap of the requested rectangle, in logical pixels.</summary>
    /// <remarks>
    /// The size is the control's own, or the window's client area. The window's paint is the same walk
    /// either way: a control shot translates the canvas by the control's position so that the subtree
    /// lands at the origin of a surface the control's size, and the surface's own bounds do the clipping.
    /// That is why a control shot is the control's size rather than the window's, and why it costs one
    /// paint rather than a second implementation of painting.
    /// </remarks>
    private static Capture CaptureVirtual(CommandContext context, Window window, Control? control)
    {
        return UiThread.Read(
            context.Application,
            () =>
            {
                if (window.IsClosed)
                {
                    throw WindowAddress.Closed(context.Windows.IdOf(window));
                }

                UiHost host = control is null ? window.Host : control.Host
                    ?? throw new AutomationCommandException(
                        AutomationErrorCodes.UnknownControl,
                        $"The control \"{control.Name}\" is not attached to a host, so there is nothing "
                        + "to paint.");

                SKRect bounds = control is null
                    ? new SKRect(0f, 0f, host.ClientSize.Width, host.ClientSize.Height)
                    : BoundsOf(control);

                int width = Math.Max(1, (int)MathF.Round(bounds.Width));
                int height = Math.Max(1, (int)MathF.Round(bounds.Height));
                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

                SKBitmap bitmap = new(info);
                using var canvas = new SKCanvas(bitmap);

                canvas.Save();
                canvas.Translate(-bounds.Left, -bounds.Top);

                // A full paint rather than a partial one: the surface is not the host's, so the host's
                // dirty region describes a different rectangle and using it would clip the shot to
                // whatever happened to be repainted last.
                host.Paint(canvas, full: true);
                canvas.Restore();

                return new Capture(bitmap, width, height, ScaleFactor: 1f);
            });
    }

    /// <summary>The rectangle a control paints into, in its host's coordinates.</summary>
    /// <remarks>
    /// <see cref="Control.GetPositionInHost"/> with <see cref="Control.Size"/> scaled by
    /// <see cref="Control.EffectiveScaleMultiplier"/> is the same fold the host's damage rules perform,
    /// and it is public, so this needs no access the layer does not already have.
    /// </remarks>
    private static SKRect BoundsOf(Control control)
    {
        SKPoint origin = control.GetPositionInHost();
        SKSize size = control.Size;
        float scale = control.EffectiveScaleMultiplier;

        return new SKRect(
            origin.X,
            origin.Y,
            origin.X + (size.Width * scale),
            origin.Y + (size.Height * scale));
    }

    /// <summary>Captures the window as the compositor shows it, in physical pixels.</summary>
    /// <remarks>
    /// <para>
    /// <b>A native capture settles first, through the same <see cref="FrameSync"/> that <c>input</c> and
    /// <c>sync</c> use, and on macOS that is not politeness.</b> ScreenCaptureKit lists only windows the
    /// window server has seen drawn, so a capture issued against a window that exists but has not
    /// presented a frame yet answers "not in the shareable list" - measured on a freshly launched sample
    /// on macOS 27.2, the request was refused at 480 ms and the identical request straight after a
    /// <c>sync</c> returned 2560 by 1592 at 815 ms. A virtual capture needs none of this: it paints the
    /// tree itself, and that paint is the frame.
    /// </para>
    /// <para>
    /// <b>It does not force a render.</b> <c>sync force:true</c> exists for a window nothing will paint;
    /// a native capture is asking what the compositor shows, so a picture the force painted rather than
    /// the application presenting is the wrong answer to that question. And a settle that finds no frame
    /// is not a failed capture either, so its <c>sync_timeout</c> is swallowed and the capture
    /// attempted: Windows can photograph a window nothing painted, and macOS answers with its own
    /// sentence about why it cannot.
    /// </para>
    /// </remarks>
    private static Capture CaptureNative(
        CommandContext context,
        Window window,
        Control? control,
        JsonElement request)
    {
        try
        {
            FrameSync.Settle(context, FrameSync.Timeout(context, request), force: false, out _);
        }
        catch (AutomationCommandException ex) when (ex.Code == AutomationErrorCodes.SyncTimeout)
        {
            // Attempted anyway; the capture has its own answer for a window that cannot be photographed.
        }

        return UiThread.Read(
            context.Application,
            () =>
            {
                if (window.IsClosed)
                {
                    throw WindowAddress.Closed(context.Windows.IdOf(window));
                }

                SKBitmap full = PlatformInput.Current.Capture(window);
                float scale = window.ScaleFactor;

                if (control is null)
                {
                    return new Capture(full, full.Width, full.Height, scale);
                }

                if (!ReferenceEquals(control.Host, window.Host))
                {
                    throw new AutomationCommandException(
                        AutomationErrorCodes.NativeUnavailable,
                        $"The control \"{control.Name}\" is in a popup, whose position inside the window "
                        + "is not part of the public API, so this build cannot say which part of the "
                        + "capture belongs to it. Send \"mode\":\"virtual\" - it paints the popup's own "
                        + "host and needs no conversion.");
                }

                SKRect bounds = BoundsOf(control);
                var source = new SKRect(
                    bounds.Left * scale,
                    bounds.Top * scale,
                    bounds.Right * scale,
                    bounds.Bottom * scale);

                int width = Math.Max(1, (int)MathF.Round(source.Width));
                int height = Math.Max(1, (int)MathF.Round(source.Height));

                var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                var cropped = new SKBitmap(info);

                using (var canvas = new SKCanvas(cropped))
                {
                    var destination = new SKRect(0f, 0f, width, height);
                    canvas.DrawBitmap(full, source, destination, new SKSamplingOptions(SKFilterMode.Nearest));
                }

                full.Dispose();
                return new Capture(cropped, width, height, scale);
            });
    }

    private static byte[] Encode(SKBitmap bitmap, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData? data = image.Encode(SKEncodedImageFormat.Png, 100);

        return data?.ToArray()
            ?? throw new AutomationCommandException(
                AutomationErrorCodes.InternalError,
                $"The {width} by {height} frame could not be encoded as PNG.");
    }

    private static Window Resolve(
        CommandContext context,
        JsonElement request,
        out Control? control,
        out string? controlId)
    {
        control = null;
        controlId = null;

        if (request.TryGetProperty("control", out _) || request.TryGetProperty("controlName", out _))
        {
            control = ControlAddress.Resolve(context, request, out string id);
            controlId = id;

            return control.Window
                ?? throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownControl,
                    $"The control \"{control.Name}\" is not in a window, so there is nothing to paint.");
        }

        return WindowAddress.Resolve(context, request, out _);
    }

    /// <summary>One captured frame: the pixels, their size, and what a logical pixel is worth in them.</summary>
    private readonly record struct Capture(SKBitmap Bitmap, int Width, int Height, float ScaleFactor);
}
