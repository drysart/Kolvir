# Kolvir application model - working design

An application model for Kolvir, so that an **application** is one project that builds and runs on
Windows, macOS and Linux - instead of one project per platform.

The library today stops at `UiHost`: a platform-independent object that owns a control tree, a
client size, input routing, focus, selection and painting. Everything *around* it - creating an OS
window, running a message loop, installing the clipboard/theme/context-menu services, loading the
native Skia library, reacting to DPI and appearance changes - is written three times, once per
harness, in three different styles. This document designs the layer that absorbs all of it.

Status of this document: **design settled, migration complete.** Decisions are numbered **D1**-**D13**;
every one is settled and recorded in section 12. All six migration steps in section 11 have landed on
`feature/application-model`, each with its own notes section, followed by the Tier 1 item that had no
implementation after them (`UnhandledException`, section 4.1.1). Section 1 describes the state *before* the
migration and is kept as the record of what the model had to absorb.

---

## 1. Where we are today

`UiHost` is already the right seam. The three harnesses differ only in the plumbing around it:

| Responsibility | Win32 harness | GTK harness | AppKit harness |
|---|---|---|---|
| Native Skia load | `SkiaNativeLoader.EnsureLoaded()` + embedded native blob | package-provided | package-provided |
| Window creation | `HarnessWindow` (759 lines, P/Invoke) | `Gtk.ApplicationWindow` | `NSWindow` subclass |
| Message loop | `GetMessage`/`DispatchMessage` | `GLib.MainLoop` via `Gtk.Application.Run` | `NSApplication.Run` |
| Surface | `HarnessSurface` (private) | `GtkUiSurface` (369 lines) | `MacUiView` (691 lines) |
| Clipboard | `Win32Clipboard` | `GtkClipboard` | `NSPasteboard` wrapper |
| System appearance | registry read + `WM_SETTINGCHANGE` | `Gtk.Settings` | `NSApp.EffectiveAppearance` |
| Context menu | `TrackPopupMenu` | `Gtk.Popover` | `NSMenu` |
| Default font | `Segoe UI` | GTK system font | `NSFont.SystemFontOfSize(0)` |
| DPI | `SetProcessDpiAwarenessContext` + `WM_DPICHANGED` | scale factor from monitor | `BackingScaleFactor` |
| Idle/tick | `SetTimer` | `GLib.Timeout` | `NSTimer` |
| Menu bar | none | none | `MacMenuBar` (67 lines) |
| Headless render | `--render` in `Program.cs` | `--render` | `--render` |

The duplication is real but shallow: `WinFormsApp3/Program.cs` (81), `GtkHarness/Program.cs` (169),
`MacHarness/Program.cs` (184). Each is 80% identical in *intent* and 0% identical in *code*.

**The goal:** an application author writes `../src/core/Kolvir/...` code plus one `Program.cs`, and the platform
choice is a project-file concern, not a source concern.

---

## 2. North star

```csharp
// Program.cs - the whole thing. Identical on Windows, macOS and Linux.
using SkiaSharp;
using Kolvir;

var app = new Application(Backend.Create())
{
	MainWindow = new Window("Kolvir demo", new MainView())
	{
		MinimumClientSize = new SKSize(820, 660),
	},
};

return app.Run();
```

```csharp
// Backend.cs - the only file in the app that knows the platform exists.
#if WINDOWS
using Kolvir.Backend.Win32;
#elif MACOS
using Kolvir.Backend.AppKit;
#else
using Kolvir.Backend.Gtk4;
#endif
using Kolvir.Backend.Headless;

internal static class Backend
{
	public static IApplicationBackend Create(bool headless = false)
	{
		if (headless)
		{
			return new HeadlessApplicationBackend();
		}
#if WINDOWS
		return new Win32ApplicationBackend();
#elif MACOS
		return new AppKitApplicationBackend();
#else
		return new Gtk4ApplicationBackend();
#endif
	}
}
```

Two source files. No `#if` in application logic. `--render` passes `headless: true` and paints the same
control tree offscreen; `--dark`, `--light`, DPI, appearance tracking, clipboard, context menus and
caret blinking all come from the model.

The `#if` symbols above are measured, not assumed: `WINDOWS` is defined for `net10.0-windows`, `MACOS` for `net10.0-macos`, and neither for a portable `net10.0` build on either host (section 6.1).

---

## 3. Design decisions

| # | Topic | Decision | Rationale |
|---|---|---|---|
| **D1** | Type names - **decided** | `Application`, `Window`, and the `Kolvir`-prefixed supporting types in section 4: `ApplicationOptions`, `Screen`, `Timer`, `MenuBar`, `ShutdownMode`, `DpiAwareness`, `WindowState`, `DialogService`, `DialogResult`. `UiHost` keeps its name. | The namespace is already `Kolvir`, so a `UI` segment inside a type name is redundant, and it would have put both spellings (`UiHost` vs `KolvirWindow`) in one namespace. `Kolvir` + noun matches every existing type (`Control`, `Panel`, `Theme`, `Clipboard`). |
| **D2** | Where backends live - **decided** | One project per platform: `Kolvir.Backend.Win32`, `Kolvir.Backend.AppKit`, `Kolvir.Backend.Gtk4`, `Kolvir.Backend.Headless`. | Matches the existing harness boundaries 1:1 (lift `Native/`, `MacUiView`, `GtkUiSurface` wholesale). Keeps `Kolvir` itself `net10.0` + OS-free, which is what makes it AOT-friendly and trimmable. A single multi-TFM backend project would force `net10.0-macos` onto Linux machines. |
| **D3** | Backend selection - **decided** | Compile-time `#if` in the app's own `Backend.cs`, as in section 2. No reflection, no assembly scanning, no module initializer. | Trimming and AOT delete code nothing references; reflection-based discovery needs `DynamicDependency` attributes and silently breaks under `PublishTrimmed`. An explicit factory is four lines and always visible in the call stack. |
| **D4** | Service ownership - **decided** | The **application owns a service container** and is the composition root (section 5). The static ambient slots (`Clipboard.Current`, `SystemTheme.Current`, `ContextMenuPresenter.Current`, `Theme.FontFamily`, `Theme.Palette`) stay, but move to the **bottom** of the resolution chain as fallbacks rather than being the only mechanism. | The earlier answer - "have the app install the statics at startup" - made the app the single writer, which was the real fix for three harnesses disagreeing by hand. It did not let a backend contribute its services without the app naming each one, and it could not give two windows their own presenter. Keeping the statics as fallbacks is what makes the change cost six call sites instead of every control (section 5.9). |
| **D5** | Host per window | Exactly one `UiHost` per `Window`, owned by the window, exposed as `window.Host`. | Already true in all three harnesses. Multi-window therefore needs no change to the host, the control tree, focus, selection or input routing. |
| **D6** | Message loop ownership | The **backend** runs the loop; the application owns the lifecycle around it. `Run()` blocks on the UI thread and returns an exit code. | Each platform has a different loop (Win32 `GetMessage`, GLib `MainLoop`, `NSApplication.Run`). Pretending otherwise (a hand-rolled pump) would break native modal dialogs, menu tracking and the macOS app menu. |
| **D7** | Shutdown semantics - **decided** | Three modes - `OnLastWindowClose` (default), `OnMainWindowClose`, `OnExplicitShutdown` - see section 4.7. macOS keeps the process alive with zero windows only when the app opts into `OnExplicitShutdown`. | The platform convention genuinely differs (a Mac app with no windows still owns the menu bar), but a cross-platform default must be predictable. The three names match WinForms, so nobody has to learn a new vocabulary. |
| **D8** | Headless backend - **decided** | `Kolvir.Backend.Headless` is a **first-class backend**, not a harness special case, and is delivered in migration step 2. The app reaches it through the same explicit factory as the others, so `--render` needs no `#if` of its own. | The render path already exists three times over, one copy per harness, and it is the only display-free check CI has. One implementation makes it testable on any machine and forces the model to work with no window server, which is exactly what migration step 2 depends on. |
| **D9** | Application project shape - **decided** | One `csproj`, one TFM per OS chosen by an MSBuild condition on `TargetFramework`, backend pulled in by a conditional `ProjectReference`. | This is the only arrangement that gives "one project builds everywhere" without forcing the macOS workload onto non-Mac machines. See section 6. |
| **D10** | Multi-window - **decided** | Multi-window is supported. `MainWindow` is identity and convenience, never a requirement: `Run()` is legal with zero windows. See section 4.6. | No platform requires a window to run its loop, but each needs a keep-alive when there is none. Making `MainWindow` mandatory would be a fiction the backends have to work around. |
| **D11** | Service container - **decided** | `Microsoft.Extensions.DependencyInjection` is the container. The public surface is `IServiceCollection` / `IServiceProvider`; the model adds exactly one extension, `AddWindowScoped`. See section 5. | Reverses an earlier hand-written-container proposal, which was based on two claims that measurement disproved: MEDI 10.0.14 is AOT-annotated and warning-free, and it costs +666 KB on a SkiaSharp AOT binary rather than a megabyte (section 5.2). The decisive argument is interop: every ecosystem package registers through `IServiceCollection`, so anything else forces an adapter and a second service graph. Window scope is the one gap MEDI leaves, and it closes in ~40 lines (section 5.4). |
| **D12** | Dialogs in v1 - **decided** | Message box, open/save/folder dialogs and modal `Window.ShowDialog` ship in v1, through `IDialogService` (section 9). Every backend must therefore support a nested loop from migration step 1. | "Are you sure", "open", "save" are in every real app; deferring them leaves apps calling P/Invoke or pulling a third-party package against a window they do not own. The cost is paid once, in the contract, and the headless backend makes the nested path testable. |
| **D13** | Menu bar in v1 - **decided** | `MenuBar` ships in v1, per window, mirrored to the global bar on macOS (section 10). | A macOS app with no menu bar is not merely unpolished, it is broken: Cmd+Q, Cmd+W and the Edit-menu clipboard shortcuts come from the menu bar, so text boxes cannot copy or paste without one. Windows and Linux want the same model drawn as a per-window bar. |

---

## 4. The model

### 4.1 `Application`

Owns the message loop, the window list and the platform services. One per process;
`Application.Current` is the ambient handle controls and services use to reach it.

```csharp
namespace Kolvir;

public sealed class Application
{
	public Application(IApplicationBackend backend);
	public Application(IApplicationBackend backend, ApplicationOptions options);

	public static Application? Current { get; }
	public static int Run(Application application);   // convenience for `return ...;`

	public IApplicationBackend Backend { get; }
	public ApplicationOptions Options { get; }
	public IServiceProvider Services { get; }          // application root provider; see section 5
	public bool IsRunning { get; }
	public int ExitCode { get; }

	public Window? MainWindow { get; set; }
	public IReadOnlyList<Window> Windows { get; }
	public IReadOnlyList<Screen> Screens { get; }
	public IDialogService Dialogs { get; }        // never null: the backend must register one (section 9)

	public event EventHandler? Startup;
	public event EventHandler<ExitEventArgs>? Exiting;                        // see step 2 notes
	public event EventHandler<WindowEventArgs>? WindowOpened;
	public event EventHandler<WindowEventArgs>? WindowClosed;
	public event EventHandler<ActivatedEventArgs>? Activated;                // dock / taskbar click
	public event EventHandler<SecondInstanceEventArgs>? SecondInstance;      // another launch was handed over
	public event EventHandler? ThemeChanged;                                      // light/dark flipped
	public event EventHandler<UnhandledExceptionEventArgs>? UnhandledException;  // fatal unless Handled

	public bool IsPrimaryInstance { get; }    // false when another process owns the instance key

	public int Run();
	public void Exit();                       // == Exit(0)
	public void Exit(int exitCode);
	public void Activate();                   // bring MainWindow forward, or the app if there is none

	public bool CheckAccess();                // true when on the UI thread
	public void Invoke(Action action);        // synchronous marshal to the UI thread
	public void BeginInvoke(Action action);   // asynchronous marshal to the UI thread

	public static void HandleNativeBoundary(Exception exception);  // backends report here (section 4.1.1)
}
```

`Run()` returns the exit code so `Main` can `return app.Run();`. Calling it twice throws; calling
`Exit()` before `Run()` makes the loop return immediately (the standard "cancel startup" escape).

A `SynchronizationContext` is installed for the duration of `Run()` and removed when it returns, so
an `await` in application code resumes on the UI thread instead of on a thread pool thread. Its
`Post` is `BeginInvoke` and its `Send` is `Invoke`, so a continuation follows exactly the rules
those two describe, including the exception path in section 4.1.1. Nothing new is marshalled: the
context is a convenience over the two entry points, not a third one.

#### 4.1.1 Exceptions

Every exception that escapes UI-thread code reaches `UnhandledException`; anything a handler does
not claim is fatal. Concretely:

- `UnhandledExceptionEventArgs.Handled` defaults to **false**, so surviving an exception is an
explicit choice. This differs from WinForms, whose `Application.ThreadException` is implicitly
swallowed: a UI that continues after a fault is usually broken in ways the user cannot see.
- Dispatch points that are already covered: `Startup`, showing a window before the loop,
`WindowOpened`, `WindowClosed`, `ThemeChanged`, `Exiting`, and any action queued with
`BeginInvoke`. Synchronous `Invoke` is deliberately not covered, because its exception already
reaches the caller that is waiting for it.
- Anything the model does not dispatch itself - a window procedure, an AppKit delegate override, a
GObject signal handler, a paint callback - is a *native boundary*: an exception unwinding into it
is a fail-fast with no hook at all. Backends hand those to
`Application.HandleNativeBoundary`, which is static because it must work when no application
exists (a standalone host, as `--render` uses) and in that case rethrows.
- A fault shuts the application down normally - windows close, services dispose, `Exiting` runs -
and then `Run()` rethrows the original exception with its stack intact. The exit code becomes 1
whenever a fault was recorded, even if `Exiting` left it at 0.
- `OutOfMemoryException`, `StackOverflowException` and `AccessViolationException` are never offered
to a handler: the process state is already unusable, so reporting them would only hide a crash.

### 4.2 `ApplicationOptions`

Configuration that every platform needs but that is not window-specific.

```csharp
public sealed class ApplicationOptions
{
	public string? ApplicationName { get; set; }                 // menu bar, taskbar, about box
	public ShutdownMode ShutdownMode { get; set; } = ShutdownMode.OnLastWindowClose;
	public bool FollowSystemAppearance { get; set; } = true;     // light/dark tracking
	public bool? ForcedDarkMode { get; set; }                    // --dark / --light
	public string? FontFamily { get; set; }                      // null = platform default
	public DpiAwareness DpiAwareness { get; set; } = DpiAwareness.PerMonitor;
	public bool AttachConsole { get; set; }                      // Windows: diagnostics to parent console
	public MenuBar? MenuBar { get; set; }                 // application-wide default; see section 10
	public Icon? Icon { get; set; }                       // application-wide default; see section 4.3
	public bool SingleInstance { get; set; }                   // second launch hands over instead of starting
	public string? InstanceKey { get; set; }                   // defaults to ApplicationName; scopes the claim
	public IReadOnlyList<string>? CommandLine { get; set; }    // null = the real one, minus argv[0]
	public Action<IServiceCollection>? ConfigureServices { get; set; }   // see section 5.3
}
```

`--render` / `--dark` / `--light` command-line parsing is deliberately **not** in the model: it is a
`ApplicationOptions` factory that the headless backend and the sample apps share.

### 4.3 `Window`

One OS window. Thin: it forwards to an `IWindowBackend` and raises the cross-platform events.
It does **not** duplicate `UiHost`; `window.Host` *is* the host.

```csharp
public sealed class Window : IDisposable
{
	public Window();
	public Window(Control content);
	public Window(string title, Control content);

	public Control? Content { get; set; }     // becomes Host.Root; owned, and disposed on close
	public UiHost Host { get; }
	public Application? Application { get; }
	public IServiceProvider Services { get; }   // this window's scope; see section 5.4
	public IWindowBackend Backend { get; }      // platform escape hatch; see section 12
	public Screen? Screen { get; }
	public float ScaleFactor { get; }

	public string Title { get; set; }
	public Icon? Icon { get; set; }               // inherits ApplicationOptions.Icon
	public SKSize ClientSize { get; set; }             // logical px
	public SKSize MinimumClientSize { get; set; }
	public SKSize MaximumClientSize { get; set; }
	public SKPoint Location { get; set; }              // logical px, screen space
	public bool Resizable { get; set; }
	public bool TopMost { get; set; }
	public WindowState State { get; set; }      // Normal/Minimized/Maximized/FullScreen
	public Window? Owner { get; set; }
	public MenuBar? MenuBar { get; set; }       // null = inherit ApplicationOptions.MenuBar

	public event EventHandler? Shown;
	public event EventHandler<CancelEventArgs>? Closing;   // cancelable
	public event EventHandler? Closed;
	public event EventHandler? Activated;
	public event EventHandler? Deactivated;
	public event EventHandler? ClientSizeChanged;
	public event EventHandler? ScaleChanged;               // moved to a monitor with a different DPI
	public event EventHandler? StateChanged;

	public SKPoint LogicalToScreen(SKPoint logical);   // menus and popups need screen space
	public void Show();
	public void Show(Window owner);
	public DialogResult ShowDialog(Window? owner);   // modal, pumps a nested loop
	public void Activate();
	public void Close();                                            // raises Closing, then Closed
	public void Dispose();
}
```

`Show()` before `Application.Run()` is legal: the window is created, but `Shown` is deferred until
the loop starts. This keeps `MainWindow = new Window(...)` inside the object initialiser.

**Sizing.** If `ClientSize` is never set, the window sizes to `Content.DesiredSize` clamped to the
screen working area - the same "design size x scale, then clamp" logic that lives in the Win32
harness today. That logic moves into the model so all three platforms agree.

**Content ownership.** The window is the root of its control tree, so it owns it: a control already
disposes its children recursively, and closing a window disposes `Content` and with it the whole
tree. That leaves `Content` - and `Host.Root` - null, and it happens after `Closed` handlers have
run, so a closed handler still reads the controls it was shown, and before the service scope is
disposed, so a control's `Disposing` handler can still resolve a window-scoped service. A closed
window cannot be shown again, so the tree a window is closed over is gone for good: an application
that wants to reuse it has to assign it to another window, or clear `Content`, before the close.

**`ScaleFactor` and `ScaleChanged`.** A window dragged between monitors changes DPI; `ClientSize`
stays logical, the framebuffer changes size. The backend reports it, the model re-runs layout and
invalidates. This is the same contract `UiHost.SetClientSize` already implements; it just needs
a cross-platform trigger.

**Icons.** `Icon` is one type carrying both a bitmap and an optional icon-theme name, because
the three platforms share no icon API at all. Windows wants a pair of `HICON` handles - `ICON_SMALL`
for the title bar, `ICON_BIG` for Alt-Tab and the taskbar - built at the sizes
`GetSystemMetricsForDpi` reports and rebuilt on `WM_DPICHANGED`, so the bitmap is rasterised twice
per DPI. macOS has no per-window icon: what a window shows is the application icon, i.e.
`NSApplication.ApplicationIconImage`, so setting it on a window changes the Dock tile for the whole
process. GTK4 accepts only `gtk_window_set_icon_name`, a name looked up in the current icon theme,
so a pixel-only icon is stored and ignored there, and Wayland takes the icon from the desktop entry
rather than from the window at all.

That asymmetry is why `Icon` is one type with two halves rather than two properties:
`Icon.FromBitmap(...)` (or `FromFile` / `FromStream`) reaches Windows and macOS, `FromName(...)`
reaches GTK, and setting `Name` on a pixel icon covers all three from one object. The icon owns every
bitmap it hands out - `GetBitmap(size)` scales once per size and caches - so it must outlive the
windows using it and must not be disposed while they do.

A shipping macOS `.app` should still put its icon in `Info.plist` as `CFBundleIconFile`; the Dock
assignment is for builds without a bundle, which is what the sample harness is.

**Shortcuts.** A menu item's `ShortcutText` is a hint that draws a key it does not dispatch. A
working shortcut is an `Shortcut`, and the window's menu bar - its own, else
`ApplicationOptions.MenuBar` - is consulted in `UiHost.ProcessKeyDown` *before* the
focused control, which is the precedence native menus use. Because the lookup lives in the host
rather than in a backend, it works on all three platforms, including the Win32 backend, which
records the bar without drawing it yet.

`Shortcut`'s `Control` modifier means the platform's accelerator modifier, not a literal Ctrl:
`DisplayText` renders "Ctrl+D" on Windows and Linux and "Cmd+D" on macOS, and AppKit converts the
same declaration into a real key equivalent. This works because AppKit never reports Command as
`Modifiers.Control`, so `Matches` stays an exact comparison and no key is claimed twice. A disabled
item does not claim its shortcut: the key falls through to the focused control, which is what makes a
greyed-out Save leave Ctrl+S to the editor, and with no control claiming it the key is declined
rather than swallowed.

**Keyboard forwarding.** `UiHost.AddInputSink(IInputSink)` is the seam through which something that
is not the focused control can take the keyboard: the sinks are asked before the menu bar and before
the focused control, for key presses and for typed text. A sink is given the platform's repeat flag
beside the key and modifiers, so a receiver that outlived its own press - a menu closed by the Escape
it took - can tell the rest of a held key's stream from a second deliberate press. An open menu uses
it, and so does a shown
popup - no backend popup takes the keyboard, so the window that has it does the forwarding. While a
popup is open the focus goes to the first tab stop in its content, Escape dismisses it (unless
`PopupOptions.EscapeCloses` says otherwise) and stays with the popup either way, Tab and Shift+Tab
cycle the popup's own controls without reaching the window behind it, and everything else is
delivered to the control inside the popup that has the focus. A popup opened from inside a popup is
owned by the window and placed relative to its anchor, and it takes the keyboard over from the popup
it was opened in for as long as it is open; the sink each popup registers on the window goes away
with it, whichever of the five dismissal paths ended it.

**Nested popups.** A popup opened from a control that is itself in a popup is a surface of the window,
not of the popup it hangs off: on Windows and macOS it is a second owned window of the same window, on
GTK4 a second popover of the same drawing area, and the platform is handed one position - the popup's
top left corner in the *window's* client coordinates - whichever control opened it. The popup layer
does that conversion, because it is the only place that knows both facts: where the anchor sits is
measured in the anchor's own host's coordinates, and the host behind a popup records where it sits in
the window (the `UiHost` that draws a popup keeps its window's host and its own origin in it, rather
than claiming to draw a window it does not draw). Two consequences worth knowing:

- The fit and the clamp are against the display's work area, not against the rectangle of the popup the
  new one was opened from. A drop-down, a tool tip or a popup API call anchored near the bottom or right
  of a popup flips or slides against the screen, and may therefore hang past the edge of the popup it
  was opened from.
- A press outside closes **every** level it is outside of, and stops at the first level it is inside:
  pressing the window behind a stack of two popups closes both at once, while pressing the parent popup
  but outside the popup opened from it closes only that popup. A level whose `DismissOnOutsideClick` is
  false keeps itself open and stops the walk, so a popup that ignored a press is not taken down by it and
  neither are the popups it was opened from. The rule lives in the popup layer rather than in a backend:
  each presentation reports the press with the point it landed on - the dismiss catcher that covers the
  window for an overlaid popup, and the owning window's message procedure or event monitor for a platform
  popup - and the session walks the chain outward, because the rectangle `TryGetPopupBounds` reports is
  already in the window's client coordinates at every level. GTK4 needs nothing of its own there: its
  popovers take no grab, so the press reaches the portable catcher, which reports the same point.
  `IPopupWindow.OutsidePress` is a default interface member that reports nothing, so a popup window
  written outside the library against the earlier interface still compiles and keeps the older
  behaviour - one level per dismissal - rather than the rule; see the Developer Guide.

Closing a popup still takes everything opened from it down with it, so the two rules do not contradict
each other: a press takes the levels it is outside of, and a close takes the subtree under it.

**A popup, losing activation, and the character palette.** A press is not the only thing that dismisses
a popup: a popup that never takes activation has to close when the application loses it, because a
click in another process's window is not a press this process sees and "whoever is frontmost now is
where the user went" is all that is left to observe. macOS's character palette - "Emoji & Symbols",
Control-Command-Space - is the exception, and it is the one case where the user did not go anywhere.
The palette is a process of its own (`com.apple.CharacterPaletteIM`), so a click on a character in it
is geometrically a click outside every window we own, and it deactivates the application: measured on
macOS 27.2, with a text box inside a popup holding the keyboard, the palette is frontmost for about
0.6 seconds before macOS re-activates us and delivers the commit to the field that had the keyboard -
the field inside the popup, because a popup borrows the window's keyboard rather than taking its own.
Dismissing on that deactivation closes the popup one commit too early and drops the character, so the
deactivation caused by the palette does not dismiss; every other one - Finder for the desktop, another
application, the Dock - still does, as does one this cannot attribute, which is why the rule is a
positive test for the palette (`AppKitActivation.IsTextInputSurface`) rather than a negative test for
everybody else. The press monitor is not involved and never sees the click: it is a local monitor, so
it only ever sees events delivered to this process, which is also why the fix is a condition on when
a deactivation dismisses rather than a change to the chain rule above.

**A popup asked where it is while its window moves.** On macOS, and only there, a popup reports as not
showing for the one run-loop pass in which its owning window is moved: `TryGetPopupBounds` answers false
there, while the popup is alive and follows the window correctly, and the answer is back on the next
pass. It is a measured window rather than a defect left open - the platform verification pass, driven on
a real macOS display with injected events, found no other fault in the library and logged this as one
line during the move - and it is documented rather than closed because closing it means teaching a popup
window to answer for a state AppKit has not settled yet: for that pass the rectangle is not "somewhere
else", it is a question the platform cannot take yet. A caller that places something beside a popup
follows a move one pass late; the popup itself still follows it on time.

### 4.4 Screens

```csharp
public sealed class Screen
{
	public SKRect Bounds { get; }         // logical px
	public SKRect WorkingArea { get; }    // excludes taskbar / dock / menu bar
	public float ScaleFactor { get; }
	public bool IsPrimary { get; }
}
```

`Application.Screens` exists so window placement, default sizing and "centre on the owner's screen"
are platform-independent. Today the Win32 harness does this inline and macOS/GTK do it differently.

### 4.5 Timers

```csharp
public sealed class Timer : IDisposable
{
	public Timer();
	public Timer(TimeSpan interval);
	public TimeSpan Interval { get; set; }
	public bool Enabled { get; set; }
	public event EventHandler? Tick;      // always on the UI thread
	public void Start();
	public void Stop();
	public void Dispose();
}
```

Nothing in the application model runs a timer. Time-based behaviour belongs to the control that
needs it, and behaviour that more than one control wants lives in a helper those controls share:
`Caret` owns the timer that blinks the insertion caret and follows its control's focus and
enabled state, so it runs only while the caret is on screen. `TextBox` is one line -
`new Caret(this)` - and any future editable control gets the identical caret the same way.
A control that animates something else uses `Control.CreateTimer` directly. A timer a control
owns is disposed with the control, so there is nothing to remember at shutdown; `Own` exists for
helpers like the caret, which are disposed the same way.

That is deliberate, and it replaced an application-wide tick. A single tick is cheap but wrong in
two ways: it runs whether or not the focused control cares (work every 100-250 ms for a control
that wants none), and it caps whatever the control does to the tick's resolution. An idle window
now has no timer at all, and a control that animates picks its own interval - the caret uses its
real 530 ms blink instead of accumulating 250 ms ticks until they add up.

`Timer` itself is public, so application code uses the same mechanism for polling, debouncing
or animation. Its `Tick` always arrives on the UI thread.

### 4.6 Main window and multi-window

Multi-window is supported. `Window` instances are independent: each owns its own `UiHost`,
its own control tree, its own focus and its own framebuffer. Nothing in the model assumes there is
exactly one.

#### Is a main window required?

**No.** No platform requires a window to be able to run its message loop. But each one needs
*something else* to stay alive with zero windows, and the model has to supply it:

| Platform | Loop with zero windows? | What is actually required |
|---|---|---|
| Windows | Yes - `GetMessage` / `MsgWaitForMultipleObjects` block happily with no `HWND` at all. | Something to post to in order to wake the loop: a message-only window (`HWND_MESSAGE`) or `PostThreadMessage`. The model creates a message-only window lazily when the last window closes under `OnExplicitShutdown`, and destroys it on exit. |
| macOS | Yes - `NSApplication.Run()` runs with no windows; the menu bar stays and the app stays in the Dock. This is the normal state after closing every window. | A real `.app` bundle with an `Info.plist`, plus `NSApp.SetActivationPolicy(.Regular)`. Without the bundle the process runs as an accessory/background app: no Dock icon, cannot become frontmost. `NSApp.MainWindow` simply becomes `nil` and the menu bar keeps working. |
| GTK4 | **No** - `Gtk.Application` quits when its last window is removed, because every window holds an application reference. | `GApplication.Hold()` to keep the app alive with zero windows, released by `Release()` before quitting. `Gtk.Application.ApplicationId` should also be set, for single-instance and DBus behaviour. |

So `MainWindow` is **identity and convenience, never a requirement**:

- it is the default `Owner` for `ShowDialog()` when no owner is passed;
- it is the window `Application.Activate()` brings forward;
- it is the window re-shown when the user clicks the Dock icon or a second instance launches;
- it is the window `OnMainWindowClose` watches;
- on Windows its `HWND` is what taskbar grouping and `WM_DROPFILES` associate with.

Rules:

- `MainWindow` is nullable, and `Run()` is legal with no windows at all; the loop then runs until
  `Exit()`.
- If `MainWindow` is null when the first window is shown, that window becomes `MainWindow`.
- Closing `MainWindow` does **not** clear it, so an app can `Show()` it again later - that is the
  "reopen from the Dock" pattern. `Windows` is the authority on what is currently live.
- `Application.Activated` is raised when the OS asks the app to come forward (Dock click,
  taskbar click, second-instance launch, `open -a`). The default action re-shows and activates
  `MainWindow`; handling the event suppresses the default.
- `ApplicationOptions.SingleInstance` makes a second launch of the executable hand its command
  line to the running process instead of starting a second copy. `InstanceKey` scopes the claim, and
  the second process leaves `Run()` immediately, so a plain `return application.Run();` is enough.
  `Application.SecondInstance` carries those arguments and is always raised on the UI thread;
  its default action is `Activated`. Windows and macOS need a mutex and a named pipe for this,
  because neither OS makes a directly launched binary single-instance; GTK4 gets it from
  `Gio.Application`'s D-Bus registration, which is also the only way to raise another process's
  window on Wayland. That is why the claim is an `IApplicationBackend` member
  (`TryClaimSingleInstance`) rather than library code.

#### Multi-window rules

- `Windows` returns a snapshot, so it is safe to enumerate while closing windows.
- `WindowOpened` fires after `Show()` succeeds; `WindowClosed` fires after `Closed` and after the
  window has left `Windows`.
- `Owner` can be set before or after `Show()`; assigning it on a visible window restacks the
  native window (on Windows the frame is recomputed, otherwise the taskbar keeps the old grouping).
  An owned window always sits above its owner, minimizes with it and is closed with it - the close
  cascade is the model's, because no platform closes owned windows for us: AppKit only orders
  children out and an `HWND` owner keeps its children alive. `Show(owner)` is shorthand for setting
  `Owner` then `Show()`.
- `ShowDialog()` disables the owner and runs a nested loop; it returns once the window has closed.
- Process-wide services (`Clipboard`, `SystemTheme`, `Theme`) are shared by every
  window. The context-menu presenter is per window, which the existing interface already implies.
- No timer is process-wide, so nothing has to be suspended when a window is hidden or minimized:
  a control-owned timer only runs while its control has focus.
- Focus is per window. Closing the focused window does not clear another window's
  `Host.FocusedControl`.
- `ThemeChanged` is broadcast to every window, which then repaints.
- Windows may be created at any time on the UI thread, including from inside an event handler.
  `Application.Current` is set for the whole process, so a control can reach the app without
  being handed one.

### 4.7 Shutdown modes

```csharp
public enum ShutdownMode
{
    OnLastWindowClose,   // default
    OnMainWindowClose,
    OnExplicitShutdown,
}
```

| Mode | The loop ends when | Keep-alive needed with zero windows |
|---|---|---|
| `OnLastWindowClose` | the last entry in `Windows` closes | no |
| `OnMainWindowClose` | `MainWindow` closes | no - the loop ends while `MainWindow` still exists, so the keep-alive is never reached |
| `OnExplicitShutdown` | `Exit()` is called | **yes** - message-only window on Windows, `GApplication.Hold()` on GTK4, nothing on macOS |

`Exit()` closes every window first: each raises `Closing`, and cancelling **any** of them aborts the
shutdown (this matches WinForms, where `Application.Exit()` respects `FormClosing`). The
`Application.Exit` event runs last and can also cancel. `ExitCode` is set by `Exit(int)`, or by
the backend when the platform ends the loop on its own (for example the macOS app menu's Quit).

---

## 5. Services and dependency injection

The application is the composition root. It owns a service container built on
`Microsoft.Extensions.DependencyInjection`, and three parties register into it: the backend
(platform services), the app (`Options.ConfigureServices`), and the model (its own defaults).
Controls reach the result through the same parent chain they already use to reach their host.

### 5.1 What is already a service

Three things in the library are pluggable today, and together they are the entire platform-service
surface:

| Service | Interface | Registered by | Read by |
|---|---|---|---|
| Clipboard | `IClipboard` | the backend | `TextBox` cut/copy/paste, `UiHost.CopySelection`, app clipboard access |
| System appearance | `ISystemTheme` | the backend | `SystemTheme.Refresh` |
| Context menus | `IContextMenuPresenter` | the backend | `ContextMenu.Show` |

That is six call sites in four files. Making them injectable is not the expensive part of this
design; section 5.9 covers the part that is. `Theme` is deliberately *not* on the list, and section 5.8
explains why.

### 5.2 Why MEDI, and what changed my mind

An earlier draft of this section proposed a hand-written container, on the grounds that MEDI costs
size and warns under AOT. Both halves of that were measured, and both were wrong.

**AOT and trimming are not a problem.** `Microsoft.Extensions.DependencyInjection` 10.0.14 carries
the .NET 10 `IsAotCompatible` assembly metadata. A project published with `PublishAot=true` and
`VerifyReferenceAotCompatibility=true`, using `AddSingleton<TService, TImpl>()`, `AddScoped`,
`AddTransient` and `BuildServiceProvider`, produces **zero** IL2xxx and zero IL3058 warnings. The
control case shows the analyzer is live rather than asleep: the same project referencing
`Newtonsoft.Json` 13.0.3 emits IL3058 immediately.

**Size is real, bounded, and smaller in context.** NativeAOT `win-x64` publish, measured:

| Probe | No MEDI | With MEDI | Delta |
|---|---|---|---|
| Console app, four services | 1,144 KB | 2,166 KB | +1,022 KB |
| Console app + SkiaSharp + Kolvir | 1,475 KB | 2,141 KB | **+666 KB** |
| `WinFormsApp3` AOT harness as it ships today | 7.59 MB | ~8.2 MB | ~ +8.8% |

Only ~36 KB of the delta is MEDI's own IL. The rest is CoreLib machinery its resolve path needs -
reflection invoke, generic dictionaries, interface dispatch maps, constructed EE types - and a
SkiaSharp app already keeps most of that, which is why the marginal cost in a real Kolvir binary
is 666 KB rather than a megabyte.

**And the argument this document was not weighing is interop.** The .NET ecosystem registers through
`IServiceCollection`: `AddLogging`, `AddOptions`, `AddHttpClient`, `AddDbContext`, `AddSerilog`,
`AddMediatR`, `AddRefitClient`, `AddHealthChecks` - all of them are extension methods on that one
interface. A container that is not `IServiceCollection` does not fail loudly; it forces an adapter or
a second container, and the app ends up with two service graphs and a seam between them. A UI
framework that makes the rest of .NET awkward to use has traded the wrong 666 KB.

**What MEDI genuinely does not do** is one thing: a scope created *with a payload*. `CreateScope()`
gives you a scope, not a scope bound to a window. Section 5.4 closes that in about forty lines inside the
model, so an app never sees it.

### 5.3 What the app sees

The public surface is MEDI's own, so ecosystem packages drop in unchanged:

```csharp
var app = new Application(backend, new ApplicationOptions
{
	ConfigureServices = services =>
	{
	    services.AddLogging(b => b.AddDebug());                   // any MEDI package
	    services.AddSingleton<IMainViewModel, MainViewModel>();
	    services.AddWindowScoped<IDocumentViewModel>(
	        (window, _) => new DocumentViewModel(window.Title));  // the one Kolvir extension
	},
});
```

| Surface | Type | Notes |
|---|---|---|
| `ApplicationOptions.ConfigureServices` | `Action<IServiceCollection>` | runs after the backend, before model defaults |
| `IApplicationBackend.RegisterServices` | `void (IServiceCollection)` | the backend's platform services (section 5.6) |
| `Application.Services` | `IServiceProvider` | the root provider |
| `Window.Services` | `IServiceProvider` | that window's scope |
| `Control.Services` | `IServiceProvider?` | host -> window scope -> root; null when detached |
| `AddWindowScoped<TService>` | `IServiceCollection` extension | the only Kolvir-specific registration (section 5.4) |

`Kolvir` references `Microsoft.Extensions.DependencyInjection`, so `IServiceCollection` and every
package's `Add*` extension arrive transitively and an app does not add the reference itself.

Two rules survive from the earlier draft:

- **Resolve never throws.** Use `GetService<T>()` - null when absent - not `GetRequiredService<T>()`.
  A control that was never attached to a window must still work, and the headless backend must
  render with no clipboard and no presenter.
- **Registration order is fixed**: backend, then `Options.ConfigureServices`, then model defaults.
  Last registration wins, so an app overrides a platform service by registering it again - which is
  how the Windows harness's `--classic-menus` switch becomes a one-line app registration instead of
  a static flag.

### 5.4 Three lifetimes, and why window scope needs a helper

MEDI's three lifetimes map one-to-one onto the model, which is itself an argument for using it:
every .NET developer already knows the vocabulary.

| Lifetime | MEDI call | One per | Examples | Disposed |
|---|---|---|---|---|
| Application | `AddSingleton` | process | `IClipboard`, `ISystemTheme`, `IDialogService`, app view models | root provider dispose (section 8) |
| Window | `AddScoped` | window | `IContextMenuPresenter`, per-window view models, menu bar host | that window's scope dispose |
| Transient | `AddTransient` | resolve | short-lived helpers, option objects | by the caller |

The context-menu presenter is what forces the window lifetime. Today it is constructed as
`new Win32ContextMenuPresenter(window.Handle, window.LogicalToScreen)` and is bound to one `HWND`
for its whole life, so neither a singleton nor a flat container can express it.

The missing primitive is a scope created *with* the window. MEDI has `CreateScope()` but no
`CreateScope(payload)`, so the model carries a mutable accessor inside the scope and fills it in
immediately after creating the scope:

```csharp
// ../src/core/Kolvir/Services/WindowScope.cs - the whole mechanism.
internal sealed class WindowAccessor { public Window? Window { get; set; } }

public static class ServiceCollectionExtensions
{
	/// <summary>One instance per window, built with the window, disposed when it closes.</summary>
	public static IServiceCollection AddWindowScoped<TService>(
	    this IServiceCollection services, Func<Window, IServiceProvider, TService> factory)
	    where TService : class
	    => services.AddScoped<TService>(sp => factory(
	        sp.GetRequiredService<WindowAccessor>().Window
	            ?? throw new InvalidOperationException(
	                   "A window-scoped service was resolved outside a window scope."),
	        sp));
}

// Window, when the platform creates it:
_scope = _application.Services.CreateScope();
_scope.ServiceProvider.GetRequiredService<WindowAccessor>().Window = this;
Services = _scope.ServiceProvider;
```

Verified under `PublishAot` with the AOT analyzers on: zero warnings, and two windows resolve
independent instances. Because it is `AddScoped` underneath, a window-scoped service can depend on
singletons normally, and anything the *app* registers `AddScoped` also becomes per-window - which is
the behaviour a view-model-per-window author expects.

It also answers the escape-hatch question left open in section 12: the factory receives the `Window`,
whose `Backend` is the platform's own `IWindowBackend`, so a backend registers native services
without the model ever knowing what an `HWND` is.

### 5.5 How a control reaches its services

`Control` already resolves its host up the parent chain:

```csharp
public UiHost? Host => _host ?? Parent?.Host;
```

Services use the same chain, so the accessor is the same one-liner:

```csharp
public sealed class Control
{
	public UiHost? Host => _host ?? Parent?.Host;
	public IServiceProvider? Services => Host?.Services;
	public TService? GetService<TService>() where TService : class
	    => Services?.GetService(typeof(TService)) as TService;
}
```

`UiHost.Services` is set by the window that owns the host. Lookup for a platform service then
reads:

    control -> host -> window scope -> root provider -> static `Current` -> built-in fallback

The static slot stays in that chain on purpose. It is how a detached control still gets a clipboard,
and it is why the migration in section 11 needs no flag day: existing harnesses keep assigning
`Clipboard.Current` and keep working while the backends move over.

The call sites become one-line fallbacks:

```csharp
// TextBox
(GetService<IClipboard>() ?? Clipboard.Current).SetText(SelectedText);

// ContextMenu.Show(host, ...) - the host is already a parameter
var presenter = host.Services?.GetService<IContextMenuPresenter>()
    ?? ContextMenuPresenter.Current;
```

### 5.6 The backend registers the platform services

This is the part that pays for itself immediately. Today all three harnesses hand-install the same
services, in the same order, with the same fallbacks, in `Program.cs`:

```csharp
Clipboard.Current = new Win32Clipboard();
SystemTheme.Current = new Win32SystemTheme();
SystemTheme.Refresh();
ContextMenuPresenter.Current = new Win32ContextMenuPresenter(window.Handle, window.LogicalToScreen);
```

Under the model the backend registers them and the app never mentions them. A single
`RegisterServices` replaces the five `Create*`/`Dialogs` members section 7 used to carry, which also means
a new platform service no longer changes `IApplicationBackend` and breaks every backend:

```csharp
// Kolvir.Backend.Win32
public void RegisterServices(IServiceCollection services) => services
	    .AddSingleton<IClipboard, Win32Clipboard>()
	    .AddSingleton<ISystemTheme, Win32SystemTheme>()
	    .AddWindowScoped<IContextMenuPresenter>((window, _) =>
	        new Win32ContextMenuPresenter(
	            ((Win32WindowBackend)window.Backend).Handle, window.LogicalToScreen));
```

The generic `AddSingleton<TService, TImpl>()` form is the AOT-safe one: the implementation type
carries `DynamicallyAccessedMembers`, so the trimmer keeps its constructor and no warning is
produced. See section 5.10 for the rest of the safe subset.

### 5.7 What the container is not for

- **Controls are constructed, not resolved.** `new Button { ... }` stays how the tree is built,
  exactly as `DemoUi` does it. A container that builds controls has to answer "who sets `Parent`?",
  and every answer is worse than `Controls.Add`. Services are collaborators, not the tree.
- **No service location during paint.** Resolve in a constructor or an event handler. A
  `GetService` inside `OnPaint` is a dictionary lookup per frame and a lifetime bug waiting to
  happen.
- **The container being thread-safe does not make controls thread-safe.** MEDI's provider is safe to
  resolve from any thread; `Control` state is not. `Invoke`/`BeginInvoke` (section 4.1) are still how
  other threads reach the UI.
- **It does not own the app's architecture.** No convention-based registration, no decorators, no
  interceptors. An app that wants those layers Scrutor or a source generator on top - and should
  read section 5.10 first, because assembly scanning is the one MEDI-adjacent pattern that is not AOT-safe.

### 5.8 Why `Theme` stays static

`Theme` is read 67 times across 11 files, nearly all of them inside paint methods, and it is
not really a service: it is branding state, the way `SystemColors` and WPF's merged resource
dictionaries are process-wide. Injecting it would thread a parameter through every paint pass that
is the same object for every control in the process, and would make the documented one-liner for
dark mode - `Theme.Palette = Palette.Dark` - impossible without a provider handle.

So it stays static and stays out of the container. If per-window theming is ever wanted, the move
is to make `Theme` a facade over an `ThemeData` instance in the application scope, with
`Control.Theme` defaulting to it: one class plus an accessor, not 67 call sites. That is
deliberately not v1.

### 5.9 What it costs

| Change | Where | Size |
|---|---|---|
| `Microsoft.Extensions.DependencyInjection` package reference | `Kolvir.csproj` | +666 KB on a SkiaSharp AOT binary |
| `WindowScope` + `AddWindowScoped` | 1 new file in `../src/core/Kolvir/Services/` | ~40 lines |
| Platform services read from the provider | `Control`, `UiHost`, `TextBox`, `ContextMenu` | 6 call sites |
| `Services` threaded through host and window | `UiHost`, `Window`, `Application` | ~20 lines |
| Backends register instead of exposing `Create*` | 3 backends | moves code, no new code |
| Harness `Program.cs` shrinks | 3 harnesses | ~6 lines each |

The 67 `Theme` reads are untouched, and that is the whole reason this is affordable now rather
than after the control set grows.

Against the hand-written container an earlier draft proposed, the trade is +666 KB and one package
dependency, in exchange for every MEDI-based package working unchanged, keyed services, `IOptions`,
scope validation, `IDisposable`/`IAsyncDisposable` tracking, and a container that is not ours to
debug. If binary size ever becomes the binding constraint, `Services` is only an `IServiceProvider`,
so a smaller provider can be swapped in behind it - the assumption is confined to
`../src/core/Kolvir/Services/`.

### 5.10 AOT and trimming guardrails

`Kolvir` is already `IsAotCompatible`, which turns on `EnableTrimAnalyzer`, `EnableAotAnalyzer` and
`EnableSingleFileAnalyzer` for the library; apps get the same by setting `PublishAot`. Three
additions:

- **`VerifyReferenceAotCompatibility`** in the sample apps, so IL3058 flags any dependency that
  ships without the .NET 10 AOT metadata. Expect exactly one warning and do not blanket-suppress it:
  **SkiaSharp 4.154.0 does not carry the metadata** (measured), even though it works under AOT.
  Suppress that one assembly by name, with a comment saying why.
- **The AOT-safe MEDI subset**: `AddSingleton<TService, TImpl>()`, `AddSingleton<TService>(instance)`,
  `AddSingleton/AddScoped/AddTransient(Func<IServiceProvider, TService>)`, `AddWindowScoped`, and
  `BuildServiceProvider`. Avoid the three that warn: `ActivatorUtilities.CreateInstance` on types
  without `DynamicallyAccessedMembers`, `GetService(Type)` with a type built at runtime, and
  assembly scanning.
- **No `Microsoft.Extensions.Hosting`.** A UI app owns its own lifetime; `IHost` brings
  configuration, logging providers, hosted services and a shutdown model that fights section 4.7. Use
  `ServiceCollection` + `BuildServiceProvider` directly, which is what section 5.3 shows.

---

## 6. One project, three platforms

### 6.1 Project file

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
	<OutputType>Exe</OutputType>
	<Nullable>enable</Nullable>
	<PublishAot>true</PublishAot>
	<IsAotCompatible>true</IsAotCompatible>
	<!-- Flags dependencies that ship without .NET 10 AOT metadata. Expect exactly one
	     warning (SkiaSharp) and suppress that assembly by name (section 5.10). -->
	<VerifyReferenceAotCompatibility>true</VerifyReferenceAotCompatibility>

	<!-- Exactly one TFM per OS: net10.0-macos needs the macOS workload and Xcode, which only
		 exist on a Mac, so it must never appear in a TFM list that Windows has to evaluate. -->
	<TargetFramework Condition="$([MSBuild]::IsOSPlatform('windows'))">net10.0-windows</TargetFramework>
	<TargetFramework Condition="$([MSBuild]::IsOSPlatform('osx'))">net10.0-macos</TargetFramework>
	<TargetFramework Condition="$([MSBuild]::IsOSPlatform('linux'))">net10.0</TargetFramework>
	<TargetFramework Condition="'$(TargetFramework)' == ''">net10.0</TargetFramework>
  </PropertyGroup>

  <ItemGroup>
	<ProjectReference Include="..\..\core\Kolvir\Kolvir.csproj" />
	<ProjectReference Include="..\..\backends\Kolvir.Backend.Headless\Kolvir.Backend.Headless.csproj" />
  </ItemGroup>
  <!-- Microsoft.Extensions.DependencyInjection arrives transitively from Kolvir (section 5.3). -->

  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0-windows'">
	<ProjectReference Include="..\..\backends\Kolvir.Backend.Win32\Kolvir.Backend.Win32.csproj" />
  </ItemGroup>
  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0-macos'">
	<ProjectReference Include="..\..\backends\Kolvir.Backend.AppKit\Kolvir.Backend.AppKit.csproj" />
  </ItemGroup>
  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
	<ProjectReference Include="..\..\backends\Kolvir.Backend.Gtk4\Kolvir.Backend.Gtk4.csproj" />
  </ItemGroup>
</Project>
```

Neither platform symbol is guesswork: both were measured by printing `$(DefineConstants)` from a build
on each machine, and by compiling `#if` probes.

| TFM (host) | Platform symbols defined |
|---|---|
| `net10.0-windows` (Windows) | `WINDOWS`, `WINDOWS7_0`, `WINDOWS7_0_OR_GREATER` |
| `net10.0-macos` (macOS) | `MACOS`, `__MACOS__`, `__UNIFIED__`, `MACOS26_0`, ... |
| `net10.0` portable (either host) | none |

`MACOS` is therefore correct as written and no `<DefineConstants>` fallback is needed.
`__MACOS__` is defined too - it is the older Xamarin name - but `MACOS` is preferred because it
matches `WINDOWS`. Linux has no OS-specific TFM at all (there is no `net10.0-linux`), so the
`#else` branch in `Backend.cs` is the only way to express it, not a shortcut.

The same measurement is what makes the `IsOSPlatform` block load-bearing rather than tidy: a
portable `net10.0` build **on a Mac** defines neither symbol, so `#if MACOS` there would silently
fall through to the GTK4 branch and produce a Linux binary on a Mac. Selecting one TFM per OS is what
keeps `Backend.cs` honest.

### 6.2 What each OS builds

| OS | TFM | Backend | Publish |
|---|---|---|---|
| Windows | `net10.0-windows` | Win32 | `dotnet publish -r win-x64` -> single-file AOT exe |
| macOS | `net10.0-macos` | AppKit | `dotnet publish -r osx-arm64` -> `.app` bundle |
| Linux | `net10.0` | GTK4 | `dotnet publish -r linux-x64` |
| Headless (CI, tests) | any of the above | Headless | In-process; renders a PNG, never opens a window |

CI runs one job per OS for the tests, each on its own runner (`tests.yml`). It does not build the
application any more: the macOS bundle is built on `macvm`, where a build takes seconds and the app
can be run for real (`MACOS-TESTRUN.md`), and the packaging workflows exist to produce packages
rather than applications.

One constraint on the render step, measured rather than assumed: on Linux it has to run before any
GTK type is loaded. `Gtk.Module.Initialize()` opens the display and exits the process with code 1
when there is none, before `InitCheck()` can report anything, so a render path that initialises the
toolkit cannot run on a runner without a display server. `GtkHarness` is the reference for the
ordering (see `DEVELOPER-GUIDE.md`, "On Linux (GTK4)"). The side effect is that a headless render uses
`--dark` / `--light` and a default typeface instead of the desktop's, which is also what makes the
PNGs comparable between runs.

**Rejected alternative:** list all three TFMs unconditionally and pass `-f`. It makes a Windows
`dotnet build` try to restore the macOS workload, which fails on every machine without Xcode. The
`IsOSPlatform` condition costs one line and never fails.

### 6.3 Where the sample apps land

The three harnesses become **three thin wrappers over the model** during the migration (section 11) and are
eventually deleted, replaced by one `Kolvir.Demo.App` project that is multi-TFM per section 6.1. The shared
sample control tree and `RenderToPng` are already the cross-platform content and do not change; they
ended up inside `Kolvir.Demo.App` itself rather than in a project of their own, because a
platform-neutral sample library resolves a feature package to its Linux folder even on Windows.

---

## 7. Backend contract

```csharp
public interface IApplicationBackend
{
	void Initialize(Application application);
	int Run();                                  // enter the platform loop; return the exit code
	void Quit(int exitCode);
	void Invoke(Action action, bool synchronous);

	IWindowBackend CreateWindow(Window window);

	// Single instance. Returns false when another process owns the instance key, in which case the
	// backend has already forwarded Options.ResolveCommandLine() to it. Backends that get uniqueness
	// from the toolkit (GTK4) forward through their own event instead of a pipe.
	bool TryClaimSingleInstance();
	event EventHandler<SecondInstanceEventArgs>? SecondInstance;
	event EventHandler? Activated;      // a re-activation the backend observes itself; may never fire

	// Platform services, registered once before the app configures its own. See section 5.6.
	void RegisterServices(IServiceCollection services);

	IReadOnlyList<Screen> GetScreens();
	void Shutdown();
}
```

```csharp
public interface IWindowBackend : IDisposable
{
	UiHost Host { get; }          // the backend creates and owns the host for its surface
	float ScaleFactor { get; }
	Screen? Screen { get; }

	string Title { get; set; }
	SKSize ClientSize { get; set; }            // logical px
	SKSize MinimumClientSize { get; set; }
	SKSize MaximumClientSize { get; set; }
	SKPoint Location { get; set; }
	bool Resizable { get; set; }
	bool TopMost { get; set; }
	WindowState State { get; set; }
	IWindowBackend? Owner { get; set; }   // applied live, not just at creation
	WindowState State { get; set; }
	MenuBar? MenuBar { get; set; }         // per window; macOS mirrors the active bar

	void Show();
	void ShowDialog();
	void Activate();
	void Close();                              // request close; the window raises Closing
	void SetTitleBarAppearance(bool dark);     // dark chrome on macOS, dark caption on Windows

	// Raised by the platform; forwarded to Window.
	event EventHandler? Shown;
	event EventHandler? CloseRequested;
	event EventHandler? Closed;
	event EventHandler? Activated;
	event EventHandler? Deactivated;
	event EventHandler? ClientSizeChanged;
	event EventHandler? ScaleChanged;
	event EventHandler? StateChanged;
}
```

`RegisterServices` replaces the `CreateSystemTheme` / `CreateClipboard` / `CreateContextMenuPresenter`
/ `Dialogs` members an earlier draft carried. A flat list of `Create*` methods makes every new
platform service a breaking change to `IApplicationBackend`; one registration hook does not. It
also makes the platform services lazy, so the headless backend never constructs a clipboard it will
not use.

**Input stays where it is.** The backend forwards pointer, key and text events straight into
`Host.ProcessMouseMove/Down/Up/Leave`, `ProcessKeyDown/Up`, `ProcessTextInput`, `ProcessContextMenu`
and `SetClientSize` - exactly as the harnesses do now. The model does not interpose on input; it
only adds the lifecycle, services and loop around it.

**Dialogs and menus are in the contract from day one** (D12, D13). `IDialogService` arrives
through `RegisterServices`, so the dialog implementations live in the backend without widening this
interface. What the contract does require is that a backend tolerate a **nested loop**: `ShowMessage`,
`OpenFile` and `ShowDialog` re-enter the platform loop and return only when the modal session ends,
while `Invoke` callbacks still dispatch to the same UI thread. `MenuBar` is per window; the AppKit
backend mirrors the active window's bar into the global one, which is the only place the two
presentations diverge.

---

## 8. Lifecycle

```
Main()
  `- new Application(backend, options)
	   |- backend.Initialize(this)          native Skia, DPI awareness, console, app object
	   |- build the container               ServiceCollection -> backend.RegisterServices ->
	   |                                    Options.ConfigureServices -> BuildServiceProvider
	   |- install service slots             Clipboard.Current, SystemTheme.Current,
	   |                                    ContextMenuPresenter.Current, Theme.FontFamily
  `- app.Run()
	   |- Startup                            cancellable via Exit()
	   |- show windows shown before Run()   Shown fires; MainWindow defaults to the first
	   |- backend.Run()                      <- the platform message loop
	   |    |- input  -> Host.Process*        routed to the window that received it
	   |    `- theme  -> SystemTheme.Refresh() + ThemeChanged + invalidate all windows
	   |- loop ends: Exit() called, ShutdownMode condition met, or the platform quits
	   |- Exit event                         cancellable
	   `- teardown, in this order:
			1. dismiss open context menus / popups
			2. close and dispose every window - its control tree, then its service scope
			3. dispose the root provider (disposes application-scoped services), then clear the static slots
			4. backend.Shutdown()
  `- return ExitCode
```

Teardown order matters and is exactly what is hand-coded (differently) in all three harnesses today.
The macOS `CGImage`/`SKSurface` lifetime rule that the developer guide documents lives inside window
disposal; centralising it removes a class of crash-on-exit bug.

**Threading.** Everything public on `Application`, `Window` and `Control` is
UI-thread only. `Invoke`/`BeginInvoke` are the only cross-thread entry points, and `CheckAccess()`
lets application code assert. No internal locking: the existing library is single-threaded and
staying that way is a feature.

---

## 9. Dialogs

```csharp
public interface IDialogService
{
	DialogResult ShowMessage(MessageBoxOptions options, Window? owner);
	string? OpenFile(FileDialogOptions options, Window? owner);
	string? SaveFile(FileDialogOptions options, Window? owner);
	string? PickFolder(FileDialogOptions options, Window? owner);
	FontSelection? PickFont(FontDialogOptions options, Window? owner);
}
```

Backed by `MessageBoxW` / `IFileDialog` / `ChooseFontW` on Windows, `NSAlert` / `NSOpenPanel` /
`NSFontPanel` on macOS, and `Gtk.AlertDialog` / `Gtk.FileDialog` / `Gtk.FontChooserDialog` on GTK.
`IFileDialog` rather than `GetOpenFileNameW` because only the former can pick a *folder*
(`FOS_PICKFOLDERS`), and `PickFolder` is one of the calls. `PickFont` returns an
`FontSelection` value rather than an `Font`, so the caller owns the font it builds; null is
cancellation. The
service arrives through `RegisterServices` (section 5.6)
rather than as a nullable member on the backend interface, so the headless backend supplies a scripted
implementation instead of a native one - which is also how modal-dialog code paths become testable.

`ShowDialog` on a window is a *nested* message loop on all three platforms: the modal session re-enters
the loop `Run()` started and returns when the dialog closes. That is why the nested-loop requirement is
part of the backend contract from migration step 1 (section 7) instead of being bolted on later - it is the
first feature that makes "the backend owns the loop" observable, and retrofitting it after three
backends exist is how modal bugs get baked in.

Dialogs are **v1** (D12). Concretely:

- Every backend, headless included, registers an `IDialogService` in `RegisterServices` (section 5.6).
- `Window.ShowDialog` is a real modal window on all three platforms, not a model-side loop.
- The headless backend supplies a scripted service, so modal code paths are testable with no display.

`Application.Dialogs` (section 4.1) is the convenience accessor; `Services.GetService<IDialogService>()`
is the general path a control or view model uses (section 5.5).

### 9.1 The Windows apartment requirement

`IFileDialog` is an in-proc COM object, and `IFileDialog::Show` **never returns** on a multi-threaded
apartment - it does not even create its window. The failure mode is therefore an application that
freezes the instant the user asks for a file, with nothing thrown, nothing logged and nothing for
`UnhandledException` to report. `MessageBoxW` is plain `user32`, so a message box keeps working on the
same thread, which makes the symptom look like "only the file dialogs are broken".

The apartment is chosen **before `Main` runs**, by the runtime, from `[STAThread]` on the entry point.
Nothing a backend can do afterwards changes it: `CoInitializeEx` on a thread the runtime already made
MTA fails with `RPC_E_CHANGED_MODE`, and `Thread.GetApartmentState` reports `MTA` even on threads where
COM was never initialized, so it is not evidence either way. Consequences:

- **An application's entry point must carry `[STAThread]`.** It is ignored on macOS and Linux, so it
  costs nothing to have on all three.
- `Win32ApplicationBackend.Initialize` still calls `CoInitializeEx(STA)` - as a *confirmation*, and to
  take the reference count `CoUninitialize` releases in `Shutdown`.
- `Win32DialogService.OpenFile` / `SaveFile` / `PickFolder` check
  `Win32ApplicationBackend.IsSingleThreadedApartment` and throw `InvalidOperationException` naming
  `[STAThread]` when it is false. Turning a silent hang into a loud exception is the whole point: this
  is the one failure in the model that no amount of error handling above it could ever catch.

---

## 10. Everything else the model should own

The question "what else might such a model need?" is really "what do the three harnesses currently
do that an application should not have to". Inventory, with a recommendation for each. The three
tiers below are *feature* priorities; they are not the same axis as the migration steps in section 11.
Tier 1 **is** the v1 scope (D12, D13).

### Tier 1 - required for the model to be worth having

| Feature | Why it belongs in the model |
|---|---|
| Message loop + lifecycle | The whole point. |
| Window creation, show/close, sizing, placement | Currently 759 lines of P/Invoke on Windows alone. |
| Platform-service bootstrap (Skia native load, clipboard, system theme, context-menu presenter, default font) | Three harnesses each wire it by hand; a missed one is a silent null-ref. |
| DPI awareness + `ScaleChanged` | `SetProcessDpiAwarenessContext` must run before any window; the model owns "before". |
| Control-owned timers -> caret blink | Caret blink without an idle clock, and the seam for animation later. `Caret` is the shared caret; `CreateTimer` is the seam. |
| `Screens` + working-area clamping | Default window size/placement is currently platform-specific. |
| `Exit`/`ExitCode`, `ShutdownMode`, cancellable `Exit` | Needed to make `Run()` return sanely. |
| `Invoke`/`BeginInvoke`/`CheckAccess` | The only safe cross-thread entry point. |
| `UnhandledException` | An exception on the UI thread otherwise kills the loop with no hook. Landed after step 6; see section 4.1.1. |
| Headless backend + `--render` | CI depends on it today; it is the only display-free test path. |
| Message box + file/folder dialogs | Every app needs "open", "save", "are you sure"; deferring it means apps reach for P/Invoke. v1 (D12). |
| Menu bar (`MenuBar`) | macOS needs one to look native *and* to get Cmd+Q, Cmd+W and the Edit-menu clipboard shortcuts; Windows and Linux want it per window. One model, two presentations. v1 (D13). |

### Tier 2 - needed to be usable for real apps

| Feature | Why |
|---|---|
| `Timer` (public) | Animations, polling, debounce - without it every app rolls its own `SetTimer`. |
| Window icons | Title bar + taskbar; three different APIs. Done: one `Icon` carrying pixels and a theme name (section 4.3). |
| `Activated`/`Deactivated`, `TopMost`, `Owner` | Taskbar grouping and modality on Windows; window ordering on macOS. Done, with one caveat: GTK4 cannot keep a window above others (`TopMost`) and Wayland leaves the stacking of an owned window to the compositor. |
| App-scoped single instance / re-activate | Common enough that every app writes it wrong. Done: `SingleInstance`/`InstanceKey` plus app-level `Activated` and `SecondInstance` (section 4.6). |

### Tier 3 - native feel

| Feature | Why |
|---|---|
| Accelerator/shortcut dispatch | Done: `Shortcut` on `MenuItem`, dispatched by the window's menu bar before the focused control sees the key (section 4.3). |
| Drag & drop + file open | OS-level, per platform, frequently requested. Done for drop: `AllowDrop` plus `DragEnter`/`DragOver`/`DragDrop`/`DragLeave` and `DataObject`; drag *out* is not started by the library yet. |
| Clipboard image/file formats | Done: `ClipboardContent` carries text, HTML, RTF, PNG images, file lists and custom formats across all three backends, with change notifications ([`CLIPBOARD.md`](CLIPBOARD.md)). |
| Native file-drop on window | Done: `IDropTarget` on Windows, `NSDraggingDestination` on macOS, `Gtk.DropTarget` on GTK4, all routed by the feature's own `DragDropRouter`; the core library names none of it (`DEVELOPER-GUIDE.md`, "Drag and drop"). |
| IME / dead keys / composed input | Done on GTK4 and Windows: a text box holds a preedit outside its value, draws it at the caret, and commits it through the ordinary text path, so dead keys, Compose and a daemon-driven IME all work (`dev-docs/IME.md`). GTK4 drives it from `Gtk.IMMulticontext`, Windows from `WM_IME_*` plus Imm32. macOS (`NSTextInputClient`) is designed there and not implemented, so it still takes text from the keyboard alone. |
| Notification / tray / dock badge | Badging is done, as a rung-3 package: `Kolvir.Feature.Badges` puts a count, a label or a dot on the taskbar button or dock icon, with an urgent nudge, and names nothing in the backends but their public seams (`DEVELOPER-GUIDE.md`, "App badging"). On Linux it is a dock convention rather than a platform API, so a bare GNOME desktop shows nothing. Notifications and the tray are still deferred. |
| Accessibility (UIA / NSAccessibility / AT-SPI) | Large, and worth designing separately. |
| Custom window chrome | Only if the default chrome proves insufficient. |

**Explicitly not the model's job** (stays in `Kolvir`, unchanged): rendering, controls, layout,
measure/arrange, theming palettes, selection, input routing, focus, hit testing. The model wraps the
library; it does not re-enter it.

---

## 11. Migration

Each step was independently buildable and mergeable, and each landed on `feature/application-model`
with a notes section below it. The steps are ordered so that the riskiest one (step 2, the only one
that touches the painting path) is provably pixel-neutral before anything is deleted.

| # | Step | Scope | Done when |
|---|---|---|---|
| 1 | Extract the backend interfaces | `../src/core/Kolvir/Platform/*.cs` (interfaces only; the dialog service and the per-window menu bar are part of it) and `../src/core/Kolvir/Application/*.cs` (`Screen`, `WindowState`, and empty `partial` declarations of `Application`/`Window`) | Solution builds; no harness references them yet; the nested-loop requirement is documented on `IDialogService` |
| 2 | `Application` + `Window` over a headless backend | `Kolvir.Backend.Headless`; `KolvirDemo.RenderToPng` reimplemented on it | The existing PNG is byte-identical (or pixel-identical) and CI's render job passes |
| 3 | Move the Win32 harness onto the model | `Kolvir.Backend.Win32` from `WinFormsApp3/Native/*`; `Program.cs` shrinks to section 2 | Windows harness behaves identically; window resize, DPI, context menus and text input unchanged; message/file dialogs and the menu bar work |
| 4 | Move the AppKit harness onto the model | `Kolvir.Backend.AppKit` from `MacHarness/*`; `MacHarness.csproj` -> `net10.0-macos` app project | Mac build + headless render pass on `ssh mac`; no clipping, no memory regression; dialogs and the app menu bar work |
| 5 | Move the GTK harness onto the model | `Kolvir.Backend.Gtk4` from `GtkHarness/*` | GTK harness behaves identically; dialogs and the menu bar work |
| 6 | Replace the three harnesses with one multi-TFM app | section 6.1 project file; delete `WinFormsApp3`, `GtkHarness`, `MacHarness` | One project builds on all three platforms; `dotnet publish` AOT succeeds per OS |

Step 1 is interfaces only, with one concession: the backend contract is written in terms of
`Application` and `Window`, and C# has no forward declarations, so those two ship as empty
`partial` classes. Step 2 fills them in additively rather than replacing them. `IClipboard`,
`ISystemTheme` and `IContextMenuPresenter` already exist under `Core/` and `Menus/` and are
deliberately left where they are; they move into `Platform/` when the backends that implement them
land, not before.

Steps 1-6 are v1, and v1 includes dialogs and the menu bar (D12, D13): they land inside steps 3-5,
alongside the window each backend is already building, rather than as a follow-up release.

Step 2 was the risky one: it is the only step that touches the painting path, and it had to produce
the same pixels. It did - the sample render is byte-identical on all three platforms (Windows 89,937
bytes, macOS 156,205, Linux 116,049, each matching its own pre-step-2 baseline; PNG bytes are not
comparable across platforms).

### Step 2 notes

Three deviations from the sketches above, all deliberate:

- **`Closing` uses `CancelEventArgs`.** `EventHandler<CancelEventArgs>`, not a custom type, so the
  handler signature matches WinForms and needs no using-directive archaeology.
- **`ShowDialog` returns `DialogResult` and the window has a `DialogResult` property** defaulting
  to `Cancel`, so an early-return path cannot be mistaken for `OK`.
- **`Window.ScaleChanged` re-runs `PerformLayout()` and `Invalidate()` before raising the event**,
  because a scale change invalidates every cached measurement in the tree.

The headless backend deliberately registers no `ISystemTheme`. With no display there is no
system appearance to report, so `Theme` keeps its default and a headless render never depends on
the machine it runs on. That is also why the Linux render is now byte-identical with and without
`DISPLAY` set: after the `--render` fix in section 6.2 the headless path never touches GTK.

### Step 3 notes

Step 3 was split in two. **3a** moves the Win32 harness onto the model with no new features; **3b**
adds `Win32DialogService` and the menu bar. What follows covers 3a.

`Kolvir.Backend.Win32` is a new `net10.0-windows` project holding everything that used to live in
`WinFormsApp3/Native/`. `HarnessWindow.cs` split into `Win32WindowBackend` (the `HWND`, the message
loop callbacks and the Skia surface) and `Win32ApplicationBackend` (the message loop, the `Invoke`
queue, the nested modal loop and service registration). `Program.cs` shrank to the section 2 shape, and
`DemoUi`/`Form1`/`Surface`/`WinFormsClipboard` are gone: the harness is no longer a WinForms
application at all.

The render stayed byte-identical (89,937 bytes dark, 89,199 light), which took one non-obvious fix:
`DemoUi.RenderToPng` builds a `HeadlessApplicationBackend`, which registers no `ISystemTheme`,
so on a dark-mode machine the palette came out light. `Win32ApplicationBackend` therefore exposes its
`SystemTheme` and the `--render` branch hands it to the render path. The alternative - letting the
render path sniff the OS itself - would have put platform code back in the demo.

Four behaviours changed on purpose:

- **`UpdateHostSize()` now asks the host, not its own field.** The old version skipped the update when
  the new size matched `_clientSize`, and `_clientSize` *always* matched: `Window.ClientSize`
  assigns through the backend setter before the `HWND` exists, and that setter stores the value and
  returns early. So the very first `UpdateHostSize()` no-opped, `_host.ClientSize` stayed 0x0, and
  the control tree was never laid out - a blank window. The host is the authority on whether it has
  been told; the field is not.
- **The caret blink timer moved, and later moved back.** The Win32 harness's own `WM_TIMER` went
  away in step 3 in favour of one application-wide tick. It came back as a timer the caret owns
  (section 4.5) - `Caret`, which the text box builds and positions - because the shared tick ran
  whether or not anything wanted it and quantised the blink to the tick's interval.
- **`WM_CLOSE` raises `CloseRequested` and returns 0** instead of calling `DestroyWindow`. Closing is
  now a decision the model makes (D7's shutdown modes), so the backend may not act on it alone.
- **`Win32MenuWindow` uses a per-window class name** (`Kolvir.Window.N`). `UnregisterClassW` on a
  shared name would break every other window still using it.

Two lessons for anyone writing visual tests against this thing, both learned the hard way:

- **A DPI-unaware capture host lies about size.** This machine runs at 200% scaling. `GetClientRect`
  from a DPI-unaware process reported the 1280x760 window as 1280x760 *device* pixels, so a
  `CopyFromScreen` at the virtualized origin grabbed a half-scale slice of the wrong place. Call
  `SetThreadDpiAwarenessContext(-4)` before measuring anything.
- **`PrintWindow` with `PW_CLIENTONLY` can return a stale frame.** It is the fast way to capture a
  window and it works often enough to be convincing, but after typing or dismissing a popup it
  returned the previous frame and made working features look broken. `CopyFromScreen` costs more and
  tells the truth.

Verified live in 3a: paint, resize, maximise/restore/minimise, hover, click, text entry, caret blink,
clipboard copy and paste, dark title bar, `WS_THICKFRAME` removal for a non-resizable window, and both
context-menu presentations (the Skia popup and `TrackPopupMenuEx`). Not verified: DPI changes across
monitors, which needs a second monitor.

**3b** adds `Win32DialogService` (section 9) and the demo strip that exercises it. Notes:

- **Source-generated COM, not `[ComImport]`.** NativeAOT trims built-in COM interop away, so the
  `IFileDialog` declarations are `[GeneratedComInterface]` (`Win32ComInterfaces.cs`). The cost is
  `<AllowUnsafeBlocks>` in `Kolvir.Backend.Win32`, because the generated marshallers work in pointers
  (`ComInterfaceMarshaller<IFileDialog>.ConvertToManaged((void*)unknown)`).
- **`SetFileTypes` cannot express "an array of structs that each hold two strings".** `COMDLG_FILTERSPEC`
  is `{ LPCWSTR name; LPCWSTR spec; }`, so `ComDlgFilterSpec` holds raw `IntPtr`s allocated with
  `Marshal.StringToHGlobalUni` and freed after the call; multiple patterns in one filter are joined
  with `;`, which is what the dialog expects anyway.
- **`FOS_PICKFOLDERS` is incompatible with the file-only flags.** It is applied on its own; combining
  it with `FOS_FILEMUSTEXIST` rejects every folder.
- **Control code needs its window to parent a dialog.** `UiHost` gained `Window` (assigned by
  `Window`) and `Control` gained `Window`, so `control.Window?.Application.Dialogs` reaches
  the service from anywhere in a control tree without threading a parameter through the layout code.
- **`FinalReleaseComObject` is not for source-generated wrappers, and catching it is not enough.**
  What `ComInterfaceMarshaller` hands back is a `System.Runtime.InteropServices.Marshalling.ComObject`:
  no RCW bookkeeping, and no `IDisposable` either. `Marshal.FinalReleaseComObject` throws
  `ArgumentException` for it on CoreCLR and **`NotSupportedException` under NativeAOT**, and
  `PlatformNotSupportedException` derives from the latter, so a `when` filter naming the CoreCLR
  exceptions lets the AOT one escape the `finally` and end the process - which is exactly what
  cancelling a file dialog did in an AOT build.
- **`FinalRelease` only releases a *unique* wrapper.** It is documented to do nothing unless the
  `ComObject` was created with `CreateObjectFlags.UniqueInstance`, and
  `ComInterfaceMarshaller<T>.ConvertToManaged` passes only `Unwrap` - so the wrapper it returns is
  cached and shared, `FinalRelease` on it is a no-op, and the reference goes at finalization instead.
  The dialogs wrap through `UniqueComInterfaceMarshaller<T>`, one wrapper per reference they own, and
  `Release` then really releases - on CoreCLR and under NativeAOT alike. That is also why
  `IFileDialog::GetResult` is declared with an `IntPtr` out parameter rather than `IShellItem`: the
  caller has to pick the marshaller for the reference it was handed.

Verified end to end on Windows: message box (`YesNoCancel`, default `Yes` -> `Yes`), open
(`C:\Windows\win.ini`, honouring `InitialDirectory`), save (`%TEMP%\probe-save.txt`), folder
(`C:\Windows`), and cancel returning `null` for both the message box and the folder picker.

Two more lessons, this time for anyone automating a native dialog:

- **Never `SendKeys` an absolute path into a folder picker.** The keystrokes go to the *rename* field,
  not the location bar, and Windows answers with "A file name can't contain any of the following
  characters: \ / : * ? \" < > |". The open and save dialogs do accept a path in their file-name box;
  the folder picker does not.
- **A `#32770` folder picker has no Win32 `Button` children.** Its chrome is DirectUI, so `GetDlgItem`
  plus `BM_CLICK` finds a control that is not the accept button and silently does nothing - which reads
  as "the dialog was cancelled" if you then close it. `WM_COMMAND` with `IDOK` is what actually accepts.

The sample grew a **Dialogs** strip in 3b, so the design client size moved from 1280x760 to **1280x820**
(minimum 820x716) to keep the card table the same height. That makes the step 2 baselines obsolete.
Re-captured at 1280x820 (PNG bytes are still not comparable across platforms, only against the same
platform's own previous run):

| Platform | Dark | Light |
|---|---|---|
| Windows | 93,727 | 92,945 |
| macOS | 163,795 | 164,747 |
| Linux | 122,364 | 123,501 |

### Step 4 notes

`Kolvir.Backend.AppKit` is a new `net10.0-macos` project holding the seven `MacHarness/*.cs` files
under new names: `MacUiView` -> `AppKitSkiaView`, `MacKeyMap` -> `AppKitKeyMap`, `MacClipboard` ->
`AppKitClipboard`, `MacContextMenuPresenter` -> `AppKitContextMenuPresenter`, `MacSystemTheme` ->
`AppKitSystemTheme`, `MacMenuBar` -> `AppKitMenuBar`, and `MacAppDelegate` split between
`AppKitApplicationBackend` (the `NSApplication`, the run loop, the process-wide menu bar, the services)
and `AppKitWindowBackend` (the `NSWindow`, its delegate and the view). `AppKitDialogService` is new.
`MacHarness` is now a thin app project - "pick a backend, describe a window, run" - with no
`SkiaSharp.NativeAssets.macOS` of its own, because the backend brings SkiaSharp with it.

The render stayed byte-identical: **163,795** bytes dark and **164,747** light, the same as the
recorded baseline, which is the strongest evidence that moving the code changed nothing about what is
painted. The drawing buffer logic came across untouched, so the buffer-growth behaviour (and with it
the memory profile of a live resize) is unchanged too.

Six AppKit behaviours cost real time, all of them undocumented in the bindings and none of them
discoverable by reading the code:

- **`NSWindowDelegate` overrides have no `Window` prefix.** The .NET names are `DidBecomeKey`,
  `DidResignKey`, `DidResize`, `DidChangeBackingProperties`, `DidMiniaturize`, `DidDeminiaturize`,
  `DidEndLiveResize` and `WillClose`, and the close veto is `WindowShouldClose(NSObject)` - not
  `ShouldClose(NSWindow)`, which does not exist. Every one of them compiled fine before the override
  was corrected; the compiler only complains once the base name is wrong, and a plausible-looking
  wrong name is silently a *new* method.
- **`-stop:` does not end the run loop.** It clears a flag that `-run` checks between events, and the
  loop is parked inside the run-loop source waiting for an event, so the flag is never read again.
  `Application.Exit` therefore looked like it worked and the process stayed alive until it was
  killed. The fix is to post an empty `NSEventType.ApplicationDefined` event immediately afterwards,
  which is what `WakeUp()` does. Deferring the call with `BeginInvokeOnMainThread` does not help: the
  deferral runs, and the loop is still parked.
- **`Stop(null)` throws.** The binding rejects a null sender; pass the `NSApplication` itself.
- **`NSTimer.CreateTimer` is one-shot and unscheduled.** The poll timer fired exactly once, which
  looked like the loop had died. `CreateRepeatingTimer` plus
  `NSRunLoop.Main.AddTimer(timer, NSRunLoopMode.Common)` is what keeps queued work and the caret
  blinking during a modal dialog or a live resize.
- **`new NSAppearance(name, bundle)` is not `+appearanceNamed:`.** It maps to
  `initWithAppearanceNamed:bundle:`, which looks for an appearance resource *inside a bundle* and
  returns nil for a system appearance name, so the binding threw the first time the palette was
  flipped from the menu. `NSAppearance.GetAppearance(NSAppearance.NameDarkAqua)` is the factory that
  takes a system name.
- **`NSApplication.Activate()` is a no-op unless the application is already frontmost.** A window
  shown by a background process never became active. `NSRunningApplication.CurrentApplication.Activate(
  ActivateIgnoringOtherWindows)` is the API that still brings one forward, which is the AppKit
  equivalent of the `SetForegroundWindow` the Win32 backend calls.

Two smaller ones: `ApplicationShouldTerminate` returns `NSApplicationTerminateReply`, and the
parameterless `NSOpenPanel`/`NSSavePanel` constructors are obsolete from 10.15 - the
`NSOpenPanel.OpenPanel` / `NSSavePanel.SavePanel` factory properties are the replacements, with the
configuration properties set afterwards.

`osascript -e 'tell application "MacHarness" to quit'` reports *"User canceled. (-128)"* even though
the quit works. That is correct: the backend answers `ApplicationShouldTerminate` with `Cancel` on
purpose, because the model owns shutdown (D7), so AppKit's own termination is declined and the loop
is ended by `Application.Exit` instead.

Verification is limited by the machine: `screencapture` fails over `ssh` (no Screen Recording
permission) and `osascript` UI scripting is refused (no assistive access), so nothing on screen can be
driven or captured from here. What could be checked was checked by a scripted run of the real window
over the live `NSApplication` loop, driving the model from the main thread through `BeginInvoke`:

- resize 1280x820 -> 1000x760 raises `ClientSizeChanged`, repaints at the new size, and the control
  tree is laid out against it on the next frame (the host resizes during the draw, which is by
  design and matches the Win32 backend);
- a palette change repaints and reapplies the window chrome without throwing;
- `ShowDialog` nests the run loop, returns after the modal window closes itself, and leaves the main
  window open and painted;
- `Exit(7)` closes the window and `Run()` returns 7; quitting through the application menu, via
  `osascript`, exits with code 0 and no stderr output.

Not verified from an `ssh` session, and checked by hand instead: drag-resize and the live-resize
paint path, the View menu's Dark/Light items, context menus, text entry and caret blink, and the four
dialogs (`NSAlert` and the three panels). All of them work. Activation is the one thing that could
only be exercised that way - an `ssh` session can create and paint windows but never becomes the
active application - and the interactive run shows it does: the window takes focus and its menus
respond.

### Step 5 notes

`Kolvir.Backend.Gtk4` is a new `net10.0` project holding the five `GtkHarness/*.cs` files under new
names: `GtkUiSurface` -> `Gtk4SkiaView`, `GtkKeyMap` -> `Gtk4KeyMap`, `GtkClipboard` ->
`Gtk4Clipboard`, `GtkContextMenuPresenter` -> `Gtk4ContextMenuPresenter`, `GtkSystemTheme` ->
`Gtk4SystemTheme`. `Gtk4MenuBar` and `Gtk4MenuItemWidget` are the per-window menu strip that used to
be built inside the harness, and `Gtk4ApplicationBackend`, `Gtk4WindowBackend` and
`Gtk4DialogService` are new. `GtkHarness` is now a thin app project - "pick a backend, describe a
window, run" - with no `GirCore.Gtk-4.0` of its own, because the backend brings it in transitively.

The render stayed byte-identical: **122,364** bytes dark and **123,501** light, the same as the
recorded baseline. Windows (93,727 / 92,945) and macOS (163,795 / 164,747) were re-rendered too and
are unchanged, which is expected - nothing outside `GtkHarness/` and the new project was touched.

GTK4 is the platform where the model's shape fought the toolkit hardest. Everything below compiled
fine and then misbehaved at run time:

- **A window cannot be created before `GApplication::startup`.** The model calls `Window.Show()`
  before `Application.Run()`, so `Gtk4WindowBackend.Show` only *records* the intent
  (`_presentPending`, the owner) and returns; the `Gtk.ApplicationWindow` is created and presented
  from the `activate` signal. Doing it the other way round still produced a window, but on stderr:
  *"New application windows must be added after the GApplication::startup signal has been emitted"*.
- **`Gtk.Application` must be held for the whole run.** GTK quits when the last window is destroyed,
  which silently overrides `ShutdownMode.OnExplicitExit`. `Run()` calls `Hold()` and
  `Shutdown()` calls `Release()`, so the application outlives its windows and the shutdown mode
  decides when the process ends.
- **GTK has no run-loop modes and no stop flag.** Modal windows use a nested `GLib.MainLoop`
  registered through `EnterModal`/`ExitModal` - the same shape as an AppKit modal session - and
  `Quit()` has to end the nested loops *before* the application, or `Run()` never returns. Queued
  `Invoke` work drains from `GLib.Functions.IdleAdd`, and a 250 ms `GLib.Functions.TimeoutAdd` keeps
  queued work - including control timers - running inside a modal loop or a dialog pump.
- **`Gtk.Window.OnCloseRequest` returning `true` vetoes destruction.** That is how the model's
  cancellable `Closing` gets to run; the backend raises `CloseRequested` and lets the model decide.
- **GTK4 removed `gtk_window_set_position`.** `Window.Location` is recorded and ignored, and
  window placement is left to the compositor. `TopMost` and `MaximumClientSize` are likewise stored
  only, because the toolkit offers nothing to apply them with. This is the one place the GTK4
  backend is less capable than the other two, and the XML docs say so where a caller would look.
- **`gtk_window_set_transient_for` is the whole of ownership on GTK4.** The backend applies it when
  `Owner` changes, including clearing it, but the window manager decides what it means: on X11 an
  owned window is stacked above its owner, on Wayland it is only a hint. The close cascade does not
  depend on it - the model closes owned windows itself, on every platform.
- **A monitor has no work area in GTK.** `GetScreens()` reports the full monitor geometry as the work
  area, so a maximized window may sit under a panel.
- **`Gtk.Module.Initialize()` calls `exit(1)` when there is no display.** That is fine for the live
  harness but it means `--render` must never reach a GTK type - it is handled before anything else in
  `Program.cs`, and it paints through the headless backend, so it works over `ssh` with
  `env -u DISPLAY`.
- **Painting goes through Cairo's pixel buffer.** The `Gtk.DrawingArea`'s Cairo surface is
  `Cairo.Format.Argb32`, which is byte-for-byte `SKColorType.Bgra8888` with `SKAlphaType.Premul`, so
  the `SKSurface` is created over the same memory rather than copying a bitmap in and out. The Cairo
  context is flushed before Skia draws and the widget marked dirty after.
- **Two binding details with no compile-time warning.** `Gio.ListStore.New()` needs an explicit type
  argument (`New<Gtk.FileFilter>()`) or the filter list is rejected at run time, and the GTK4 file
  dialog's tasks are `Task<Gio.File?>`, not `Task<Gio.File>`, because cancelling completes them with
  null.

Verified live on an Ubuntu 24 X server (`DISPLAY=:10`): the window appears at 2560x1520 for a
1280x760 logical client size (HiDPI 2x), is painted rather than blank - a screen capture shows 9,158
distinct colours, the light backgrounds, the accent blue and the demo's orange - and stderr carries
nothing but two harmless `libEGL` DRI3 warnings. Drag-resize, DPI, cursor shapes, context menus, the
menu bar, keyboard input, caret blinking and the four dialogs were exercised by hand on the same
session.

### Step 6 notes

`Kolvir.Demo.App` replaces `WinFormsApp3`, `GtkHarness` and `MacHarness`. It is one project with one
`Program.cs`, and it builds a different target framework on each OS:

```xml
<TargetFramework Condition="$([MSBuild]::IsOSPlatform('windows'))">net10.0-windows</TargetFramework>
<TargetFramework Condition="$([MSBuild]::IsOSPlatform('osx'))">net10.0-macos</TargetFramework>
<TargetFramework Condition="$([MSBuild]::IsOSPlatform('linux'))">net10.0</TargetFramework>
```

Three things follow from that, and each was load-bearing rather than cosmetic:

- **`net10.0-macos` must never be evaluated on Windows or Linux.** It pulls the macOS workload and
  Xcode; a `TargetFrameworks` list containing it makes restore fail on a machine that will never run
  the macOS build. Selecting one framework per OS keeps the outer build single-TFM.
- **A portable `net10.0` build on a Mac would compile the wrong branch.** `WINDOWS` and `MACOS` are
  both undefined there, so `Program.cs` would fall through to the GTK code and link
  `Kolvir.Backend.Gtk4`. One framework per OS keeps the `#if` blocks honest instead of relying on
  the developer to remember a `-f` switch.
- **The solution can therefore list the app unconditionally.** `Kolvir.slnx` lists every project,
  including the macOS-only backend, and `Kolvir.Demo.App` resolves to a different TFM on each
  machine - which is what makes one project build on all three rather than three projects that
  have to be kept in step.

`AssemblyName` is `KolvirDemoApp`, not `KolvirDemo`: the macOS SDK names the `.app` bundle after the
assembly, and the name was chosen when the sample control tree was a separate `KolvirDemo` library
that would have collided with it. That library has since been folded into `Kolvir.Demo.App`, but the
name stays because `Info.plist`, `app.manifest` and `MACOS-TESTRUN.md` all name it.
`Info.plist` uses `CFBundleExecutable` `KolvirDemoApp` and `CFBundleIdentifier` `dev.kolvir.demo`,
and `app.manifest` keeps the PerMonitorV2 DPI declaration that used to live in `WinFormsApp3`.

The three harnesses did not agree on the design client size and the difference is real, not drift.
Windows and macOS use **1280x820** (minimum 820x716); GTK uses **1280x760** (minimum 820x660) because
GTK has no global menu bar, so the backend packs the menu strip inside the client area and the window
needs those 60 points back. Both figures are in `Program.cs` next to the reasoning.

Ordering in `Main` is unchanged from step 5 and still matters. `--render` is handled first and paints
through the headless backend, so it never touches GTK; only the live GTK path calls
`Gtk.Module.Initialize()`, and it does so *before* options are parsed because
`Gtk4SystemTheme.PreferredFontFamily()` reads `Gtk.Settings`. On Windows the render path has no
`Application` to install `ISystemTheme`, so `ApplyAppearanceOverride` assigns
`Win32ApplicationBackend().SystemTheme` to `SystemTheme.Current` directly; macOS instead takes the
static `AppKitSystemTheme.PreferredFontFamily()`, which needs no application object.

Verified after the move:

- Solution build on Windows: **0 errors**, and the only warning in the whole solution is the
  pre-existing `GirCore1007` on `Gtk4DialogService.cs` (obsolete `AlertDialog` constructor).
- `dotnet build ../src/demo/Kolvir.Demo.App/Kolvir.Demo.App.csproj -c Debug -r osx-arm64
  -p:ValidateXcodeVersion=false` on `ssh mac`: **0 warnings, 0 errors**.
- All four render baselines are byte-identical to their recorded values: Windows 93,727 dark /
  92,945 light, macOS 163,795 / 164,747, Linux 122,364 / 123,501.
- The macOS bundle launches (`open KolvirDemoApp.app`) and reports a 1280x852 window - the 820-point
  client plus the 32-point title bar - under bundle id `dev.kolvir.demo`.
- `dotnet publish -p:PublishProfile=FolderProfile` from a `vcvars64` prompt emits exactly two files:
  `KolvirDemoApp.exe` (8,839,168 bytes, of which 5,452,785 is the embedded gzip of
  `libSkiaSharp.dll`) and `KolvirDemoApp.pdb`. No `libSkiaSharp.dll` is published. Running the
  executable from that directory renders 93,727 / 92,945 bytes - the baselines again, which is the
  proof that `SkiaNativeLoader` extracted and loaded the embedded native library - and launching it
  normally opens a live window titled `Kolvir - Win32` with a 38 MB working set.

`GtkHarness` also held two zero-byte files, `GtkBackend.cs` and `Canvas.cs`, left behind by an
earlier rename and referenced by nothing; they went with the rest of the directory.

One packaging fix came out of the move: `Properties/PublishProfiles/FolderProfile.pubxml` is ignored
by `.gitignore`'s `*.pubxml` rule, so the profile the guide has always pointed at was never actually
in the repository and a fresh clone published without AOT. It is now tracked (`git add -f`) because it
is a project-level build recipe, not per-user publish settings.

### `UnhandledException` notes

The one Tier 1 row that had no implementation after step 6. The rule it implements is in section 4.1.1; the
choices worth recording are these:

- **`Handled` defaults to false.** WinForms' `Application.ThreadException` swallows by default, which
  is why so many WinForms apps "recover" from a fault into a corrupt UI. Opting in to survival makes
  the unsafe case the one that needs code.
- **`Application.HandleNativeBoundary` is static, and the instance method behind it is private.**
  A backend has to be able to report a fault when no application exists - `--render` drives a bare
  `UiHost` - and in that case it rethrows to its caller. Making the entry point static means the
  backends need no null check and no special access to the core assembly.
- **`UiHost` and `Window` are guarded in the core, not per backend.** `ProcessMouseMove`,
  `ProcessMouseDown`, `ProcessMouseUp`, `ProcessMouseLeave`, `ProcessContextMenu`, `ProcessKeyDown`,
  `ProcessKeyUp`, `ProcessTextInput`, `Paint` and the `Window.OnBackend*` handlers
  are the funnels every platform's native callback goes through, so one guard per funnel covers
  Windows, macOS and Linux at once. Only the Win32 `WindowProc` needed a backend-local guard, because
  it sees messages that never reach the host.
- **A throwing handler cannot displace the original fault.** Handlers are invoked one at a time from
  `GetInvocationList()`, so one that throws neither stops the ones after it nor becomes the exception
  `Run()` rethrows; it is only used if nothing else was recorded.
- **A fault is never reported as success.** `Exiting` can still set the exit code, but if a fault was
  recorded and `Exiting` left it at 0, it becomes 1.

Verified with a throwaway headless harness (19 assertions, since deleted): a fault in `Startup` rethrows
with exit code 1 and still runs `Exiting`; the same fault with `Handled = true` returns 0; a fault in
`BeginInvoke` work and in `Exiting` both rethrow; a synchronous `Invoke` fault reaches its waiting
caller and is *not* reported; a throwing handler leaves the original exception intact and does not stop
the next handler; a standalone `UiHost.Paint` still throws to its caller; and a control that throws
in `OnMouseDown` is reported through the application.

The change is pixel-neutral on all three platforms. Windows stayed at 93,727 / 92,945 bytes; Linux at
122,364 / 123,501 and macOS at 163,795 / 164,747 - all rendered at 1280x820, which is the size those
baselines have always been measured at (see the step 3 table). Because the Linux figure is easy to
confuse with the GTK app's own 1280x760 design size - which renders 103,515 / 104,451 - the Linux
check was made twice: once on the modified tree and once on a `git archive` export of `HEAD`, and the
two were md5-identical. The Linux build reported 1 warning and 0 errors, the macOS build 0 warnings and
0 errors.

---

## 12. Decision status

| # | Decision | Status | Notes |
|---|---|---|---|
| D1 | Type names `Application` / `Window` | **Settled** | Confirmed. Supporting types follow the same `Kolvir` + noun rule; `UiHost` keeps its name. |
| D2 | Backend as separate projects | **Settled** | Confirmed. Folders would put `net10.0-macos` code in a `net10.0` assembly, which cannot compile, and one multi-TFM backend project would force the macOS workload onto Linux machines (section 6). |
| D3 | `#if` selection, no reflection | **Settled** | Confirmed. Reflection discovery breaks under trimming/AOT; the explicit factory is four lines and always visible in the call stack. |
| D4 | Application owns a service container; statics become fallbacks | **Settled** | Confirmed. Six call sites, not every control (section 5.9). |
| D7 | Three shutdown modes, `OnLastWindowClose` default | **Settled** | Confirmed. `OnExplicitShutdown` as the default would surprise Windows and Linux users; macOS opts into it explicitly when it wants to outlive its windows (section 4.7). |
| D8 | Headless as a real backend | **Settled** | Confirmed. Otherwise `--render` stays duplicated three times and untestable. It also makes migration step 2 the safe one, because the model is exercised end to end with no window server (section 11). |
| D9 | One TFM per OS via `IsOSPlatform` | **Settled** | Confirmed. A multi-TFM list would make a Windows restore pull the macOS workload and fail without Xcode (section 6.1). |
| D10 | Multi-window, with `MainWindow` optional | **Settled** | Confirmed. No platform requires a main window; each needs a keep-alive when there is none (section 4.6). |
| D11 | MEDI as the container, three lifetimes, `AddWindowScoped` | **Settled** | Confirmed by measurement: zero AOT warnings, +666 KB on a SkiaSharp binary, window scope closed by `AddWindowScoped` (section 5.2, section 5.4, section 5.9). |
| D12 | Dialogs in v1 | **Settled: v1** | Confirmed. Nested-loop support moves into the step-1 contract; the headless backend keeps the modal paths testable (section 9). |
| D13 | Menu bar in v1 | **Settled: v1** | Confirmed. macOS needs it for Cmd+Q, Cmd+W and Edit-menu clipboard shortcuts, not just polish; per-window on Windows and Linux (section 10). |

Every design decision is settled, and both scope questions are answered as v1 (D12, D13). Nothing in
this document is still open; what remains is implementation, sequenced by section 11.

One assumption is worth stating explicitly, because it is a design choice rather than a fact:

**`Window` is one type with a backend, not a partial type per platform.** D2 and D3 settle the
backend design and keep the model in `net10.0`; the partial-class design is what WinForms/WPF/Avalonia
do and gives each platform room to expose platform-only members (an `NSWindow` handle, an `HWND`).
Partial classes also make the headless backend awkward, since it would need its own partial file for
every platform type it deliberately does not have. The escape hatch that argument was reaching for is
`window.Backend` (section 4.3): a backend casts it to its own `IWindowBackend` and reaches `NSWindow` or
`HWND` without the model ever exposing a platform type.
