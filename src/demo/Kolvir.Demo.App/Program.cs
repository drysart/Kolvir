using SkiaSharp;
using System.Text;
using Kolvir;
using Kolvir.Feature.AnimatedGif;
using Kolvir.Feature.AnimatedWebp;
using Kolvir.Feature.Animations;
using Kolvir.Feature.AssetLoading;
using Kolvir.Feature.AssetLoading.Imaging;
using Kolvir.Feature.Audio;
using Kolvir.Feature.Audio.Flac;
using Kolvir.Feature.Audio.Mp3;
using Kolvir.Feature.Audio.Ogg;
using Kolvir.Feature.Badges;
using Kolvir.Demo;
using Kolvir.Feature.Automation;
using Kolvir.Feature.Automation.Generated;
using Kolvir.Feature.DragDrop;
using Kolvir.Feature.Svg;
using Kolvir.Feature.WoffFonts;

#if WINDOWS
using Kolvir.Backend.Win32;
using Kolvir.Backend.Win32.HdrDiagnostics;
#elif MACOS
using Kolvir.Backend.AppKit;
#else
using Kolvir.Backend.Gtk4;
#endif

namespace Kolvir.Demo.App;

/// <summary>
/// The one application, built for whichever platform is compiling it. Everything platform specific
/// lives behind <see cref="Kolvir.IApplicationBackend"/>, so the only difference between the
/// three builds is which backend this file names and how it reads the desktop's font and
/// appearance.
/// </summary>
/// <remarks>
/// Each OS builds exactly one target framework (<c>net10.0-windows</c>, <c>net10.0-macos</c> or
/// <c>net10.0</c>), which is what makes the conditional compilation below honest: a portable
/// <c>net10.0</c> build on a Mac defines neither <c>WINDOWS</c> nor <c>MACOS</c>, so the TFM has to
/// be right rather than the symbols.
/// </remarks>
internal static class Program
{
#if WINDOWS || MACOS
    /// <summary>The sample UI is designed against this logical (96 DPI) client size.</summary>
    private static readonly SKSize DesignClientSize = new(1280f, 820f);

    /// <summary>Below this the sample layout has nothing left to squeeze.</summary>
    private static readonly SKSize DesignMinimumClientSize = new(820f, 716f);
#else
    /// <summary>
    /// The same 1280 x 760 drawing area, expressed as a client size: GTK has no global menu bar, so
    /// the window packs its own inside the client area and it eats the difference.
    /// </summary>
    private static readonly SKSize DesignClientSize = new(1280f, 760f);

    /// <summary>Below this the sample layout has nothing left to squeeze.</summary>
    private static readonly SKSize DesignMinimumClientSize = new(820f, 660f);
#endif

    /// <summary>
    /// Entry point. The program deliberately avoids Windows Forms and System.Drawing: the window is
    /// a native window and everything inside it is drawn with SkiaSharp, so the whole application
    /// stays trimmable and can be published with NativeAOT.
    /// </summary>
    /// <remarks>
    /// The attribute is not decoration: the runtime reads it before <c>Main</c> runs and
    /// initializes the thread as a single-threaded COM apartment, which is the only thing that can
    /// do so. Windows needs it for the shell's file dialogs, whose <c>IFileDialog::Show</c> never
    /// returns on a multi-threaded apartment. It is ignored on macOS and Linux.
    /// </remarks>
    [STAThread]
    private static int Main(string[] args)
    {
        // Must happen before anything touches SkiaSharp: an AOT publish carries the native Skia
        // library inside the executable instead of next to it. On macOS the library stays in the
        // bundle, so the loader finds it where it expects it and does nothing. The resource is
        // embedded in this assembly by Kolvir's build assets, which is why it is named here.
        SkiaNativeLoader.EnsureLoaded(typeof(Program).Assembly);

        // Deliberately no console binding here. On Windows this is a WinExe with no standard output of
        // its own, but the ordinary windowed run has nothing to print, so binding at start-up attached
        // to the launching console - or allocated one - for every launch. Output goes through
        // DiagnosticOutput, which borrows a console the first time a command actually writes; that
        // keeps a plain launch quiet and still makes every command's output readable without a list of
        // commands to maintain.

        // Headless render of the sample UI, handy for visual checks and CI. It paints through the
        // headless backend rather than the window one, so it needs no window, no message loop and no
        // display, and it works over ssh:
        //   KolvirDemoApp --render output.png [width height] [--dark|--light]
        //   KolvirDemoApp --render output.png 1200 800 --page zoom [--zoom 2.0 | --zoom-popup dropdown]
        //
        // --page picks a page by its id ("zoom", "menus", "audio") or by its position in the
        // navigation list, --zoom drives the Zoom page's slider and --zoom-popup opens one of that
        // page's popup surfaces (dropdown, menu or tooltip), so a screenshot of something that
        // normally needs a click can be reproduced from any machine. The id is what a script should
        // use: it survives a page being inserted above the one it names.
        //
        // This has to come before anything touches a toolkit. GDK's initialisation prints
        // "Failed to open display" and terminates the process with exit code 1 when there is no
        // display, and it does so from Gtk.Module.Initialize() - too early for InitCheck to report
        // it - so a render path that loads GTK cannot run on a headless machine. Nothing in the
        // renderer needs GTK: DemoUi.RenderToPng is pure Kolvir plus SkiaSharp.
        if (args.Length > 0 && args[0] == "--render")
        {
            return RenderSample(args);
        }

        // A scriptable run of the sample on the headless backend: the whole window tree, a real
        // Application and a real socket, with no display anywhere. It is what lets a machine with no
        // desktop - which is every one of the CI runners - drive the automation feature's window
        // commands against the sample itself rather than against a stand-in for it:
        //   KolvirDemoApp --automation-headless 4711 [--owned]
        // Like --render this is checked before anything touches a toolkit, because GTK4 ends the
        // process when it finds no display and it does so too early to be caught.
        if (Array.IndexOf(args, "--automation-headless") >= 0)
        {
            return AutomationHeadless(args);
        }

        // The same chrome painted into both working surfaces through a real (headless) window, which is
        // what answers "does opting into HDR change a colour an application can paint today" without a
        // display:
        //   KolvirDemoApp --colour-report
        // Exit code 1 when a channel moves by more than quantisation, so a script can gate on it.
        if (args.Length > 0 && args[0] == "--colour-report")
        {
            return ColourReport(args);
        }

        // What each display answers about presenting, and which rung the ladder lands on there. It
        // builds a hidden chain per monitor and asks it, so it needs a desktop but no debugger:
        //   KolvirDemoApp --present-ladder
        // The colour space the spike never asked about - scRGB is 1, not 10 - is one of the answers,
        // which is what makes this the command that settles whether the panel in front of the reader
        // presents it.
        //
        // The command attaches to the console that started it, because this executable has none of its
        // own, and saves the same report to %LOCALAPPDATA%\Kolvir\present-ladder.txt - the path it
        // prints last is the thing to send back.
#if WINDOWS
        if (Array.IndexOf(args, "--present-ladder") >= 0)
        {
            Win32PresentReport.Show();
            return 0;
        }

        // What it costs to put a colour into a half-float surface instead of a constant paint colour,
        // and what the linear container costs against an 8-bit one, measured on whichever device this machine
        // has. Run it on the hardware in question and send the file back:
        //   KolvirDemoApp --colour-bench [width] [height] [frames]
        // Nothing is asserted and nothing is shown on screen; the file is the deliverable.
        if (Array.IndexOf(args, "--colour-bench") >= 0)
        {
            int at = Array.IndexOf(args, "--colour-bench");
            Win32ColourBench.Show(
                Option(args, at + 1, 3840),
                Option(args, at + 2, 2160),
                Option(args, at + 3, 300));
            return 0;
        }

        // The resize trace is opt-in, and the switch is named the way the other diagnostics are named.
        // It was always-on for one round, on the argument that a report needing a flag is missing
        // exactly when someone needs it. That argument was wrong about what it bought: recording every
        // rebuild, printing a line at start-up and writing a file on every close is a diagnostic
        // running in an ordinary windowed session, and the cost is paid by every launch rather than by
        // the run that was asked to report. The report is still easy to get - pass the switch - and a
        // run that does not ask for it records nothing, prints nothing and writes no file, so a
        // missing report now means "the switch was not passed" rather than a half-empty file that
        // looks like a crash. It is here and nowhere else because the trace lives in
        // Kolvir.Backend.Win32.HdrDiagnostics, which this is the one application to reference; the
        // observation slot stays null otherwise, so a window with no report is the normal state.
        bool resizeReport = Array.IndexOf(args, "--resize-report") >= 0;
        if (resizeReport)
        {
            // The trace prints its own start and closing report, so the console has to exist before
            // the first of those lines is written.
            DiagnosticOutput.Bind();
            Win32ResizeReport.Begin();
        }

        // Which present path the window starts on, so the chart can be seen in HDR without pressing the
        // button that is being fixed:
        //   KolvirDemoApp --hdr auto      the best rung the display allows
        //   KolvirDemoApp --hdr sdr       the SDR path, which is the default
        // KOLVIR_HDR=auto does the same for a launcher that cannot pass arguments.
        HdrPreference startup = Win32HdrStartup.Parse(args);
        Win32HdrStartup.Apply(startup);
#endif

        // The undo history, the font loaders and the inherited appearance model used to have their
        // own headless harnesses here. They are Kolvir.Tests now: the same scenarios as real tests,
        // so they run in CI on all three platforms instead of only where someone remembered to pass
        // a flag.

#if !WINDOWS && !MACOS
        // Registers the native library resolver for the GTK/GDK/GLib bindings and opens the display,
        // so without one it ends the process with exit code 1. The backend does this too, but the
        // desktop font has to be read from GTK before the options are built.
        Gtk.Module.Initialize();
#endif

        var options = new ApplicationOptions
        {
            ApplicationName = "Kolvir",
            FontFamily = PreferredFontFamily(),
            ForcedDarkMode = ForcedDarkMode(args),
            MenuPresentation = MenuPresentationArgument(args),

            // Assign the switch explicitly so the demo is the showcase on every platform. Windows
            // and Linux already default it on, but macOS defaults it off (Metal is slower on light
            // content), so this is what turns the accelerated path on there.
            // --no-hardware-acceleration is the off switch everywhere.
            GfxHardwareAcceleration = Array.IndexOf(args, "--no-hardware-acceleration") < 0,

            // --acceleration names the value the graphics-acceleration page would save, so the startup
            // path can be tried on a machine without editing the sample. It is the same string the page
            // copies; --apply-acceleration is the live one.
            GfxAcceleration = ArgumentValue(args, "--acceleration"),

            // The application-wide icon: the Dock tile on macOS, the taskbar and Alt-Tab on Windows,
            // and the default icon name for every GTK window. Windows also shows it in the title bar
            // because Window inherits this when it is created.
            Icon = DemoIcon.Create(),

            // Launching the sample twice re-uses the window that is already open instead of opening
            // a second one, which is what makes "open a file with this application" work on all
            // three platforms.
            SingleInstance = true,

            // The sample opts into one feature per page that uses it: drag and drop for its drops,
            // animations for the easing pages, SVG for the icon pages, the animated GIF and WebP
            // providers for their picture pages, app badging for the badge page, audio for its audio
            // page, web fonts for the fonts-from-a-file page, and asset loading for its queue page.
            // Each Add call is the whole opt-in; leaving one out keeps that feature's code out of
            // an application that does not want it.
            //
            // The virtual DOM needs no line here: it runs no code of its own - no timer, no hook, no
            // process-wide state - so the opt-in is the Mount call on its page, and an application
            // that references the package without mounting anything keeps none of it.
            ConfigureServices = services => services
                .AddDragDrop()

                // The sample animates the one way the package does by default: a wheel turn on a
                // panel or a list glides for 200 ms, which is what the hardware pass watches.
                .AddAnimations()
                .AddSvgImages()
                .AddAnimatedGifImages()
                .AddAnimatedWebpImages()
                .AddAppBadges()
                .AddAudio()
                // The three format packages, because the Audio page both streams a committed MPEG file
                // and opens whatever the file picker returns. The audio feature names no decoder of
                // its own, so a format that is not registered here is a format the page cannot play -
                // and the picker's filter offers all four of these on purpose.
                .AddMp3Audio()
                .AddFlacAudio()
                .AddOggAudio()
                .AddWoffFonts()
                .AddAssetLoading()
                .AddAssetTransport(new DemoAssetTransport())
                .AddImageAssetDecoding(),
#if WINDOWS
            // A WinExe has no console of its own; borrow the parent's so diagnostics are visible.
            AttachConsole = true,
#endif
        };

        using var application = new Application(CreateBackend(args), options);

        // --automation makes the sample scriptable over TCP:
        //   KolvirDemoApp --automation 4711
        //   KolvirDemoApp --automation 4711 --automation-token secret --automation-mode native
        //   KolvirDemoApp --automation 4711 --automation-bind 0.0.0.0 --automation-allow-remote
        // The socket is the protocol dev-docs/AUTOMATION.md specifies. It is attached here, before
        // the window exists and before Run, so a script can connect during startup; the server takes
        // its display snapshot at the startup hook and counts frames from the first one painted. An
        // argument this refuses - a bad port, an address that is not loopback without the explicit
        // flag - is reported as a line and exit code 2 rather than a stack trace.
        try
        {
            if (AutomationOptionsFrom(args) is { } automation)
            {
                application.UseAutomation(automation, ControlAccessors.All);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            DiagnosticOutput.WriteLine($"automation: {ex.Message}");
            return 2;
        }

        // --embedded-font makes the face the sample carries its own application-wide font. It is
        // called here, in application code, rather than exposed as an application option: an option
        // is read by the library at start-up, and that would keep the font loaders in every
        // published application whether or not it loads a font.
        if (Array.IndexOf(args, "--embedded-font") >= 0)
        {
            Theme.FontFamily = DemoFont.Register();
        }

        var demo = new DemoUi();
#if WINDOWS
        // The HDR page reports the present path the application asked for, and it must say so before a
        // window exists as well as after: a headless render has no window at all.
        demo.HdrPreference = startup;
#endif
        var window = new Window(WindowTitle, demo.Root)
        {
            ClientSize = DesignClientSize,
            MinimumClientSize = DesignMinimumClientSize,
        };

        // Attached on every platform, and drawn by the library on every platform. macOS keeps the
        // system bar in step with it as well; the shortcuts it carries work on all three, because
        // the window checks the bar before the focused control sees a key.
        window.MenuBar = CreateMenuBar(window, demo);


        application.MainWindow = window;

        // The window comes forward on its own; the status line says why it did.
        application.AddSecondInstanceHandler((_, e) => demo.SetStatus(
            e.Arguments.Count == 0
                ? "A second launch was handed to this window."
                : $"A second launch was handed to this window: {string.Join(' ', e.Arguments)}"));

        // Activation is the other half of the multi-window story: the status line reports it, which
        // is also the easiest way to see that an owned window taking the focus deactivates this one.
        window.AddActivatedHandler(_ => demo.SetStatus("Window activated - it has the keyboard focus."));
        window.AddDeactivatedHandler(_ => demo.SetStatus("Window deactivated - another window has the focus."));

        // Windows has no menu bar to hang these off yet, so the same two window features are also
        // reachable as flags: --topmost starts above everything, --owned opens a window owned by
        // this one.
        window.TopMost = Array.IndexOf(args, "--topmost") >= 0;

        // The chromeless page's two switches, for the same reason: a screenshot of a borderless
        // window needs no pointer to take, and a window with no caption has nowhere to hang a menu.
        if (Array.IndexOf(args, "--chromeless") >= 0)
        {
            if (window.ChromeCapabilities.Borderless)
            {
                window.Chrome = WindowChrome.Borderless;
            }
            else
            {
                demo.SetStatus("This backend cannot make a window borderless.");
            }
        }

        if (ArgumentValue(args, "--caption-buttons") is { } captionButtons)
        {
            window.CaptionButtons = string.Equals(captionButtons, "platform", StringComparison.OrdinalIgnoreCase)
                ? CaptionButtons.Platform
                : CaptionButtons.None;
        }

        // The chromeless page drives the window the sample is shown in, so it needs one - and a page is
        // built before there is a window to ask. Attached after the flags above so the readout starts
        // out describing the window it is actually in rather than the one it would have been.
        demo.AttachWindow(window);

        // --page names a page by id or by position; both are resolved before the window is shown, so
        // the first frame is already the page that was asked for.
        int page = PageArgument(args);
        demo.SelectPage(page);

        if (PageArgumentWarning(args, page) is { } pageWarning)
        {
            demo.SetStatus(pageWarning);
        }

        if (Array.IndexOf(args, "--benchmark") >= 0)
        {
            // The same entry point as the Measure button, so a script can capture the BENCH line
            // without a pointer. It no-ops unless the measured-rendering page is the one showing.
            // --partial-damage selects the row the on-page toggle would, so all four rows can be
            // captured headlessly.
            var partialDamage = Array.IndexOf(args, "--partial-damage") >= 0;
            window.AddShownHandler(_ => demo.StartBenchmark(partialDamage));
        }

        // --apply-acceleration switches the running window to a value the graphics-acceleration page
        // would copy, which is how the live switch is driven without a pointer. Values separated by
        // commas are applied in turn, which is what a switch that replaces the window needs in order to
        // be checked more than once. Registered before the platform handlers below, so the gfx: line
        // they print describes the tier that came up rather than the one the window opened with.
        if (ArgumentValue(args, "--apply-acceleration") is { } acceleration)
        {
            window.AddShownHandler(_ =>
            {
                foreach (var value in acceleration.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    DiagnosticOutput.WriteLine(demo.ApplyAcceleration(value));
                }
            });
        }

        // Opens the menus page's context menu as if the box had been right-clicked, which is what a
        // screenshot or a script needs in order to see a menu without hunting for the box. A popup
        // needs a host, and a page has none until the window is up, so this waits for that moment -
        // which means the page has to be selected before the window is shown.
        if (Array.IndexOf(args, "--menu") >= 0)
        {
            window.AddShownHandler(_ => demo.OpenMenuDemo(window));
        }

        // The same idea for the spans page: right-click a squiggle as if the pointer had gone there,
        // so a screenshot shows the menu - and the readout - naming the span that was hit.
        if (Array.IndexOf(args, "--span-menu") >= 0)
        {
            window.AddShownHandler(_ => demo.OpenSpanDemo(window));
        }

        // And for the undo page: put the caret in its field, so a script can drive the history
        // without hunting for the box with the pointer.
        if (Array.IndexOf(args, "--undo-focus") >= 0)
        {
            window.AddShownHandler(_ => demo.FocusUndoDemo());
        }

        // The measured-rendering page reports the live scale alongside the client size; the window
        // is the only place that knows it.
        demo.SetScaleProvider(() => window.ScaleFactor);

#if WINDOWS
        // One line that says which presentation path the window took. The backend creates its
        // surface when the window is really shown - Show() before Run() only queues it - so this
        // hangs off Shown rather than following the call. On a machine with no OpenGL ICD it also
        // says why the fallback happened, which is the only way to tell "acceleration worked" from
        // "acceleration quietly did not" when watching a real desktop.
        window.AddShownHandler(_ =>
        {
            if (window.Backend is Win32WindowBackend win32)
            {
                demo.SetGraphicsInfo(win32.GraphicsPath, win32.GraphicsRenderer);

                // The tier's path already names its adapter ("d3d12: Microsoft Basic Render Driver"), so a
                // renderer that adds nothing new is not printed twice. The footer makes the same
                // comparison; this line is what a trace shows, and it read as a stutter. It is printed
                // only where a terminal already exists - a plain launch has nothing to attach for.
                DiagnosticOutput.WriteLineIfBound(
                    win32.GraphicsRenderer is { } renderer && !win32.GraphicsPath.Contains(renderer, StringComparison.Ordinal)
                        ? $"gfx: {win32.GraphicsPath}; renderer: {renderer}"
                        : $"gfx: {win32.GraphicsPath}");
            }
        });
#elif MACOS
        // The AppKit backend makes the same decision the Win32 one does: Metal when the option is
        // on and every step of the stack came up, otherwise the CPU CGImage path with the reason.
        // The footer and the measured-rendering page then describe macOS exactly as they do Windows.
        window.AddShownHandler(_ =>
        {
            if (window.Backend is AppKitWindowBackend appKit)
            {
                demo.SetGraphicsInfo(appKit.GraphicsPath, appKit.GraphicsRenderer);
                DiagnosticOutput.WriteLineIfBound(
                    appKit.GraphicsRenderer is { } renderer
                        ? $"gfx: {appKit.GraphicsPath}; renderer: {renderer}"
                        : $"gfx: {appKit.GraphicsPath}");
            }
        });
#else
        // The GTK4 backend makes the same decision the other two do: GL when the option is on and
        // every step of the seam came up, otherwise the CPU texture with the reason. Unlike Win32
        // and AppKit it cannot make that decision while showing the window - a GL context only
        // exists once the area has been allocated and drawn - so the line is printed when the
        // decision is made, which is the first render pass.
        window.AddShownHandler(_ =>
        {
            if (window.Backend is Gtk4WindowBackend gtk4)
            {
                void Report()
                {
                    demo.SetGraphicsInfo(gtk4.GraphicsPath, gtk4.GraphicsRenderer);
                    DiagnosticOutput.WriteLineIfBound(
                        gtk4.GraphicsRenderer is { } renderer
                            ? $"gfx: {gtk4.GraphicsPath}; renderer: {renderer}"
                            : $"gfx: {gtk4.GraphicsPath}");
                }

                gtk4.AddGraphicsPathChangedHandler(_ => Report());
            }
        });
#endif

        window.Show();

        if (Array.IndexOf(args, "--focus") >= 0)
        {
            demo.FocusFirstTextBox();
        }

        if (Array.IndexOf(args, "--owned") >= 0)
        {
            demo.ShowOwnedWindow();
        }

        int exit = application.Run();

        // Only a run that asked for the trace writes one. A run that did not has nothing recorded and
        // nothing to say, so it leaves no file behind rather than an empty one that reads as a failure.
#if WINDOWS
        if (resizeReport)
        {
            Win32ResizeReport.Flush();
        }
#endif

        return exit;
    }

    /// <summary>
    /// The window's own menu bar, on the platforms that show one. Each item carries a shortcut so
    /// the same commands are reachable from the keyboard on all three platforms, including the one
    /// that does not draw the bar yet.
    /// </summary>
    /// <remarks>
    /// Both menus put their commands inside a submenu, and <c>View &gt; Theme &gt; Appearance</c> goes
    /// one level deeper still, so the sample covers the case that only the system bar can prove:
    /// macOS hands the whole chain to AppKit, which draws and drives the nested menus itself. The
    /// shortcuts sit inside those submenus on purpose - a shortcut nested two levels down still has
    /// to reach the command on every platform.
    /// </remarks>
    private static MenuBar CreateMenuBar(Window window, DemoUi demo)
    {
        var appearance = new MenuItem("&Appearance");
        appearance.SubItems.Add(new MenuItem("&Dark Mode", () => demo.SetAppearance(Palette.Dark))
        {
            Shortcut = new Shortcut(Key.D),
        });
        appearance.SubItems.Add(new MenuItem("&Light Mode", () => demo.SetAppearance(Palette.Light))
        {
            Shortcut = new Shortcut(Key.L),
        });

        var theme = new MenuItem("&Theme");
        theme.SubItems.Add(appearance);
        theme.SubItems.Add(MenuItem.Separator);
        theme.SubItems.Add(new MenuItem("&Reset colours", () => demo.SetAppearance(Palette.Light)));

        var state = new MenuItem("&State");
        foreach (var (text, value) in new[]
        {
            ("&Normal", WindowState.Normal),
            ("&Maximized", WindowState.Maximized),
            ("&Minimized", WindowState.Minimized),
        })
        {
            state.SubItems.Add(new MenuItem(text, () => window.State = value));
        }

        return new(
            new Menu("&View", theme),
            new Menu(
                "&Window",
                new MenuItem("&Topmost", () =>
                {
                    window.TopMost = !window.TopMost;
                    demo.SetStatus(window.TopMost
                        ? "The window is now above every other window."
                        : "The window is back in the normal stacking order.");
                })
                {
                    Shortcut = new Shortcut(Key.T),
                },
                new MenuItem("&Owned Window", demo.ShowOwnedWindow)
                {
                    Shortcut = new Shortcut(Key.N),
                },
                MenuItem.Separator,
                state));
    }

    /// <summary>
    /// The title bar text. It names the backend on purpose: three builds of the same program are
    /// the point, and a screenshot should say which one it came from.
    /// </summary>
    private static string WindowTitle =>
#if WINDOWS
        "Kolvir - Win32";
#elif MACOS
        "Kolvir - AppKit";
#else
        "Kolvir - GTK4";
#endif

    /// <summary>Creates the backend for the platform this build is for.</summary>
    private static IApplicationBackend CreateBackend(string[] args) =>
#if WINDOWS
        new Win32ApplicationBackend
        {
            ForceClassicMenus = Array.IndexOf(args, "--classic-menus") >= 0,
        };
#elif MACOS
        new AppKitApplicationBackend();
#else
        new Gtk4ApplicationBackend();
#endif

    /// <summary>
    /// The desktop's own UI font, so the controls match the rest of the system, or null to keep
    /// SkiaSharp's default.
    /// </summary>
    private static string? PreferredFontFamily() =>
#if MACOS
        AppKitSystemTheme.PreferredFontFamily();
#elif WINDOWS
        // Nothing to pass, and no service to ask: the library names the platform's default family for
        // a font created without one, so the theme fonts are that family at their sizes and weights
        // rather than names that resolve to whatever the platform picks. Reading the shell's chosen UI
        // font would need a seam that does not exist - ISystemTheme carries only the colour mode - so
        // inventing one for the sample is recorded as an open question in FONTS.md rather than done
        // here.
        null;
#else
        // Reading this goes through Gtk.Settings, so the display has to be open already.
        Gtk4SystemTheme.PreferredFontFamily();
#endif

    /// <summary>
    /// Renders the sample's chrome into both working surfaces through a real window and prints the
    /// channels side by side, which is the measurement the colour report is answered with.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <returns>Zero when every chrome colour survived, one when one of them moved.</returns>
    /// <remarks>
    /// <para>
    /// This exists because of the gap between "the conversion functions are exact" - which the palette
    /// test proves - and "the chrome the reader sees is unchanged", which is what was reported. Between
    /// them sit the page's own controls, the theme and the host's clear colour, and all three are in this
    /// frame. What is still missing is the swap chain and the compositor, which a headless window has
    /// none of; that is what <c>KOLVIR_FORCE_SURFACE=extended</c> with and without <c>KOLVIR_FORCE_RUNG=3</c>
    /// measures on the reader's own panel.
    /// </para>
    /// <para>
    /// Run it with no arguments for the defaults:
    /// <c>KolvirDemoApp --colour-report</c>. Exit code is the verdict, so a script can gate on it.
    /// </para>
    /// </remarks>
    private static int ColourReport(string[] args)
    {
        int width = DesignClientSize.Width is var w && args.Length > 1 && int.TryParse(args[1], out var parsedWidth) ? parsedWidth : (int)w;
        int height = DesignClientSize.Height is var h && args.Length > 2 && int.TryParse(args[2], out var parsedHeight) ? parsedHeight : (int)h;

        int page = -1;
        var pageNames = PageNames();
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (args[index] == "--page" && pageNames.TryGetValue(args[index + 1], out int found))
            {
                page = found;
            }
        }

        ApplyAppearanceOverride(args);

        var sdr = DemoUi.CapturePixels(width, height, page, WorkingColorSpace.Sdr, HdrPreference.SdrOnly);
        var linear = DemoUi.CapturePixels(width, height, page, WorkingColorSpace.Extended, HdrPreference.Auto);

        // Built as text and printed once, rather than written line by line as it is computed. The report is
        // a file now as well as console output, and one string is what makes the two identical: a reader
        // comparing a screenshot against the file cannot find them disagreeing.
        var report = new StringBuilder();

        report.AppendLine("Kolvir colour report - the same chrome painted into both working surfaces");
        report.AppendLine($"  {width}x{height}, page {(page < 0 ? 0 : page)}; SDR means the 8-bit sRGB surface, extended means the half-float surface with the same encoding");
        report.AppendLine();

        int worst = 0;
        bool tinted = false;

        // The dominant colour of the frame first, which is what a reader measures off a screenshot: it
        // survives not knowing where a particular panel is, and it is the figure the tint was reported as.
        report.AppendLine("  region         sRGB surface     extended surface  delta");
        Report(report, "whole frame", Dominant(sdr, width, height), Dominant(linear, width, height), ref worst, ref tinted);

        (string Name, float X, float Y)[] samples =
        [
            ("menu bar", 0.47f, 0.018f),
            ("header", 0.47f, 0.12f),
            ("page list", 0.16f, 0.85f),
            ("card", 0.86f, 0.57f),
            ("footer", 0.75f, 0.97f),
            ("panel", 0.47f, 0.60f),
        ];

        foreach (var (name, x, y) in samples)
        {
            int px = Math.Clamp((int)(x * width), 0, width - 1);
            int py = Math.Clamp((int)(y * height), 0, height - 1);

            Report(report, name, Sample(sdr, width, px, py), Sample(linear, width, px, py), ref worst, ref tinted);
        }

        report.AppendLine();
        report.AppendLine(
            worst == 0
                ? "  The two working surfaces agree exactly on this machine's chrome."
                : tinted
                    ? $"  Worst channel difference {worst} code(s): the working surface moves this colour, which is this layer's to fix."
                    : $"  Worst channel difference {worst} code(s), which is quantisation between an 8-bit and a half-float surface.");

        string text = report.ToString();
        DiagnosticOutput.Write(text);

        // The file is the part that travels, for the same reason the present-ladder report saves one: the
        // question is asked on a machine this one cannot see. It is written even when the console is
        // unreadable, which is what makes a reader's run recoverable when the attach did not happen.
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kolvir",
            "colour-report.txt");

        try
        {
            string? folder = Path.GetDirectoryName(path);

            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllText(
                path,
                text + $"Written {DateTimeOffset.Now:u} on {Environment.MachineName}." + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            DiagnosticOutput.WriteLine();
            DiagnosticOutput.WriteLine($"Saved to {path} - send this file back.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DiagnosticOutput.WriteLine();
            DiagnosticOutput.WriteLine($"The report could not be saved to {path}: {error.Message}");
        }

        return tinted ? 1 : 0;
    }

    /// <summary>One row of the colour report.</summary>
    private static void Report(StringBuilder report, string name, (int R, int G, int B) sdr, (int R, int G, int B) linear, ref int worst, ref bool tinted)
    {
        int dr = linear.R - sdr.R;
        int dg = linear.G - sdr.G;
        int db = linear.B - sdr.B;
        int spread = Math.Max(dr, Math.Max(dg, db)) - Math.Min(dr, Math.Min(dg, db));

        worst = Math.Max(worst, Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db))));
        tinted |= Math.Abs(dr) > 1 || Math.Abs(dg) > 1 || Math.Abs(db) > 1;

        report.AppendLine(
            $"  {name,-13}  {sdr.R,3},{sdr.G,3},{sdr.B,3}      {linear.R,3},{linear.G,3},{linear.B,3}      {dr,3},{dg,3},{db,3}   (spread {spread})");
    }

    /// <summary>The pixel at one point of a BGRA frame.</summary>
    private static (int R, int G, int B) Sample(byte[] pixels, int width, int x, int y)
    {
        int offset = ((y * width) + x) * 4;
        return (pixels[offset + 2], pixels[offset + 1], pixels[offset]);
    }

    /// <summary>The frame's most common colour, which is what a reader measures off a screenshot.</summary>
    private static (int R, int G, int B) Dominant(byte[] pixels, int width, int height)
    {
        var counts = new Dictionary<int, int>();
        int best = 0;
        int bestKey = 0;

        for (int y = 0; y < height; y += 2)
        {
            for (int x = 0; x < width; x += 2)
            {
                int offset = ((y * width) + x) * 4;
                int key = (pixels[offset + 2] << 16) | (pixels[offset + 1] << 8) | pixels[offset];
                int count = counts.TryGetValue(key, out int existing) ? existing + 1 : 1;
                counts[key] = count;

                if (count > best)
                {
                    best = count;
                    bestKey = key;
                }
            }
        }

        return ((bestKey >> 16) & 0xFF, (bestKey >> 8) & 0xFF, bestKey & 0xFF);
    }

    /// <summary>The page names and their indexes, for the switches that take one.</summary>
    private static Dictionary<string, int> PageNames()
    {
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ids = DemoUi.PageIds;

        for (int index = 0; index < ids.Count; index++)
        {
            names[ids[index]] = index;
        }

        return names;
    }

    private static int RenderSample(string[] args)
    {
        var path = args.Length > 1 ? args[1] : "kolvir.png";
        var width = args.Length > 2 && int.TryParse(args[2], out var w) ? w : (int)DesignClientSize.Width;
        var height = args.Length > 3 && int.TryParse(args[3], out var h) ? h : (int)DesignClientSize.Height;

        // Deliberately not PreferredFontFamily() on GTK: that goes through Gtk.Settings, which needs a
        // display. With no backend installed SystemTheme falls back to light, and --dark and
        // --light still force a palette, so the output stays deterministic - which is what a CI
        // screenshot wants anyway.
#if MACOS
        Theme.FontFamily = AppKitSystemTheme.PreferredFontFamily();
#endif

        // The same application-wide switch as the window path's --embedded-font: the theme is rebuilt
        // before the sample builds its controls, so every page renders in the bundled face.
        if (Array.IndexOf(args, "--embedded-font") >= 0)
        {
            Theme.FontFamily = DemoFont.Register();
        }

        ApplyAppearanceOverride(args);

        int page = PageArgument(args);
        if (PageArgumentWarning(args, page) is { } pageWarning)
        {
            DiagnosticOutput.WriteLine(pageWarning);
        }

        DemoUi.RenderToPng(
            path,
            width,
            height,
            page,
            CreateMenuBar,
            AfterShownArgument(args),
            StartupPreference(args));
        DiagnosticOutput.WriteLine($"Rendered {width}x{height} sample UI to {path}");
        // Printing what the render actually used makes it possible to tell a real visual difference
        // from a changed font or appearance when comparing renders from two builds.
        DiagnosticOutput.WriteLine(
            $"Font: {Theme.FontFamily ?? Theme.DefaultFont.FamilyName}; " +
            $"appearance: {(Theme.IsDarkMode ? "dark" : "light")}");

        // The render path never touches a window or a GL context; saying so makes that a claim a
        // script can check rather than one the reader has to infer.
        DiagnosticOutput.WriteLine("gfx: cpu (headless render)");
        return 0;
    }

    /// <summary>
    /// The present path the process was started with, which the HDR page reports even with no window.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <remarks>
    /// Non-Windows builds have no present ladder yet, so the answer there is the default rather than a
    /// guess: a page that invented one would be reporting a preference nobody set.
    /// </remarks>
    private static HdrPreference StartupPreference(string[] args) =>
#if WINDOWS
        Win32HdrStartup.Parse(args);
#else
        HdrPreference.SdrOnly;
#endif

    /// <summary>
    /// The value of <c>--menus kolvir|native</c>, which overrides who draws the menus. The library
    /// draws them by default on every platform, so <c>native</c> is the interesting one: it hands
    /// the menus back to the desktop. A menu bar is the exception on macOS, where the system's bar
    /// is the only one the platform shows and this switch changes nothing about it.
    /// </summary>
    private static MenuPresentation MenuPresentationArgument(string[] args)
    {
        int index = Array.IndexOf(args, "--menus");
        if (index < 0 || index + 1 >= args.Length)
        {
            return MenuPresentation.Auto;
        }

        return args[index + 1].ToLowerInvariant() switch
        {
            "kolvir" => MenuPresentation.Kolvir,
            "native" => MenuPresentation.Native,
            _ => MenuPresentation.Auto,
        };
    }

    /// <summary>
    /// What a headless render should do after the window is up and before the frame is written:
    /// open the menus page's context menu, right-click a span on the spans page, drive the Zoom
    /// page's slider, or nothing. They exist so a screenshot can show something that normally needs
    /// a click.
    /// </summary>
    private static Action<Window, DemoUi>? AfterShownArgument(string[] args)
    {
        bool menu = Array.IndexOf(args, "--menu") >= 0;
        bool spanMenu = Array.IndexOf(args, "--span-menu") >= 0;

        // The zoom page's slider is what a user would drag, so a screenshot of 2.0 against 1.0 is
        // otherwise not reproducible from a headless render. --zoom-popup opens one of the popup
        // surfaces anchored inside that panel, which is the only way to see the scaled wrapper.
        float? zoom = null;
        int zoomIndex = Array.IndexOf(args, "--zoom");
        if (zoomIndex >= 0 &&
            zoomIndex + 1 < args.Length &&
            float.TryParse(
                args[zoomIndex + 1],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedZoom))
        {
            zoom = parsedZoom;
        }

        string? zoomPopup = null;
        int popupIndex = Array.IndexOf(args, "--zoom-popup");
        if (popupIndex >= 0 && popupIndex + 1 < args.Length)
        {
            zoomPopup = args[popupIndex + 1];
        }

        if (zoom is not null || zoomPopup is not null)
        {
            return (window, demo) =>
            {
                if (zoomPopup is not null)
                {
                    demo.ShowZoomPopup(window, zoomPopup, zoom ?? 2f);
                }
                else
                {
                    demo.SetPanelZoom(zoom!.Value);
                }
            };
        }

        if (menu)
        {
            return (window, demo) => demo.OpenMenuDemo(window);
        }

        // The inherited-appearance page changes a live tree, so a screenshot of it after the change
        // is a second picture of the same page: --page 33 --appearance-change shows the panel's font
        // and the theme's face both swapped with every control already built.
        if (Array.IndexOf(args, "--appearance-change") >= 0)
        {
            return (_, demo) =>
            {
                demo.SetAppearanceDemo(size: 21f);
                demo.SetAppearanceDemoFace(bundled: true);
            };
        }

        return spanMenu ? (window, demo) => demo.OpenSpanDemo(window) : null;
    }

    /// <summary>
    /// Runs the sample on the headless backend with the automation socket attached, which is the one
    /// way to drive the sample's own windows from a machine that has no desktop.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window tree is the windowed run's: the same <see cref="DemoUi"/>, the same menu bar built
    /// by the same method, the same design size and the same minimum. What changes is the backend -
    /// <see cref="PumpingHeadlessBackend"/> rather than the platform's - and the services registered,
    /// which are the ones <see cref="DemoUi.RenderToPng"/> registers for the same reason: a headless
    /// session should not acquire a device (audio, drop targets) that a build machine may not have.
    /// A page that reports a missing feature says so on screen, which is the honest answer.
    /// </para>
    /// <para>
    /// <c>--owned</c> opens the sample's owned window as well, so a script meets the one relationship
    /// between windows that the window layer has to express: a window shown on top of another, which
    /// nests.
    /// </para>
    /// <para>
    /// The process exits when the last window closes - a <c>window.action close</c> is enough - or
    /// when <see cref="PumpingHeadlessBackend"/> gives up. A port that cannot be bound, or an address
    /// the feature will not bind without being told to, is reported as one line and exit code 2, the
    /// same as the windowed run.
    /// </para>
    /// </remarks>
    private static int AutomationHeadless(string[] args)
    {
        AutomationOptions? automation;

        try
        {
            automation = AutomationOptionsFrom(args);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            DiagnosticOutput.WriteLine($"automation: {ex.Message}");
            return 2;
        }

        if (automation is null)
        {
            DiagnosticOutput.WriteLine(
                "automation: --automation-headless carries the port, as in --automation-headless 4711.");
            return 2;
        }

        // --dark / --light still force a palette. The desktop's own appearance is deliberately not
        // read here: that needs a platform backend, and a headless run must be able to say it
        // touched none.
        if (ForcedDarkMode(args) is { } dark)
        {
            Theme.Palette = dark ? Palette.Dark : Palette.Light;
        }

        var backend = new PumpingHeadlessBackend();

        using var application = new Application(backend, new ApplicationOptions
        {
            ApplicationName = "Kolvir",
            MenuPresentation = MenuPresentationArgument(args),
            ConfigureServices = services => services
                .AddWoffFonts()
                .AddAssetLoading()
                .AddAssetTransport(new DemoAssetTransport())
                .AddImageAssetDecoding(),
        });

        try
        {
            application.UseAutomation(automation, ControlAccessors.All);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            DiagnosticOutput.WriteLine($"automation: {ex.Message}");
            return 2;
        }

        var demo = new DemoUi();
        int page = PageArgument(args);
        demo.SelectPage(page);

        if (PageArgumentWarning(args, page) is { } pageWarning)
        {
            demo.SetStatus(pageWarning);
        }

        var window = new Window(WindowTitle, demo.Root)
        {
            ClientSize = DesignClientSize,
            MinimumClientSize = DesignMinimumClientSize,
        };

        window.MenuBar = CreateMenuBar(window, demo);
        application.MainWindow = window;
        demo.AttachWindow(window);

        window.Show();

        if (Array.IndexOf(args, "--owned") >= 0)
        {
            demo.ShowOwnedWindow();
        }

        return application.Run();
    }

    /// <summary>
    /// The page <c>--page</c> names, or -1 when it names none: a page id such as <c>audio</c>, or a
    /// position in the navigation list such as <c>59</c>.
    /// </summary>
    private static int PageArgument(string[] args) => DemoUi.PageIndex(ArgumentValue(args, "--page"));

    /// <summary>
    /// The automation listener <c>--automation PORT</c> - or <c>--automation-headless PORT</c> - asks
    /// for, or null when neither switch is present.
    /// </summary>
    /// <remarks>
    /// <c>--automation-token</c>, <c>--automation-bind</c>, <c>--automation-allow-remote</c> and
    /// <c>--automation-mode</c> (<c>virtual</c> or <c>native</c>) are the rest of it; each is
    /// optional, and leaving one out leaves the feature's own default in place. The two port
    /// switches differ only in which backend the windowed and the headless run then use, so they
    /// share one parser and one set of options. A value that does not parse throws, and the caller
    /// turns that into one line and exit code 2.
    /// </remarks>
    private static AutomationOptions? AutomationOptionsFrom(string[] args)
    {
        int at = Array.IndexOf(args, "--automation");

        if (at < 0)
        {
            at = Array.IndexOf(args, "--automation-headless");
        }

        if (at < 0)
        {
            return null;
        }

        if (at + 1 >= args.Length || !int.TryParse(args[at + 1], out int port))
        {
            throw new ArgumentException(
                $"{args[at]} needs a TCP port, as in {args[at]} 4711.");
        }

        var automation = new AutomationOptions(port);

        // A scripted run is exactly the case the request trace exists for: when a client hangs, the
        // captured output says which request dispatch reached last, and a run that logged nothing at
        // all says the bytes never arrived. Every other launch of this sample prints nothing extra.
        automation.LogRequests = true;

        if (ArgumentValue(args, "--automation-token") is { } token)
        {
            automation.Token = token;
        }

        if (ArgumentValue(args, "--automation-bind") is { } bind)
        {
            automation.BindAddress = bind;
        }

        automation.AllowRemote = Array.IndexOf(args, "--automation-allow-remote") >= 0;

        if (ArgumentValue(args, "--automation-mode") is { } mode)
        {
            automation.DefaultMode = mode.ToLowerInvariant() switch
            {
                "virtual" => AutomationInputMode.Virtual,
                "native" => AutomationInputMode.Native,
                _ => throw new ArgumentException(
                    $"--automation-mode \"{mode}\" is neither virtual nor native."),
            };
        }

        return automation;
    }

    /// <summary>An integer that follows the switch at <paramref name="index"/>, or a default.</summary>
    private static int Option(string[] args, int index, int fallback) =>
        index < args.Length && int.TryParse(args[index], out int value) && value > 0 ? value : fallback;

    /// <summary>
    /// The line to report when <c>--page</c> named no page, or null when it named one or was not
    /// given. A typo in it is the one argument mistake that would otherwise be invisible: the sample
    /// would come up on its first page and look like it had been asked for exactly that.
    /// </summary>
    private static string? PageArgumentWarning(string[] args, int page) =>
        page < 0 && ArgumentValue(args, "--page") is { } selector
            ? $"--page \"{selector}\" is not a page id or a position in the list, so the first page is showing."
            : null;

    /// <summary>
    /// The value of a <c>--name value</c> switch, or null when it was not given. A flag that takes a
    /// value is read this way rather than by <see cref="Array.IndexOf(string[], string)"/> so a
    /// missing value is "not given" instead of reading whatever follows.
    /// </summary>
    private static string? ArgumentValue(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[index + 1]
            : null;
    }

    /// <summary>
    /// Honours <c>--dark</c> / <c>--light</c>, which force a palette instead of following the
    /// desktop. Handy for screenshots and for checking both appearances on one machine.
    /// </summary>
    private static bool? ForcedDarkMode(string[] args)
    {
        if (Array.IndexOf(args, "--dark") >= 0)
        {
            return true;
        }

        return Array.IndexOf(args, "--light") >= 0 ? false : null;
    }

    /// <summary>
    /// Applies <c>--dark</c> / <c>--light</c> if given, and otherwise the machine's own preference.
    /// </summary>
    private static void ApplyAppearanceOverride(string[] args)
    {
        if (ForcedDarkMode(args) is { } dark)
        {
            Theme.Palette = dark ? Palette.Dark : Palette.Light;
            return;
        }

#if WINDOWS
        // Only for --render: the normal path lets Application install the backend's
        // ISystemTheme and pick the palette up itself, but a headless render has no
        // application to do that.
        SystemTheme.Current = new Win32ApplicationBackend().SystemTheme;
        SystemTheme.Refresh();
#endif
    }
}
