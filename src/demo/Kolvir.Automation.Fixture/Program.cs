using Kolvir;
using SkiaSharp;
#if !KOLVIR_AUTOMATION_OFF
using Kolvir.Feature.Automation;
using Kolvir.Feature.Automation.Generated;
#endif

namespace Kolvir.Automation.Fixture;

/// <summary>
/// The NativeAOT fixture for <c>dev-docs/AUTOMATION.md</c> D8: a window, a panel and two controls, on
/// the headless backend, published with <c>PublishAot=true</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It exists to be published twice and driven once.</b> Built with
/// <c>-p:AutomationFixtureAttach=false</c> it is the same application without automation; built
/// normally it attaches the automation server with the generated accessor set, and the difference
/// between the two images is the cost D8 accepted. A claim of AOT support that was never published
/// does not count, which is why this is a project rather than a paragraph.
/// </para>
/// <para>
/// The backend is the headless one on purpose: an image that needs a display cannot be driven on the
/// build machine that measured it, and what is being proved is the generated accessors inside a
/// NativeAOT image rather than which backend draws the window.
/// </para>
/// </remarks>
internal static class Program
{
    private static int Main(string[] args)
    {
        // The AOT publish folds SkiaSharp's native library into the executable, and this is what
        // extracts it and points the P/Invoke loader at it. It has to run before the first call into
        // Skia, and a build that publishes without embedding needs it too - it does nothing when the
        // library is sitting next to the executable.
        SkiaNativeLoader.EnsureLoaded(typeof(Program).Assembly);

        var options = new ApplicationOptions { ApplicationName = "Kolvir Automation Fixture" };
        using var application = new Application(new PumpingHeadlessBackend(), options);

        var greeting = new Label("Hello, Kolvir.") { Name = "greeting" };
        var input = new TextBox { Name = "input", Text = "initial" };
        var panel = new Panel { Name = "root" };
        panel.Controls.Add(greeting);
        panel.Controls.Add(input);

        var window = new Window("Fixture", panel) { ClientSize = new SKSize(480f, 240f) };
        application.MainWindow = window;
        window.Show();

#if !KOLVIR_AUTOMATION_OFF
        // The whole opt-in, and the whole of the property and event configuration: the generated set is
        // named here and nowhere else. No module initializer, no static registration, no reflection.
        application.UseAutomation(new AutomationOptions(PortFrom(args)), ControlAccessors.All);
#else
        _ = args;
#endif

        return application.Run();
    }

#if !KOLVIR_AUTOMATION_OFF
    /// <summary>The port to listen on: <c>--port N</c>, or 0 for one the operating system chooses.</summary>
    private static int PortFrom(string[] args)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], "--port", StringComparison.Ordinal)
                && int.TryParse(args[index + 1], out int port))
            {
                return port;
            }
        }

        return 0;
    }
#endif
}
