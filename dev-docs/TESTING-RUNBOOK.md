# Testing runbook

Status: the one page to read before running anything on a test host. Each host below was measured -
versions read from the machine, screenshot and input routes exercised - rather than inferred. When a
route stops working, work through this document before experimenting.

The suite that CI runs is not this: `DEVELOPER-GUIDE.md` ("Running the tests") has the local `dotnet test`
commands and the category filter, and `.github/workflows/tests.yml` is what the pull request runs. What a
test is allowed to depend on is the next section, and it applies to every suite in `tests/` rather than to
the machines below. This document's remaining sections are about the machines that have a **desktop**, where
a window can be seen, clicked and photographed.

## Deterministic tests

The rule: **a test must not depend on how fast the runner is.** A test that passes on an idle laptop and
fails on a busy CI runner is not a flake to retry, it is a bug in the test, and it is the kind of bug that
costs a session to diagnose because the failure looks like the code under test. This repository has paid for
it twice already: the spinner's and the marquee bar's frame floors were asserted by sampling the system clock
(#248), and a Win32 resource test compared processor time over two 1.5-second sleeps against a fixed
tolerance.

What that means in practice:

- **Drive time; do not wait for it.** Every time-dependent behaviour takes a `TimeProvider` - through
  `UndoClock.Current`, a control's own clock, or the `ITimerBackend` an application hands out, which a test
  replaces with one it fires by hand. A test installs `TestClock` from `tests/shared/Kolvir.TestSupport` (a
  project reference away from every suite) and calls `Advance`, so "after five seconds" is five seconds of
  the test's choosing.
- **No `Thread.Sleep`, no `Task.Delay`, no `Thread.SpinWait`.** If the code under test has to *do* something
  before the assertion, it has to be observable without waiting for it: a thread that has been joined is not
  alive, a callback the test raised synchronously has already run, a queue the fake recorded is readable. The
  answer to "wait until it has happened" is to make the test own the thing that happens, not to sleep.
- **No `DateTime.Now`, `DateTime.UtcNow`, `Environment.TickCount`, or `Stopwatch` in a condition.** A
  measurement is allowed when it is *printed* and nothing asserts on it - the working-surface rendering sample
  does that, and says so - but a threshold against a wall clock is a test that measures the machine.
- **`UndoClock.Current = TimeProvider.System` belongs in a cleanup, not a test.** Resetting the static clock is
  what stops one test's clock leaking into the next; installing the system clock anywhere else is exactly the
  dependency this section forbids.
- **A signalling wait is not a sleep.** `SemaphoreSlim.Wait(timeout)`, `ManualResetEventSlim.Wait(timeout)` and
  `SpinWait.SpinUntil(condition, timeout)` are allowed when the assertion is on the condition: the timeout is a
  hang guard, and a slow runner makes it wait longer rather than changing the result.

### When a test genuinely cannot be made deterministic

Some things are not the code's to decide: a GPU present path, a real compositor's pacing, the operating
system's accounting of a thread. Those tests are still worth having, and they are allowed - but they must
*state* it, with a marker comment on the line or in the comment block immediately above it:

```csharp
// wall-clock-exempt: the 250 ms bound below is a pump that stopped being serviced,
// not a slow machine - a serviced message costs microseconds.
long now = Stopwatch.GetTimestamp();
```

The reason is for the reader and the reviewer, not for a parser. If the reason is hard to write, that is the
sign the test should be made deterministic instead: prefer the observable state (a joined thread, a count that
did not move, a callback that did or did not run) over any duration.

### It is enforced, not just written down

`tests/core/Kolvir.Tests/Conventions/TestTimeRuleTests.cs` scans every `.cs` file under `tests/` for the
mechanisms above and fails with the file, the line and the pattern, unless the line carries a
`wall-clock-exempt:` reason. It runs as part of the core suite on all three CI legs, so the next person to
reach for `Thread.Sleep` gets a failing test that names their line rather than a flake six weeks later.

It cannot see everything, and the gap is deliberate: an assertion against a value a stopwatch measured three
lines earlier (`worst < 1500`) is not mechanically distinguishable from a domain value that happens to be
called `Elapsed`. That is why the marker is required on the *measurement* - reviewing the reason is where that
half of the rule lives.

When a new suite is added to `tests/`, it is scanned without being listed anywhere. Nothing needs registering.

## Pick a host

| Host | `ssh` alias | What it is | Use it for |
|---|---|---|---|
| Windows box | (this machine) | Windows 11 Pro, 200% scale | The default for Windows work: builds, the Win32 backend, driving the sample with real input, headless renders. |
| `linux` | `ssh linux` | Ubuntu 24.04, GNOME 46, **X11 with no compositor**, 50 Hz | The X11 baseline. Everything GTK4-related except Wayland-specific behaviour, and frame cadence only in the sense of "does it tick at all". |
| `linux2` | `ssh linux2` | Ubuntu 26.04, GNOME 50, **Wayland**, 60 Hz | Anything that has to be proven on Wayland, which is the mode a user on a current GNOME desktop gets - including any question about frame cadence. |
| `macvm` | `ssh macvm` | macOS 27.2 VM, arm64 | The canonical macOS host. A VM, so nothing of the user's is on it. |
| `mac` | `ssh mac` | macOS 27.0 Mac mini, arm64 | **Only after confirming with the user.** It is their real desktop. See below. |

### Use criteria

- **`mac` needs an explicit yes from the user before you touch it.** It is the user's own desktop, with
  their browser and their work on it. During this runbook's own probe, `osascript` clicking at an
  innocent-looking coordinate reached in and clicked the user's Safari window. Prefer `macvm` for
  everything interactive; use `mac` when the question is specifically about real hardware (graphics
  driver, a real display, the Dock on a physical machine) and say what you are about to do first.
  `screencapture` is read-only and is the one thing that is safe there, but it still captures whatever
  the user is looking at.
- `linux` is the cheap, fast host for X11 and for anything that does not care which display server is
  in play.
- `linux2` is the acceptance host for Wayland. If a change touches window chrome, focus, activation or
  anything GTK4 reports differently under Wayland, prove it here.
- **`linux` and `linux2` are not interchangeable for frame cadence.** `linux` runs no compositor, so
  GDK paces ticks from its own timer there; `linux2` ticks from Mutter's presentation clock. The same
  handler reads 91-105 Hz painted and 168-203 Hz idle on a 50 Hz panel on `linux`, and 59.7-60.0 Hz on
  a 60 Hz panel on `linux2`. Either host can answer "does it tick", "does it stop" and "was the handler
  called before the paint"; only `linux2` can answer what the cadence *is*. Each host's "Frame timing"
  section below has the numbers and the conditions.
- The Windows box is the machine the agent runs on, so `Stop-Process`, `dotnet` and the file system are
  local and immediate. It is also a shared desktop: launching a window puts it on the user's screen.

## The Windows box

| | |
|---|---|
| OS | Windows 11 Pro, build 26300 (`Microsoft Windows NT 10.0.26300.0`) |
| CPU | 13th Gen Intel Core i9-13900K |
| Display | **3840 x 2160 physical**, 200% scale (system DPI 192) - a logical desktop of 1920 x 1080, delivered by an RDP virtual display, at **32 Hz** (the only mode the adapter reports; see "Frame timing") |
| Shell | Windows PowerShell 5.1 |
| .NET SDK | 10.0.403, including the `macos` and `maui` workloads |

The scale factor is the trap, and it bites twice. A DPI-unaware process is lied to about the whole
desktop, not just about coordinates: it is told the screen is 1920 x 1080 and its captures come back as
the **top-left quarter** of the real 3840 x 2160 display, which looks like a complete desktop and is not.
`[System.Windows.Forms.Screen]::AllScreens` reports the lie; `GetSystemMetrics(SM_CXSCREEN)` in an aware
process reports 3840.

Anything that clicks, measures or captures has to call

```powershell
Add-Type -Namespace Native -Name Dpi -MemberDefinition @'
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
'@
[Native.Dpi]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null   # PerMonitorAwareV2
```

before the first `user32` call, and then use **physical** pixels everywhere: 3840 x 2160 of them. The
same lie reaches `GetDpiForMonitor`: in an unaware process it answers 96 DPI for this 192 DPI
display, and the same call after the line above answers 192. The
same `Add-Type` trick gives you the rest: `GetWindowRect`, `ClientToScreen`, `SetCursorPos`,
`mouse_event`, `SetWindowPos`.

### Build and run

```powershell
dotnet build Kolvir.slnx -v q --nologo            # everything, all target frameworks
dotnet build src/demo/Kolvir.Demo.App\Kolvir.Demo.App.csproj # just the sample
```

The solution builds every framework of every feature package, so it needs the `macos` workload. It is
installed here; on a machine without it, build the specific project instead.

```powershell
$exe = "src/demo/Kolvir.Demo.App\bin\Debug\net10.0-windows\KolvirDemoApp.exe"
Start-Process -FilePath $exe -PassThru | ForEach-Object { $_.Id }   # remember the pid
```

The window title is `Kolvir - Win32` and its class name is `Kolvir.Window.1`.

Do not find it through `Process.MainWindowHandle`. That property is a guess about which of the
process's windows the user is looking at, the guess is not always there to be read - it answers `0x0`
at the moment of launch, and it has answered `0x0` with the window on screen - and a zero handle
fails silently: `ShowWindow(SW_MINIMIZE)` on `0x0` does nothing and reports nothing, so a test that
meant to minimise the window reads as a frame clock that did not stop. Enumerate the process's
top-level windows and match the class name, which is the only thing that identifies the window the
user sees:

```powershell
Add-Type -Namespace Native -Name Windows -MemberDefinition @'
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int maxLength);
'@
[uint32]$target = (Get-Process -Name KolvirDemoApp).Id
$script:hwnd = [IntPtr]::Zero
[Native.Windows]::EnumWindows({
    param([IntPtr]$h, [IntPtr]$l)
    [uint32]$owner = 0
    [Native.Windows]::GetWindowThreadProcessId($h, [ref]$owner) | Out-Null
    if ($owner -eq $target) {
        $class = New-Object System.Text.StringBuilder 256
        [Native.Windows]::GetClassName($h, $class, 256) | Out-Null
        if ($class.ToString() -eq 'Kolvir.Window.1') { $script:hwnd = $h }
    }
    return $true
}, [IntPtr]::Zero) | Out-Null
"0x{0:X}" -f [int64]$script:hwnd
```

That prints one handle. It is worth using the enumeration rather than the property even beyond the
silent failure: the process owns three top-level windows and two of them are invisible IME helpers
(`MSCTFIME UI`, `Default IME`), so "the process's window" is a choice someone has to make.

At 200% scale the sample opens around 2586 x 1711 physical, which fits the 3840 x 2160 display, so
nothing has to be moved on this host. The 59-item navigation list is longer than the visible list box
either way: scroll it (wheel, +/-120 a notch) rather than trying to see it all at once.

The window does have a minimum size - asking for 1900 x 1050 comes back about 1503 tall - so treat
`SetWindowPos` as a request:

```powershell
[Native.Pos]::SetWindowPos($hwnd, [IntPtr]::Zero, 10, 20, 1900, 1500, 0x0004)   # SWP_NOZORDER
```

`$hwnd` is the one the enumeration above printed.

### Frame timing

Anything that delivers or measures frames needs a handful of numbers about this host, and all of
them were measured here rather than inferred.

The display's current mode is **3840 x 2160 at 32 Hz**, and 32 Hz is the only frequency the adapter
offers - `EnumDisplaySettings` with `ENUM_CURRENT_SETTINGS` reports one mode and a sweep of every mode
index reports 32 for all of them. It is a rate below 60, which makes this host unusually useful: a
clock that follows the display and a clock ticking at 60 Hz are told apart here, where on a 60 Hz
display they would not be.

Read the mode with `EnumDisplaySettings` - it needs a `DEVMODE` struct whose layout up to
`dmDisplayFrequency` is exact, which is the same declaration the Win32 backend carries
(`src/backends/Kolvir.Backend.Win32/NativeMethods.cs:481-514`), so borrow it rather than retyping it.
Two calls with no struct at all answer the adjacent questions:

```powershell
Add-Type -Namespace Native -Name Dwm -MemberDefinition @'
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();
    [DllImport("dwmapi.dll")] public static extern int DwmIsCompositionEnabled(out bool enabled);
'@
$enabled = $false; [Native.Dwm]::DwmIsCompositionEnabled([ref]$enabled)   # True here

$sw = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt 120; $i++) { [Native.Dwm]::DwmFlush(); "{0:0.00}" -f $sw.Elapsed.TotalMilliseconds }
$sw.Stop()
```

`DwmFlush` paces itself to the compositor, so the gaps between those stamps are the desktop's frame
interval. The equivalent per-display wait is `D3DKMTWaitForVerticalBlankEvent` in `gdi32.dll`, opened
with `D3DKMTOpenAdapterFromGdiDisplayName` for `\\.\DISPLAY17` and driven with `hDevice = 0`,
`VidPnSourceId = 0`; both are present on this build.

| Measured here, 120 samples | Median | Min | Max | Implied rate |
|---|---|---|---|---|
| `DwmFlush`, composition on | 31.27 ms | 29.62 ms | 32.84 ms | 32.0 Hz |
| `D3DKMTWaitForVerticalBlankEvent` on `DISPLAY17` | 31.24 ms | 30.82 ms | 31.72 ms | 32.0 Hz |
| High-resolution waitable timer asked for 16.67 ms | 16.06 ms | 15.90 ms | 16.58 ms | 62.3 Hz |
| `Thread.Sleep(1)` | 14.91 ms | - | - | the 15.625 ms system period |

Two of those rows are traps. The **waitable timer** honours 60 Hz on a 32 Hz display, so a 60 Hz
timer here produces about twice the frames the screen can show and nothing about that is a bug in
the timer. And **`Sleep(1)` costing 14.9 ms** is the system timer period still being 15.625 ms, so
anything built on `Sleep`-class waits rounds 16.67 ms up to 31.25 ms - which is exactly what
`Win32TimerBackend`'s high-resolution path exists to avoid (`Win32TimerBackend.cs:60`).

What cannot be established from a session on this machine: whether the 32 Hz is a real vblank or the
RDP session's frame timer (both waits above agree with it, and nothing here separates them), how any
real panel behaves at 60, 120 or 144 Hz, and anything about a mixed-rate desktop - there is one
display, so a per-desktop clock and a per-display one are indistinguishable here. Say so rather than
generalising from these numbers.

#### The rate is not a property of the box

Two passes over the same wait, on the same adapter, disagree by a factor of three, and the
difference anyone has recorded is what the session was doing at the time:

| Pass | What the frame source delivered | Sampled |
|---|---|---|
| **no input desktop** - `OpenInputDesktop` failed, `SetCursorPos` returned `false` with Win32 error 203, `GetCursorPos` read `(0, 0)`, `GetForegroundWindow` was `0` | raw `DwmFlush` median **93.57 ms** (10.7 Hz); the manager, one window idle, delivered 21 frames in 2.00 s, mean **95.24 ms** | 120 `DwmFlush` samples, and 2 s of manager delivery |
| **input desktop** - `SetCursorPos(500, 400)` read back as `500,400`, a real foreground window | the manager delivered **192 frames in 6.000 s**, mean **31.25 ms** (32.0 Hz) - the mode the adapter reports | 6 s, one window, the frame path holding the clock and the fallback timer stopped |

The table above reads 31.27 ms for the same call, which agrees with the second row rather than the
first. The first row is what an unpresented session looks like.

Whether a session nobody is watching has its composition quieted is the most likely reading of that
pair, and it is **unproven**: nobody has run the probe with the session deliberately disconnected and
reconnected to watch the same call change, so what is recorded is two numbers with their conditions
and not a cause. Do not write the low figure as a property of the display, and do not write a
mechanism for it that this session's logs cannot show.

What a verifier should take from this: **the compositor's pass rate depends on what it is doing, so a
cadence measurement on this host is only meaningful with the session presented, and a rate three
times lower than the mode is a measurement artifact, not a platform defect.** Probe the input desktop
in the same script as the measurement - the probe and its four answers are under "Input, and the
sessions that cannot deliver it" below - and record which answer came back beside the number.

### Screenshots

```powershell
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap($w, $h)
$gfx = [System.Drawing.Graphics]::FromImage($bmp)
$gfx.CopyFromScreen($left, $top, 0, 0, (New-Object System.Drawing.Size($w, $h)))
$gfx.Dispose(); $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
```

In a DPI-aware process that captures exactly the rectangle asked for, in physical pixels - so ask for
the real desktop, 3840 x 2160, or for a window's `GetWindowRect`. Asking for 1920 x 1080 is not an
error and not a smaller screenshot: it is the top-left quarter, captured without complaint.

Three capture traps:

- **`PrintWindow` is not a screen capture.** On the Windows 11 taskbar it returns only the tray and the
  search box, because the task buttons live in a composition island that does not render into a DC.
  `CopyFromScreen` is different: it copies what the compositor is showing, so the taskbar - buttons,
  underlines and **badge overlay icons** - comes out correctly. A 90-pixel strip along the bottom of the
  4K display (y 2070-2160) with a running harness shows its button and the red count disc on top of it,
  which makes badges checkable by eye: crop about 200 px either side of the button and look.
- **A taskbar *flash* may not be photographable, though.** Take the burst anyway - 100-odd frames at
  ~100 ms across the moment the request is made, hashing each frame and saving only the changes - but do
  not conclude from a flat sequence that the flash did not happen. In one measured run over an RDP
  session (130 frames spanning `Urgent` being set while the window was away) the four distinct frames
  were all hover and relayout noise; the overlay icon and the button never brightened. Trust the API
  return value and the app's own readout for `Urgent`, and treat the pixels as a bonus.
- **A locked session has no error.** The capture simply returns a stale or black frame.

For a picture of a page without a window at all, use the sample's headless renderer, which needs no
desktop and no message loop:

```powershell
& $exe --render "$env:TEMP\page.png" 1400 900 --page 58 --dark
```

### Input, and the sessions that cannot deliver it

Injected input needs an **input desktop**. A session can be active, drawing normally, and not have
one: `quser` reports the session `Active` and the window is up while every call that touches input
refuses. Measured that way on this box:

| Call | Result |
|---|---|
| `OpenInputDesktop` | fails |
| `SetCursorPos(500, 400)` | `false`, Win32 error 203 |
| `GetCursorPos` | `(0, 0)` |
| `GetForegroundWindow` | `0` |

Probe the pointer before trusting anything that clicks or types - this moves the real cursor:

```powershell
Add-Type -Namespace Native -Name Input -MemberDefinition @'
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
'@ -ReferencedAssemblies System.Drawing
[Native.Input]::SetCursorPos(500, 400) | Out-Null
$point = New-Object System.Drawing.Point
[Native.Input]::GetCursorPos([ref]$point) | Out-Null
"{0},{1} foreground=0x{2:X}" -f $point.X, $point.Y, [int64][Native.Input]::GetForegroundWindow()
```

Reading `500,400` back means the session has an input desktop and the rest of this section works.
Reading `0,0`, or a foreground window of `0`, means it has none, and **real injected input cannot be
synthesised from this session** however the session is described: a click, a wheel turn, and the
`Win+Ctrl+D` that would put the window on another virtual desktop all have nowhere to go. Two checks
that depend on them are unreachable from such a session as this runbook is written - the "real input"
item in [FRAME-REQUESTS.md](FRAME-REQUESTS.md)'s hardware pass, and a cloak caused by that switch.
Their absence is not a pass.

What such a session can still exercise is the gate's other half, because cloaking is an attribute
rather than a keystroke. Set `DWMWA_CLOAK` (13) on a window the harness owns and read `DWMWA_CLOAKED`
(14) back:

```powershell
Add-Type -Namespace Native -Name Cloak -MemberDefinition @'
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
'@
$on = 1
[Native.Cloak]::DwmSetWindowAttribute($hwnd, 13, [ref]$on, 4) | Out-Null
$reason = 0
[Native.Cloak]::DwmGetWindowAttribute($hwnd, 14, [ref]$reason, 4) | Out-Null
$reason                                  # 1 = DWM_CLOAKED_APP
```

Measured here: `DWM_CLOAKED_APP` from the read-back and zero frames delivered for as long as it was
set, which is the manager's gate refusing a window the compositor says it is not painting. Only
`DWM_CLOAKED_SHELL` (value 2, what a virtual-desktop switch sets) is left unmeasured, and that one
needs the switch, so it needs an input desktop. Set the attribute from inside the harness that owns
the window: setting it on the demo's window from a shell was refused with `0x80070005`.

### Mouse and keyboard

None of this reaches a session without an input desktop; probe the pointer first, as above.

```powershell
[Native]::SetCursorPos($x, $y)                       # physical pixels
[Native]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # LEFTDOWN
[Native]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # LEFTUP
```

- **The wheel takes +/-120 per notch**, not +/-1: `mouse_event(0x0800, 0, 0, [uint32]4294967176, ...)` scrolls
  down one notch (that literal is -120 as a `uint32`; `0xFFFFFFFF` is rejected by PowerShell's binder).
- **`SetForegroundWindow` on another process's window usually does nothing.** A real click activates it
  and is delivered, which is what a test wants anyway.
- **Keyboard:** `[System.Windows.Forms.SendKeys]::SendWait("%{TAB}")`, `"{ENTER}"`, `"^a"`. The sample's
  status bar says "click a button, or Tab/Enter to drive the UI from the keyboard", so a page can be
  driven without the pointer.
- Coordinates come from a screenshot taken by **the same DPI-aware process**. Read them off the image,
  then click.

## `linux` (X11)

| | |
|---|---|
| OS | Ubuntu 24.04.5 LTS, kernel 7.0.0-42-generic |
| Desktop | GNOME Shell 46.0, **X11 with no compositor running**, `ubuntu-dock@ubuntu.com`, GTK 4.14.5 |
| Display | `:10.0`, one output `rdp0`, 3840 x 2160 at **50.00 Hz** (the only mode); the sample opens 2560 x 1520 at DPI 192 |
| .NET | 10.0.114 at `/usr/lib/dotnet` (`dotnet` is on `PATH`) |
| Installed | `xwd`, `ffmpeg`, `python3`, `libXtst.so.6` |
| Missing | `xdotool`, `xte`, `ydotool`, `wmctrl`, `scrot`, `import`, `gnome-screenshot` |

`DISPLAY` is **empty in a non-interactive ssh session**; every command that touches the display has to
start with `export DISPLAY=:10.0`.

**The SDK that `dotnet` resolves to on `PATH` (10.0.115 as this pass found it) cannot build this
head.** It fails in the VirtualDom source generator, which is pinned to Roslyn 5.9: `CS9057` (the
analyzer references a newer compiler than the SDK has) and then `CS0246` on `VButton`, because the
generator produced nothing. The 10.0.404 SDK installed at `~/dotnet-sdk` builds it clean, so put that
one first:

```sh
export PATH="$HOME/dotnet-sdk:$PATH"
dotnet --version   # 10.0.404
```

A runbook that cannot be followed is worse than no runbook, so treat a `CS9057` here as the wrong
`dotnet`, not as a defect in the tree.

### Build and run

```sh
cd ~/src/Kolvir
git fetch -q origin && git checkout -q -B <branch> origin/<branch>
dotnet build src/demo/Kolvir.Demo.App/Kolvir.Demo.App.csproj -v q --nologo
nohup ./src/demo/Kolvir.Demo.App/bin/Debug/net10.0/KolvirDemoApp > /tmp/demo.log 2>&1 &
xwininfo -root -tree | grep -i "kolvir -"       # handle + geometry, e.g. 0x3200004 2560x1520+28+98
```

Run the binary from a terminal you can see, or the demo's GTK warnings go to a log nobody reads - and
those warnings matter: `Gtk-CRITICAL ... assertion 'GTK_IS_WIDGET (widget)' failed` is a real defect, not
noise.

### Frame timing

This host is one to read a frame cadence from only with care, and it is the one that catches a clock
that is not the display's. The panel is a single output, `rdp0`, at **3840 x 2160 and 50.00 Hz**, and
that 50 Hz mode is the only one it reports. **No compositor is running** - GNOME Shell 46 is up under
X11, but nothing is compositing, so there is no presentation feedback for GDK to pace frames from and
it falls back to its own timer.

Measured with GTK 4.14.5, a handler registered through the frame request manager and invalidating once
per frame, three ten-second runs: 1054 ticks at a **9.49 ms** mean (105 Hz), 914 at **10.95 ms**
(91 Hz) and 1053 at **9.91 ms** (101 Hz). With the handler painting nothing, twelve seconds each:
2441 ticks at **4.92 ms** (203 Hz) and 2021 at **5.94 ms** (168 Hz). A handler that slept 8 ms read
763 ticks in ten seconds, 13.1 ms - so the slow-handler behaviour is visible here even though the rate
is not the panel's.

Those are GDK's fallback timer. A probe written to contain no Kolvir at all - PyGObject,
`Gtk.ApplicationWindow` plus `add_tick_callback` - read **6.95 ms** (144 Hz), and 8.01 ms (125 Hz) when
it queued a draw per tick. `GDK_DEBUG=frames` is the tell, and it is worth running before believing
any cadence number from this host:

```sh
GDK_DEBUG=frames ./src/demo/Kolvir.Demo.App/bin/Debug/net10.0/KolvirDemoApp 2>&1 | grep -m3 interval=
# interval=5.3 ... predicted=20.0 refresh_interval=20.0
```

`refresh_interval` is the panel's 20 ms, reported correctly; the ticks still arrive every ~5 ms.
Reporting the interval and honouring it are two different things on this host.

What this host answers cleanly, and did: a window minimised through the WM stops ticking (three ticks
in five seconds, resuming on restore with its registration intact); a frame is painted one for one
with a tick (914 to 914); a window with no handler registered produces no ticks at all; a
registration made before `Show` attaches when the drawing area appears; and a 200 ms glide landed
bit-exact at 206 ms against its timeline.

### Screenshots

```sh
export DISPLAY=:10.0
xwd -id 0x3200004 -silent | ffmpeg -y -loglevel error -i - /tmp/window.png   # one window
xwd -root -silent   | ffmpeg -y -loglevel error -i - /tmp/screen.png         # the whole screen
```

`xwd` needs the window **id**; `xwininfo -root -tree | grep -i kolvir` has it. Do not be surprised when
the image is bigger than the screen: the window's own size is what gets captured.

**The panel and the dock cannot be captured this way.** GNOME composites its own UI outside any X11
window, so `xwd -root` shows the wallpaper and the applications but not the dock, and
`gnome-screenshot` is not installed (on `linux2` it is, and it falls back to X11 and fails).

### Mouse and keyboard

No injection tool is installed, but `libXtst.so.6` is, so XTest through `ctypes` works with no
packages to install:

```sh
export DISPLAY=:10.0
python3 /tmp/xtest.py warp-click 125 499     # root coordinates, physical pixels
python3 /tmp/xtest.py click 5                # button 5 = one wheel notch down (4 = up)
python3 /tmp/xtest.py key Return             # by keysym name
```

Verified on this host: clicking the sample's navigation list switched the page. Coordinates are **root**
coordinates, which is the window's position from `xwininfo` plus an offset measured in the `xwd` capture
(both physical).

`/tmp/xtest.py` is this, and nothing needs installing to run it:

```python
#!/usr/bin/env python3
import ctypes, sys, time
x11 = ctypes.CDLL("libX11.so.6")
xtst = ctypes.CDLL("libXtst.so.6")
x11.XOpenDisplay.restype = ctypes.c_void_p
x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
x11.XStringToKeysym.restype = ctypes.c_ulong
x11.XKeysymToKeycode.restype = ctypes.c_ubyte

dpy = x11.XOpenDisplay(None)
if not dpy:
    sys.exit("cannot open the display; export DISPLAY=:10.0")

d = ctypes.c_void_p(dpy)
cmd = sys.argv[1]
if cmd == "warp-click":
    xtst.XTestFakeMotionEvent(d, -1, int(sys.argv[2]), int(sys.argv[3]), 0)
    x11.XFlush(d); time.sleep(0.15)
    xtst.XTestFakeButtonEvent(d, 1, True, 0); x11.XFlush(d); time.sleep(0.05)
    xtst.XTestFakeButtonEvent(d, 1, False, 0); x11.XFlush(d)
elif cmd == "click":                      # 1 left, 4 wheel up, 5 wheel down
    button = int(sys.argv[2]) if len(sys.argv) > 2 else 1
    xtst.XTestFakeButtonEvent(d, button, True, 0); x11.XFlush(d); time.sleep(0.05)
    xtst.XTestFakeButtonEvent(d, button, False, 0); x11.XFlush(d)
elif cmd == "key":
    code = x11.XKeysymToKeycode(d, x11.XStringToKeysym(sys.argv[2].encode()))
    xtst.XTestFakeKeyEvent(d, code, True, 0); x11.XFlush(d); time.sleep(0.03)
    xtst.XTestFakeKeyEvent(d, code, False, 0); x11.XFlush(d)
time.sleep(0.2)
```

Kill things **by pid**. `pkill -f <pattern>` matches its own command line over ssh and can take the ssh
session down with it.

## `linux2` (Wayland)

| | |
|---|---|
| OS | Ubuntu 26.04.1 LTS, kernel **7.0.0-43** (`7.0.0-42` is what an earlier pass recorded) |
| Desktop | GNOME Shell 50.1 / Mutter 50.1, **Wayland**, `ubuntu-dock@ubuntu.com`, GTK 4.22.4 |
| Display | 2560 x 1600 (`Virtual-1`) at **59.9866 Hz** |
| .NET | 10.0.114 at `/usr/lib/dotnet` |
| Installed | `ydotool` + `ydotoold`, `gnome-screenshot`, `python3`, `dbus-monitor` |
| Missing | `xdotool`, `grim`, `wmctrl` |

Every command needs the session's environment:

```sh
export XDG_RUNTIME_DIR=/run/user/1000
export WAYLAND_DISPLAY=wayland-0
export YDOTOOL_SOCKET=/run/user/1000/.ydotool_socket
```

### Build and run

Same as `linux`. Note that the sample is single-instance: launching it twice only activates the window
that is already open, so a "new build didn't change anything" is usually the old process still running.
Check `pgrep -f KolvirDemoApp` before believing a build.

### Frame timing

This is the host to read a cadence from. The panel is **2560 x 1600 at 59.9866 Hz**, and three
independent sources agree, which is what makes the numbers below worth more than the ones on `linux`.

```sh
gdbus call --session --dest org.gnome.Mutter.DisplayConfig \
  --object-path /org/gnome/Mutter/DisplayConfig \
  --method org.gnome.Mutter.DisplayConfig.GetCurrentState
# the current mode's refresh appears in the output as 59.986587
```

`Gdk.Monitor.get_refresh_rate()` answers **59986** mHz in the same process, and
`wp_presentation_feedback`'s `presented` event carries **16670393** ns. When the question is what GTK
thinks the rate is, read it from GTK rather than from the panel.

Measured with GTK 4.22.4, a handler registered through the manager and invalidating once per frame,
three runs: 596 ticks at a **16.765 ms** mean (59.65 Hz), 598 at **16.701 ms** (59.88 Hz) and 599 at
**16.678 ms** (59.96 Hz), with one paint per tick every run. A handler that paints nothing:
**16.667 ms** twice (59.998 and 59.999 Hz), sd 0.50. A pure-GTK4 control with no Kolvir in it read
16.6673 ms painting and 16.6669 ms idle with 0 snapshots, agreeing with the manager within 0.4 % in
both states. Under llvmpipe CPU load the clock followed what the renderer could sustain rather than
free-running: one run read `60, 60, 58, 42, 44, 52, 43, 43, 45, 42` ticks a second.

`GDK_DEBUG=frames` reports `refresh_interval=16.7` on every one of 423 frame lines here, with real
`present=` timestamps - where `linux` reported 20.0 and paced at 5 ms. It is the right instrument on
this host and a misleading one there.

**The clock's own rate reads 0.** `GetCurrentTimings().GetRefreshInterval()` answers 0 in the manager
and in a control that contains no Kolvir, across roughly six hundred samples a run; `GetFps()` reads
0.0 beside it. The pinned binding (GirCore 0.8.1) does expose `GetCurrentTimings()`; GDK 4.22 leaves
the field unpopulated on this display server. The usable field is `GetPredictedPresentationTime()`,
which advances 16663.7 to 16765 µs a frame, and `GetFrameCounter()` increments exactly once per tick.
A harness that wants the rate should read the predicted time or count ticks, and should not treat 0 as
"the display said nothing".

**Minimising, and getting the window back.** `Gtk.Window.Unminimize()` does not work here - GTK's
`xdg_toplevel` has no unminimise request, the compositor owns the state, and `Present()` does not beat
focus-stealing prevention - so a harness that calls it records a window that never came back. Use real
`ydotool` evdev input and confirm each phase with a screenshot:

```sh
ydotool key 125:1 35:1 35:0 125:0   # Super+h, minimise
ydotool key 56:1 15:1 15:0 56:0     # Alt+Tab, restore
```

That gesture is also where the two answers to "do ticks stop" come from, and they disagree for a
reason worth knowing before writing the answer down. A window that is painting stops ticking at the
minimise - `59, 60, 51, 44, 12, 0, 0, 1, 0, 55, 56, ...` ticks a second across twenty-four seconds,
three seconds of nothing and a single tick in a fourth, longest gap 3594.9 ms - and resumes at the
restore. A window whose handler paints nothing keeps ticking at a flat 60 a second through the same
gesture, with the screenshot confirming the window was gone. Record which harness you ran.

**The probe that produced these numbers was built from `bfe0905`**, the GTK4 head before the
frame-request stack was restacked. The restacked head `73ddf2a` replays the same patch with an
identical `git patch-id`, so the code measured is the code in the tree.

**Every run that ended through `Application.Exit()` exited 139**, after printing its result -
including a run with no frame request registered at all. `Environment.Exit(0)` exits 0, and so does
the pure-GTK4 control. That is a Kolvir shutdown path rather than a frame-manager one (an earlier
`linux` pass recorded one unreproduced segfault of the same shape), so do not chase it as this
feature's defect, and do not read 139 as a failed run when the result line is already in the log.

### Screenshots

The obvious routes all fail:

- `org.gnome.Shell.Screenshot.Screenshot` -> `AccessDenied: Screenshot is not allowed`.
- `gnome-screenshot -f out.png` -> "Unable to use GNOME Shell's builtin screenshot interface, resorting
  to fallback X11", then a Gdk assertion, then nothing.
- `grim` is not installed and would not work on GNOME anyway.

**The desktop portal works, with no permission prompt.** `org.freedesktop.portal.Screenshot` returns a
request handle; the `Response` signal on that handle carries a `uri` to the PNG:

```sh
gdbus call --session --dest org.freedesktop.portal.Desktop \
  --object-path /org/freedesktop/portal/desktop \
  --method org.freedesktop.portal.Screenshot.Screenshot "" "{}"
# -> (objectpath '/org/freedesktop/portal/desktop/request/1_344/t')
```

Then subscribe to `org.freedesktop.portal.Request.Response` on that path. Doing the call and the wait
together is easier in `python3` with `Gio`/`GLib`, which is already installed:

```python
import gi, shutil, sys
from gi.repository import Gio, GLib

out = sys.argv[1]
bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
res = bus.call_sync("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                    "org.freedesktop.portal.Screenshot", "Screenshot",
                    GLib.Variant("(sa{sv})", ("", {})), None, Gio.DBusCallFlags.NONE, -1, None)
handle = res.unpack()[0]
loop, state = GLib.MainLoop(), {}

def on_response(conn, sender, path, iface, signal, params):
    state["response"], state["results"] = params.unpack()
    loop.quit()

bus.signal_subscribe("org.freedesktop.portal.Desktop", "org.freedesktop.portal.Request",
                     "Response", handle, None, Gio.DBusSignalFlags.NONE, on_response)
GLib.timeout_add_seconds(20, loop.quit)
loop.run()
uri = state["results"].get("uri")
if not uri:
    sys.exit(f"screenshot failed: {state}")
shutil.copy(uri.replace("file://", ""), out)
print(out)
```

The response is `(0, {'uri': 'file:///home/trf/Pictures/Screenshot-N.png'})`.

Two notes: the PNG can come back at a different pixel size than the display mode, so read the image size
before deriving coordinates; and the file lands in the user's `~/Pictures`, so delete it afterwards.

This is the only route that photographs the **dock**, since the shell's own UI is inside the same
compositor.

### Mouse and keyboard

`ydotool` and its daemon are installed and running (`ydotoold`, socket at
`$XDG_RUNTIME_DIR/.ydotool_socket`).

```sh
ydotool click 0xC0            # left click: 0xC0 = down+up, 0x01 right, 0x02 middle
ydotool key 56:1 15:1 15:0 56:0   # Alt+Tab, as raw evdev keycodes
ydotool mousemove -a -x N -y N
ydotool mousemove -w -x 0 -y N    # wheel, relative
```

**Absolute coordinates are 16-bit device coordinates, not pixels.** `-a -x 32767 -y 32767` is the middle
of the screen whatever its resolution, so a pixel has to be scaled up (`x * 65535 / width`). Even then
the mapping is worth calibrating before trusting it: in this session the scaled clicks landed inside the
right *window* but not on the intended control. **Keyboard is the dependable route** - Alt+Tab to focus
the window you want, then Tab/Enter/arrows - and it needs no coordinates at all.

CLI keyboard input also demonstrates things a click cannot: it is the only way to reach the shell's own
UI (Alt+Tab, the overview) from a script.

## `macvm` (canonical macOS host)

| | |
|---|---|
| Host | `Timothys-Virtual-Machine.local`, arm64 |
| OS | macOS 27.2 (build 26B123) |
| Xcode | 27.2 - needs `-p:ValidateXcodeVersion=false` (see `MACOS-TESTRUN.md`) |
| .NET | 10.0.403 at **`~/.dotnet/dotnet`**, not on the ssh `PATH` |

`MACOS-TESTRUN.md` is the document for building and launching on this machine; it is not repeated here.
In short: export `PATH="$HOME/.dotnet:$PATH"`, build with `-p:ValidateXcodeVersion=false`, and run the
**`.app` bundle** (`bin/Debug/net10.0-macos/osx-arm64/KolvirDemoApp.app`) with `open` - there is no
loose executable beside it.

The clone is `~/src/Kolvir`, on all three Unix hosts. A throwaway harness or second clone goes in a
directory you name for the job (`~/verify<n>`, `~/work<n>`) and is removed when the job is done; nothing
is kept there between jobs, so do not assume a previous harness still exists.

### Screenshots

```sh
screencapture -x /tmp/shot.png              # whole screen, no sound, no interaction
screencapture -x -R 0,0,400,300 /tmp/r.png  # a region
```

Verified over ssh on both Macs. This is read-only and safe to run anywhere.

### Mouse and keyboard

```sh
osascript -e 'tell application "System Events" to click at {400, 400}'
osascript -e 'tell application "System Events" to key code 36'      # Return
osascript -e 'tell application "System Events" to keystroke "abc"'
```

System Events is already permitted on the VMs, so this works out of the box; `cliclick` is not
installed. Two caveats:

- `click at {x, y}` answers with the element it hit (`group 1 of scroll area 1 of application process
  Finder`), which is a useful confirmation that the click had a target.
- **That same call on `mac` reached into the user's Safari window.** On a machine someone is using, GUI
  automation is not read-only, whatever the script says.

**Synthesized scroll events need an active app with a key window.** Posting `NSEvent` scrolls at
`AppKitSkiaView` does nothing until the process is frontmost and its window is key - thirty events
produced zero movement until `Activate()` ran, after which the same events scrolled. Activate first,
then post.

**AppKit coalesces consecutive scroll events before the app sees them.** Two events of -3 arrived as
one of -6, and 53 posted events arrived as 48 `NSEvent`s with the summed distance unchanged. So a
stream's event count in the capture is not the count you posted, and the distance is the thing to
reconcile - not the cardinality. Without both notes, a re-run concludes the feature is broken.

## `mac` (the Mac mini - ask first)

| | |
|---|---|
| Host | `Timothys-Mac-mini.local`, arm64 |
| OS | macOS 27.0 (build 26A428) |
| Xcode | 27.2, same `ValidateXcodeVersion` workaround |
| .NET | 10.0.401 at **`/usr/local/share/dotnet/dotnet`** (a different path from `macvm`) |

`MACOS-TESTRUN.md` calls this host **retired**: do not use it unless you are specifically told to, and
confirm with the user first. It is their desktop - a browser with work open, windows they care about,
and a Dock they are looking at. `screencapture` is fine; clicking and typing are not.

## Recipes that work everywhere

### Proving an activation-driven behaviour without any input

Anything that reacts to the user coming back - an attention request ending, focus-dependent state - can
be tested with **two windows and no mouse**: show a second window, activate it (the first is now
"away"), set the state, activate the first again, and log the state after each step. The activation that
ends the request is the real one, because it comes from the platform, not from a synthetic message. This
is how the badge feature's urgent reset was proven on all three platforms, in a harness that logs
`while away: urgent=True`, `after coming back: urgent=False`, `after asking again: urgent=True`.

On GTK4 the activation arrives as a `notify::is-active` **after** the `Activate()` call returns, so leave
a second between activating another window and setting the state, or the request is ended by its own
setup.

### Linux desktop entries (dock badges, app icons, window matching)

- The badge signal names `application://<desktop-id>.desktop`, and the dock matches that against
  **installed** entries in `~/.local/share/applications`. No entry, no badge, silently.
- `StartupWMClass` must be the window's WM class, which for a GTK 4 app is the **binary name**, not the
  application id. An entry that gets this wrong can leave the app with no dock item at all, which looks
  exactly like a badge that does not work.
- `../src/demo/Kolvir.Demo.App/install-badge-desktop-entry.sh` writes the sample's entry with the build's absolute
  path; `../src/demo/Kolvir.Demo.App/dev.kolvir.ikolvir.desktop` is the file it installs. Remove the entry when
  you are done.

### Files and scripts you ship to a host

- **Endings.** A `.sh` written by PowerShell has CRLF and will fail on the host. Write it with
  `[IO.File]::WriteAllText($path, $text.Replace("`r`n", "`n"))`.
- **Encoding.** `Get-Content -Raw` plus `[IO.File]::WriteAllText` mangles UTF-8 unless the writer is
  given `New-Object System.Text.UTF8Encoding($false)`: U+00A7 comes back as U+00C3 U+201A U+00C2
  U+00A7, and nothing in the result says so. Read the file back rather than trusting the write; the
  markdown is kept in ASCII for this reason, which removes the whole class of failure.
- **Copying a project file** with `scp` once turned a newline into the literal `&#10;` mid-file. Read the
  file back on the host after copying it.

### Leaving a host as you found it

1. Kill the processes you started - by pid.
2. Remove installed desktop entries and any screenshots you left in `~/Pictures` or `/tmp`.
3. Remove the throwaway clone or harness if you created one for the test.
4. `git status` in the shared clone should be clean; if you checked out a branch there, say which.
