using SkiaSharp;

namespace Kolvir.Feature.Automation.Tests;

/// <summary>Windows for the suite to drive, opened and laid out with no display involved.</summary>
/// <remarks>
/// The headless backend never lays a tree out on its own - it has no compositor to ask for a frame - so a
/// test that wants a control to have bounds has to paint once. That is what <see cref="Layout"/> does, and
/// it is the same <see cref="UiHost.Paint"/> the sample's pump and the automation's own virtual shot use.
/// </remarks>
internal static class TestWindow
{
    /// <summary>Creates a window with <paramref name="content"/>, shows it and lays it out once.</summary>
    /// <param name="harness">The session a script would address the window through.</param>
    /// <param name="title">The window's title.</param>
    /// <param name="content">The control tree, or null for a window with none.</param>
    /// <param name="clientSize">The client area, or 320 by 240.</param>
    /// <remarks>
    /// It asks the session for a listing before returning, which is not decoration: an id is issued by
    /// the first command that names a window, so a test that addressed <c>"w1"</c> without one would be
    /// talking about a window the server has never seen. A script does the same thing, and the assertion
    /// this makes possible - <c>"w1"</c> means the window that was just opened - is the id rule itself.
    /// </remarks>
    public static Window Open(
        ProtocolHarness harness,
        string title,
        Control? content,
        SKSize? clientSize = null)
    {
        ArgumentNullException.ThrowIfNull(harness);

        // The root fills the client area, which is what an application's own window does with its
        // content and what gives a control somewhere to be.
        if (content is not null)
        {
            content.Dock = DockStyle.Fill;
        }

        var window = new Window(title, content)
        {
            ClientSize = clientSize ?? new SKSize(320f, 240f),
        };

        window.Show();
        Layout(window);

        harness.Send("""{"id":0,"cmd":"window.list"}""");
        return window;
    }

    /// <summary>Paints the window once, which is what gives its controls their bounds.</summary>
    public static void Layout(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        SKSize size = window.ClientSize;
        var info = new SKImageInfo(
            Math.Max(1, (int)MathF.Round(size.Width)),
            Math.Max(1, (int)MathF.Round(size.Height)),
            SKColorType.Bgra8888,
            SKAlphaType.Premul);

        using SKSurface surface = SKSurface.Create(info);
        window.Host.Paint(surface.Canvas, full: true);
    }

    /// <summary>The centre of <paramref name="control"/> in the window's client coordinates.</summary>
    public static SKPoint Centre(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        SKPoint origin = control.GetPositionInHost();

        return new SKPoint(origin.X + (control.Width / 2f), origin.Y + (control.Height / 2f));
    }
}
