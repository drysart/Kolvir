# The automation plan

Status: **all five layers built.** The transport, the protocol, the process-wide commands, the window
commands, the control tree, the generated property and event accessors, `wait`, input in both modes and
screenshots in both modes exist - with `native` on Windows and on macOS. There is no layer left to land,
and nothing in this document is a promise about one.

This is the plan: why the feature exists, what it decided, and how it is being built in layers. The
wire format itself - framing, envelope, error codes, the command catalog - is
[AUTOMATION.md](AUTOMATION.md), which is a **specification** and changes only when the wire changes.
This document is where a decision changes, and it will change again as the layers above land.

The split is deliberate. A specification that moves whenever a plan does cannot be written against;
a plan that only lists commands cannot explain why any of them exist.

## What the feature is for

An application built on Kolvir can be driven by a script: enumerate its windows, walk its control
tree, read and write control properties, subscribe to its events, drive its input and take its
pictures. That is what automated UI testing needs, and it is also what a person needs when a bug only
happens after four interactions and they would rather not perform them again by hand.

Two facts shape every decision below.

**The first is that the application is the thing being tested, so the harness must not have to change
it.** No test-only build flavour, no compile-time switch that changes behaviour, no injecting a fake
input device into core. The feature is attached from the application's own startup code, like any
other feature, and everything it does goes through the public API an application already uses.

**The second is that waiting is the hard part.** A UI test that sleeps is a UI test that fails on a
slow machine and passes on a fast one, and the failure has nothing to say about the application.
Everything in this plan that looks like over-engineering is there to make "do this, then look" mean
something.

Paths below are relative to `src/` unless stated; `core/Kolvir/` is the library, `backends/` holds
the three backends, and `features/Kolvir.Feature.Automation/` is this feature.

## Layer 1, what is actually there

Built and tested in this tree:

- `features/Kolvir.Feature.Automation/` - a rung-3 package in the four-folder layout of
  [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 4. `common/` holds the transport, the
  protocol and the commands; `windows/`, `linux/` and `macos/` are empty and exist for layer 4.
- `AutomationServer.Attach` / `application.UseAutomation(...)` - the opt-in, registering a startup
  hook (`AddStartupHandler`) and an exit hook (`AddExitingHandler`).
- The socket, the NDJSON framing, the envelope, the error codes, and `hello`, `app`, `ping`, `sync`
  and `auth`.
- `tests/features/Kolvir.Feature.Automation.Tests/` - the protocol as bytes and JSON, the transport
  over a real loopback socket, and one end-to-end session against the real sample.
- `dev-docs/AUTOMATION.md` - the specification a client is written against.

The sample application opts in from its command line: `KolvirDemoApp --automation 4711`, with
`--automation-token`, `--automation-bind`, `--automation-allow-remote` and `--automation-mode`
beside it. Without the switch the sample behaves exactly as it did before the package was
referenced: nothing is attached, no socket is bound, no frame handler is installed. `--automation`
alone drives the windowed sample; `--automation-headless PORT` drives it on the headless backend,
which is how the window layer is proved in CI on a machine with no desktop.

## Layer 2, what is actually there

Built and tested in this tree, on top of layer 1:

- `window.list`, `window.get`, `window.subwindows`, `window.menu` and `window.action`, registered in
  the same command table, so `hello` advertises them without a second list.
- A server-owned window registry: `w1`, `w2`, … assigned on first sighting, stable for the life of
  the process, never reused. Every window command addresses a window by that id or by its title.
- Subwindows as the public surface actually offers them: owned windows (nested as they are owned)
  and the host's overlay layer - which is where popups, menu drop-downs and tooltips all live -
  plus a statement of which menu bar the window shows and who draws it. No invented taxonomy.
- Window actions in `virtual` mode only, through `Window.State`, `Location`, `ClientSize`, `Title`,
  `Activate()` and `Close()`. A request for `native` is answered `mode_not_supported`.
- `KolvirDemoApp --automation-headless PORT [--owned]` - the sample on
  `Kolvir.Backend.Headless`, with a pump instead of a one-shot drain, so there is a real application
  with real windows to drive on a machine with no display.
- `HeadlessDemoAutomationTests` - the end-to-end session against that sample, which carries no
  `Platform` category and therefore runs on all three CI legs. This is the fix for the gap layer 1
  left: its end-to-end test is `Platform.Win32`, so before this layer nothing in CI drove a real
  application at all.

## Layer 3, what is actually there

Built and tested in this tree, on top of layer 2:

- **A source generator**, `src/generators/Kolvir.Feature.Automation.Generators`, packaged exactly the
  way `Kolvir.Feature.VirtualDom`'s generator is: built by its own `dotnet build` process, packed
  under `analyzers/dotnet/cs`, shipped with a `buildTransitive` props file so a consumer project gets
  it without configuring anything. The generator walks the application's compilation **and the
  metadata of every assembly it references**, because the control types that matter - `Panel`,
  `TextBox`, `VirtualList`, `ScrollBar` - live in the `Kolvir` assembly rather than in the
  application. On the demo it walks 16 assemblies, considers 1,170 types, covers 41 control types,
  emits 92 value conversions and takes between a few milliseconds and about 180 ms; on the smaller
  AOT fixture the same walk covers 38. It writes those numbers, and the time, into the header of the
  file it emits.
- **`ControlAccessors.All`**, the generated set, passed by name to `UseAutomation(options,
  ControlAccessors.All)`. Naming it is what puts it in the build; there is no module initialiser and
  no static registration. Passing nothing is equally legal and makes every property and event
  command answer `no_accessors`.
- `tree`, `control.props` (`list` / `get` / `set`), `control.action` (`focus`, `blur`),
  `events.subscribe`, `events.unsubscribe` and `wait`, all registered in the same command table as
  everything else, so `hello` advertises them without a second list.
- A **server-owned control registry**: `c1`, `c2`, … assigned on first sighting, stable while the
  control is alive, never reused - layer 2's window-id rule, applied to controls - alongside `Name`
  addressing that refuses an ambiguous name rather than picking one.
- **A per-connection event outbox and a separate notification writer.** Subscriptions are per
  connection, are removed when the connection ends, are removed when their control leaves the tree,
  and never fire into a closed socket or keep a detached control alive.
- `Kolvir.Automation.Fixture` - a headless application with automation attached, published with
  `PublishAot=true` and driven over a socket. It is the evidence D8 asked for, and it is where the
  measurement below comes from.
- Tests: dispatch, inherited and `new`-hidden properties, the `Control` floor, every value family,
  `$unsupported`, unknown property and control, `set` waiting for a frame, a subscription removed by
  disconnect and by removal from the tree, coalescing, and `wait` succeeding, timing out and
  reporting its final reading.

## Layer 4, what is actually there

Built and tested in this tree, on top of layer 3:

- **`input`**, one command with ten actions - `move`, `click`, `doubleClick`, `drag`, `wheel`,
  `keyDown`, `keyUp`, `text`, `leave` and `contextMenu` - addressed to a control or to a window, in
  either mode, registered in the same command table as everything else so `hello` advertises it.
  `virtual` goes through the host's own `ProcessMouseMove`, `ProcessMouseDown`, `ProcessMouseUp`,
  `ProcessMouseLeave`, `ProcessMouseWheel`, `ProcessContextMenu`, `ProcessKeyDown`, `ProcessKeyUp` and
  `ProcessTextInput` - the same entry points a backend calls - so hover, focus, pointer capture, the
  drag threshold, selection and popups all behave as they do for a person.
- **`shot`**, a window or a control as a PNG in either mode. `virtual` paints the control tree through
  `UiHost.Paint` into an `SKBitmap`, which is the mechanism the headless backend's `RenderTo` and the
  sample's `--render` already use; a control shot is that paint with the canvas translated, so it is
  the control's size in its own coordinates. `native` is `PrintWindow` with `PW_RENDERFULLCONTENT`,
  cropped to the client area - and the window DC is deliberately not used, because a swap-chain tier
  never paints through GDI.
- **A per-window mode ledger** and a `desync` block on every `input` reply and in `window.get`, which
  is D3's divergence reported rather than left to a screenshot.
- **`hello`'s `modes` block**, so a client reads which modes a build performs, which platform it is
  on and why the other one is missing, instead of finding out by failing.
- **The platform halves**, in the four-folder layout: `windows/` implements `IPlatformInput` over
  `SendInput`, `ClientToScreen`, `PrintWindow` and GDI, building on the Win32 backend's public
  `Handle`; `macos/` and `linux/` answer `mode_not_supported` with a reason that names the platform,
  and the Linux one additionally says so when the *portable* assembly has been loaded on Windows.
- **The large-result mechanism**: a `shot` reply is one or more response lines with the same id, which
  is D17.
- Tests: click, click-on-disabled, wheel, typing at the caret, a key reaching the focused control, a
  drag selecting text, `leave` clearing the hover, a control's centre resolved, the two refusals, the
  modes block, the desync report, an input settling through the shared `FrameSync` on a window that
  cannot paint and reporting `painted` and `forced`, a virtual screenshot's dimensions and the colour
  at a control's centre, a control shot's size, a real 1080p image over a real socket taking the
  continuation path, and a native capture with a native pointer move against the real windowed sample
  at 200% scaling.

## Layer 5, what is actually there

Built and tested in a scratch checkout on a Mac, on top of layer 4:

- **The macOS half of `native`, which layer 4 refused.** `macos/MacPlatformInput` implements
  `IPlatformInput` over CoreGraphics: `CGEventCreateMouseEvent` with the moved/down/up/dragged types,
  `CGEventCreateScrollWheelEvent` in pixel units, `CGEventCreateKeyboardEvent` with a `CGKeyCode` and
  `kCGEventFlagsChanged` events for the modifiers, and `CGEventKeyboardSetUnicodeString` for text - all
  posted at `kCGHIDEventTap`, so the platform's own queue, focus chain and hotkey handling see them.
  Linux still answers `mode_not_supported`, and the Windows half is untouched.
- **Two permissions, probed and reported per half.** Accessibility for input and Screen Recording for a
  capture, both of which fail silently. `hello`'s `modes` block grew `native.input` and
  `native.screenshots`, each with its own availability and a sentence naming the System Settings pane -
  so a client decides before it asks instead of discovering a black PNG. The policy lives in
  `common/Input/MacNativePolicy` and is asserted under all four permission combinations, with a fifth
  state for a probe that did not answer at all.
- **Coordinates as arithmetic rather than as a comment.** `common/Input/MacCoordinateSpace` holds the
  three systems - the protocol's logical client pixels, AppKit's bottom-left-up space, CoreGraphics'
  top-left-down global display points - and every conversion between them, and the suite asserts a 2x
  display, a non-integral scale, a display not at the origin and the flip between the two vertical
  conventions.
- **A capture by CoreGraphics window number, via ScreenCaptureKit.** The window number comes from
  `CGWindowListCopyWindowInfo` because there is no public seam to the `NSWindow`; the image comes from
  `SCScreenshotManager` because `CGWindowListCreateImage` was measured returning all-zero bytes for the
  owning process's own window. The reply is layer 4's, unchanged: the same PNG, `width`, `height`,
  `scaleFactor` and continuation chunking, cropped to the client area.
- Tests: the coordinate arithmetic, the five permission states, the two refusal codes and their
  sentences, and - on a Mac, under `Platform.AppKit`, which CI filters out - an end-to-end run against
  the windowed sample.


Decisions are settled unless they say otherwise. A decision marked *open* is one this plan does not
claim yet, and the layer that must settle it says so where it appears.

### D1. Rung 3, opt-in, zero cost when absent

`Kolvir.Feature.Automation` is its own package, and nothing in core or in any backend references it.
An application that does not attach it carries no listener, no protocol, no per-platform input path
and no frame handler - because none of them exist outside the package and the package is only in the
deliverable when the application references it.

This is [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 4 applied rather than argued: the
feature is rare (most applications are never scripted), it is large (a socket, a protocol, three
platform input paths), and it is reached from application code rather than from a control, so rung 3
is the only rung that fits. The policy's cost is paid knowingly: a project to version and publish,
and a package whose per-platform layout has to stay correct.

The one thing this decision costs the design is that the feature's surface must be extension members
and static entry points - rung 3 cannot add a member to `Core`. `UseAutomation` is an extension
method on `Application` for that reason, and any future "this control is scriptable" surface will be
the same shape.

### D2. NDJSON over TCP

One UTF-8 JSON object per line, `\n` terminated, in both directions. Requests carry an `id`; every
response echoes it; unsolicited notifications carry `event` and `data` and no `id`.

Rejected: **JSON-RPC 2.0 over HTTP or a WebSocket.** It brings a web server - routing, headers,
chunked encoding, an upgrade handshake, origin policy - to a socket that is only ever spoken to by a
script the application's owner wrote. It also brings a standard's version of things this protocol
wants to say differently: JSON-RPC has no notion of a capability list, and its error objects carry a
numeric code that means nothing to the feature.

TCP rather than a named pipe or a Unix socket is the same argument from the other end: one transport
that exists on all three platforms, that a client can speak from any language in about twenty lines,
and that a developer can drive by hand with `nc`.

The cost of NDJSON is that framing is a line: a request cannot contain a literal newline outside a
string, and the maximum line length has to be enforced or a client can make the server allocate. Both
are answered in the specification (section 2 there), and both are tested as bytes.

### D3. Two modes, per request, `virtual` by default

`virtual` synthesizes input at the Kolvir level, through the host's own `Process*` entry points, so
the control tree reacts exactly as it does to a real device and nothing has to be on screen, visible
or focused. `native` goes through the operating system - `SendInput`, `PrintWindow` with
`PW_RENDERFULLCONTENT`, `WM_SYSCOMMAND` - so the window manager, focus and hotkey handling all see
what a person would produce.

`virtual` is the default because it is the mode that works on a build machine.

The mode is **per request rather than per session**, because the two are not interchangeable on every
operation. A test that wants to prove a keyboard shortcut reaches the application may need the real
input queue; the same test's earlier step - clicking into a text box so the shortcut has a focus to
reach - is faster and more reliable virtually, and does not depend on where the pointer happens to
be.

**The reason this needs care is a silent divergence, not a philosophical one.** A virtual click does
not move the real pointer. A window whose interactions arrived that way can therefore have a
`Hovered` control that disagrees with where the operating system thinks the pointer is, and the next
`native` screenshot shows a tooltip that a `virtual` one would not. That is not a bug in either mode;
it is what happens when a test mixes a fiction with a fact. The server therefore tracks and reports
when a window's interactions mixed modes, so a script author sees the inconsistency named rather than
debugging a screenshot that looks wrong for no reason.

*Settled as design; acted on in layer 4.*

**Built in layer 4, and three things about it changed on contact.**

**The modes are not symmetric across platforms, and the protocol says so rather than pretending.**
`virtual` is everywhere, because it is the host's own dispatch. `native` is Windows and macOS:
`SendInput` and `PrintWindow` on one, `CGEventPost` and ScreenCaptureKit on the other. Linux answers
`mode_not_supported` naming the platform and does **not** fall back to virtual - which is the whole
point of the mode field. `hello`'s `modes` block is how a client learns that before it writes the
request that fails on it.

**Layer 5 split that one answer in two, because macOS does.** `native` on macOS is gated by two TCC
permissions, and they are not the same permission: Accessibility lets a synthesized event reach the
input queue, Screen Recording lets a capture read a window. A person can hold one and not the other, so
`hello` reports `native.input` and `native.screenshots` separately and keeps `native.available` as "both",
and the refusal follows: *this platform has no native path* is still `mode_not_supported`, while *this
process may not use the path it has* is `native_unavailable` with the pane to open. That distinction is
the difference between a client that gives up on a platform and one that tells a person which checkbox
to tick.

**The window part of D3 above was wrong, and layer 4 is what settled it.** The decision listed
`WM_SYSCOMMAND` beside `SendInput` as a native facility, and layer 2 read that as "layer 4 will give
`window.action` a native mode". It cannot, and it should not: `Window.State`, `Location`,
`ClientSize`, `Title`, `Activate` and `Close` are already the backend's own platform calls - on Win32
`State = Minimized` is `ShowWindow(hwnd, SW_MINIMIZE)` - so the action the command performs *is* the
window-manager action, and a second path built on `WM_SYSCOMMAND` would add another owner for
bookkeeping the library already keeps, and nothing else. `window.action` therefore still refuses
`native` with `mode_not_supported`, and the reason in the message changed from "a later layer" to
"there is no second path".

**The divergence needed a place to live, and the window is it.** The ledger is per window and
server-owned, not per session and not per connection, because two clients driving one window are in
the same world and the hover state outlives the script that set it. It is reported as
`{"mixed":…,"modes":[…]}` on every `input` reply and in `window.get`, with the same shape whether or
not anything is wrong.

**One asymmetry the implementation created and the specification now states:** in `virtual`, a
modifier is the synthesized event's own `Modifiers` field; in `native`, it is a key that is really
pressed before the key and released after it, because that is what an application reading
`GetKeyState` sees and what makes a hotkey table work. Same request, same meaning, two mechanisms -
which is what the two modes are for.

### D4. Synchronisation is part of the protocol, not the client

`sync` blocks until the application has painted one more frame and reports the frame count it settled
at. `wait` blocks on a predicate with a timeout. Every mutating command in the layers above returns
the frame it settled at.

The rationale is the second premise at the top of this document: **without a synchronisation primitive
in the protocol, every script sleeps, and every failure is a race.** A sleep is a guess about how long
a layout pass, a paint and a present take on this machine with this content; too short and the script
reads the frame from before its change, too long and every run pays for the worst machine it will
ever run on. What a script actually wants to say is "after the next frame", and only the application
can tell it when that was.

`sync` is implemented over `UiHost.AddFramePaintedHandler`, which the library already raises once a
frame has been painted - so the counter counts frames rather than time, and the feature invents no
clock. The command also asks the UI thread to repaint before it waits, because a script that changed
something and an application that has nothing to do are indistinguishable from a socket, and without
that request a `sync` against an idle application would wait for a frame nothing was going to
produce. That request is queued, never waited for: a synchronous call from the socket thread would be
a deadlock against the very thread it is waiting on.


**Amendment: a frame the platform will not paint is rendered, not waited for.** As first written, a
`sync` against a minimised window spent its whole timeout and reported `sync_timeout` - even though
the write the script had just made had succeeded. The window had stopped painting, and on Win32 its
frame clock had stopped with it (`IsIconic`, and `DWMWA_CLOAKED` for an occluded one), so no frame
was ever going to arrive. The answer was true and useless: a script cannot tell "your change did not
finish" from "the platform was never going to paint this", and the first is the one worth failing on.

So when no window is in a state where the platform would paint it, `sync` ticks the application's
frame handlers once and then renders the tree itself - `UiHost.PerformLayout()` and
`UiHost.Paint(canvas, full: true)` into an `SKBitmap` the feature owns - and answers with `painted`
and `forced` beside `frame`, so a client can tell a rendered frame from one the application drew.
`"force": true` asks for that pair directly, whatever the window is doing.

Five things are part of the decision rather than details of it:

- **The size is remembered, not read.** A minimised Win32 window can report no client size at all,
  and a zero-pixel render is a blank image that looks like a defect in the application. The feature
  remembers the last non-empty size the window had and arranges and paints at that. A window that has
  never had one is not rendered; a request that forced one is answered `no_render_size` rather than
  with an empty picture.
- **A visible window that does not paint is still `sync_timeout`.** Keeping that distinct from "the
  platform was never going to paint" is the point of having two paths. A blanket "render if the wait
  was slow" would have hidden the failures this primitive exists to report.
- **No second frame counter was needed, which was not obvious in advance.** The intent was to count
  forced frames separately and wait on either counter. `UiHost.Paint` turned out to increment
  `FrameCount` and raise the frame-painted handlers from any canvas, including one the feature owns -
  it is the single entry point a backend uses and it has no notion of who is calling. So a forced
  render already advances the very counter `sync` waits on, and the honest thing to add was the
  `forced` flag on the answer rather than a second number that would disagree with the first.
  **The consequence is stated in [AUTOMATION.md](AUTOMATION.md): a forced frame does reach the
  application's own frame-painted handlers.** Only the present is absent; the document does not claim
  otherwise, because a handler attached to "a frame was painted" cannot distinguish the two.
- **A render is not a tick, and a forced settle does both - in that order.** A render paints the
  current state of an animation whose clock is paused; only a tick moves it. The tick was always going
  to be a core capability rather than this feature's, because only the manager that holds the handlers
  can dispatch them, and core's `IFrameRequestManager.ForceTick()` (PR #253) is now that capability:
  handlers on the calling thread, a throw if the caller does not own the UI thread, a throw on
  re-entry, and no un-gating of the paused clock.
  **The tick comes first because the other order is useless**: rendered first, the frame would be the
  state the pause left behind and the tick would have achieved nothing. The advancement is real
  elapsed time, so after a pause it is one large jump - correct, and **not** one frame interval - and
  that sentence is the one a reader otherwise gets wrong.
  A window with no manager - core registers none, the headless backend registers none, a backend may
  decline - has no animation to advance, so the tick is skipped and the render still happens: absence
  is the signal, not a failure.
- **A tick that cannot be dispatched is not dispatched, not guessed at.** The tick needs the UI
  thread, so it is only attempted when the settle ran on it: marshalled for a running application, in
  place for one with no loop only if the calling thread is the one that owns the UI. An application
  with no loop has nothing whose clock has paused anyway.

The forced frame is proven by behaviour rather than by a screenshot: a `sync` against a window
that cannot paint answers `forced: true` inside a timeout too short to have waited for one, a window
that has never had a size is refused with `no_render_size`, the rendered bitmap is the remembered
size rather than zero pixels, and a change made between two forced renders changes the pixels. What
those tests cannot cover is a *real* minimised Win32 window, because a headless window can never be
shown and a shown one needs a desktop; the end-to-end demo test covers the other half - a visible
window answering with no `forced` field at all.

The tick half needs an application that is really running: a loop on a thread of its own, a socket,
and a window that is shown and minimised. That harness exists because the tick is dispatched through
the same marshal the render is, and the manager refuses a tick from any thread but the UI's - so a
test on an application with no loop would never exercise the path that runs in production. The
animation is driven by a `TimeProvider` the test advances by hand, which makes "the tick advanced it
by 1500 ms" an assertion about the feature rather than about how long the machine took, and the same
suite asserts the three edges: a forced settle with no frame manager still renders, every tick arrives
on the UI thread, and a *visible* window is still left to paint and still times out when it does not.

`wait` is layer 3's answer to the general case - a control property reaching a value, a control
appearing or going away, a window reaching a state - and D15 has its shape. It uses the same settle:
`control.props set` and `control.action` go through the forced path above, so a write to a minimised
window returns a settled frame instead of a timeout, and says `forced` when it was rendered.

**Amended by layer 2, for the window actions.** "Every mutating command above this layer returns the
frame it settled at" does not survive a minimise, a deactivate or a close: those windows paint no
further frame, so waiting for one would turn a successful action into `sync_timeout`. `window.action`
therefore reports the state it observed the moment it finished and leaves the frame to the caller's
own `sync`, which is the primitive this decision exists to provide. Layer 3's property writes have no
such problem - the window stays on screen and paints - and they keep the rule as written.

**Amended again by layer 4, in the other direction.** `input` waits, because `click` followed by
`shot` must not race - that is the case this decision exists for - and it waits through the same
`FrameSync` settle, so a click on a window the platform will not paint gets a rendered frame with
`painted` and `forced` rather than a timeout. It passes `force: false` on purpose: a visible window
really does paint its own response to an input, and asking for a render there would report a tree the
compositor is about to draw rather than the frame that was presented. What survives of the amendment
is narrower than it was - an input that nothing handles paints nothing, and answering `sync_timeout`
would make a script believe its key never arrived, so the wait gives up and reports `settled:false`
with the frame count it saw, which can now only be a window that could have painted and did not.

**The forced settle does not reverse that amendment, and it is worth saying why.** It makes `sync`
succeed against a window that will not paint, so the sequence the amendment recommends - action, then
`sync` - now completes instead of timing out, and a caller that wants a picture of a minimised window
gets one. What it does not do is make the action itself wait: the action still answers with the state
it observed, because a wait there would still be a wait for a frame nobody promised, and because
`sync` already reports `painted` and `forced` so the caller can tell which of the two it received.

### D5. Capabilities are derived, not aspirational

`hello` reports the commands this build actually implements, read from the dispatch table, and the
protocol version. A partial build says so; a version mismatch is a clean `unsupported_protocol` error
rather than a puzzling behaviour three requests later.

The command table is a dictionary of delegates with one registration per command, and the capability
list is that table's keys. There is no second list to keep in step, which is what makes this hold as
the layers land: layer 2 adds its registration and `hello` starts listing window commands, with no
edit anywhere else and no chance of advertising a command the build does not have.

### D6. Addressing

A control is addressed by, in order of preference:

1. `Control.Id`, if the application assigned one. The application's own intent, and the only stable
   identity a script should rely on when it can.
2. `Name`, if the control has one.
3. A generated path of control type and index from the window root, which always exists and survives
   nothing - it is what a script uses when the application assigned nothing, and it is recorded in
   the reply so a script can hard-code it knowingly.
4. Server-assigned handles, stable for the life of a connection, for scripts that would rather not
   care: take a handle from an enumeration and use it until the connection ends.

Handles are per connection and deliberately not durable. A handle that outlived its control would be
a dangling reference with a friendly name, and the failure would arrive much later than the mistake.

*Settled; implemented in layer 3.*

**Amended by layer 2, for windows.** Windows needed item 4 before layer 3 existed, and the contact was
worth having: the scheme holds, and the layer rejected the addressing item 3 describes for them. A
window's index in `Application.Windows` is not an identity - opening a window shifts every index
after it - so a window id is a registry handle: `w1`, `w2`, … assigned on first sighting, kept while
the window is open, and never reused, so a closed window's id fails rather than resolving to whatever
window took its place. That is D6's item 4 with one rule added by contact: **a retired handle is
never handed out again**, because "the id you held now means a different window" is worse than "the
id you held is gone". Titles are accepted as a convenience beside the id and are refused when two
windows share one - the application's titles are the application's, and guessing is the failure mode
a UI test can least afford.

**Amended by layer 3, for controls.** Controls adopted the same rule: `c1`, `c2`, … assigned on first
sighting, stable while the control is alive, never reused, per server rather than per connection, so
a transcript from one connection is meaningful in another. The registry holds controls **weakly**, so
an id is not a reason for an object to stay in memory, and an entry whose control has gone is dropped -
opportunistically on lookup, and by the connection's sweep. That makes `unknown_control` mean "this id
does not currently name a live control" rather than "this id was never issued", which is safe only
because the counter never goes backwards: a retired number is never handed out again, so an id that
stops resolving fails permanently instead of later naming something else. What the layer added is that the generated
path (item 3) was **not** built: a control's position in a tree shifts exactly the way a window's index
does - inserting a control renumbers its siblings - so a path would be item 3's failure mode with more
moving parts. `Name` addressing survives as item 2, is matched ordinally and exactly, and is refused
with `ambiguous_control` when the application gave two controls the same name, because an application
is allowed to do that and driving the wrong one silently is the worst failure a UI test can have.

Item 1 - `Control.Id`, the application's own intent - is the one a script should still prefer when the
application assigned one. The protocol's `controlName` field exists to make it reachable; the
protocol's `control` field takes the server's handle. `Control.Id` is not exposed as a separate
addressing field in this layer, and the reason is stated rather than hidden: the handle and the
application's `Id` are two different strings for the same control, and offering both in one request
without a precedence rule a reader can predict is worse than offering one plus `Name`.

### D7. No reflection anywhere. Accessors are source-generated.

This is the decision that shapes the whole feature, and it is a rejection rather than a preference.

A source generator emits, per control type reachable in the application's compilation:

- a property descriptor table - name, type, read/write capability, documentation;
- direct get and set accessors, with the value conversion the JSON layer needs;
- typed event subscriptions, with generated argument writers.

Dispatch is a generated `switch` over the instance, **most-derived type first**, merged up the base
chain, with a `Control` arm as the floor. The merge is what makes an inherited property answer for a
derived type, and the floor is what makes an uncovered type answer at all: it reports the
`Control`-level surface and says property access is unavailable for that type rather than failing.

Rejected: **reflection, with a JIT fallback.** A JIT application that loads an assembly dynamically
can hold a control type that was not in the compilation the generator ran in. Reflection would cover
it. It is given up anyway:

- Coverage for dynamically loaded types is a capability **that does not exist in an AOT build at
  all** - a NativeAOT image links every type in at build time, so there is no assembly it could fail
  to have seen. Trading the flag and the trimming story for a capability that exists only in one kind
  of build is a bad trade for a feature that is supposed to work in every kind.
- A generated accessor set plus a compile-time allowlist gives full control over both coverage and
  image size. Reflection gives up both, and returns unknown-size retention as a side effect of what
  the trimmer cannot see.
- Reflection is the one thing that would make the package unable to claim AOT compatibility at all,
  and that claim is worth more to the applications that ship on it than full coverage is to the
  scripts that do not.

What is lost is stated plainly: **a control whose type the generator did not cover gets the
`Control`-level surface, not full coverage.** That is accepted, it is reported rather than silent,
and `hello`'s `accessors` block states the coverage a build was generated with.

**Built in layer 3, and what the real surface changed.** Four things were decided against the actual
code rather than in advance (D14 has the reasoning for the value encoding):

- **The generator walks referenced assemblies, not just the application's source.** Almost every
  useful control type lives in the `Kolvir` assembly, so a generator that only saw the compilation's
  own syntax trees would emit a table for the application's three custom controls and the `Control`
  floor - which is the same as having no generator. The walk is over `Control`-derived types in each
  referenced assembly's metadata. It also has to include the assembly that *declares* `Control`,
  because an assembly is not in its own reference list; missing that arm is what made the first
  working build cover exactly one type.
- **A compile-time allowlist exists**: the `KolvirAutomationTypes` MSBuild property, a
  semicolon-separated list of namespaces and types, defaulting to everything. It is how an application
  buys back the image size in D8 without losing the reply shape - an excluded type still answers from
  the `Control` floor.
- **Events are the `Action` family only.** The emitted subscription calls `Add…Handler`/`Remove…Handler`
  pairs that take a `System.Action` of the event arguments and return `IDisposable`. Handlers that
  take a `Func` - `ScrollRequest`-style filters, which answer "did I handle it" - are excluded,
  because the generated argument writer has no way to supply a return value and inventing one would
  be the guess this decision exists to refuse. A control with only `Func` events subscribes to none of
  them and `control.props list` says so.
- **Indexers and write-only properties are excluded**, and a property with a private setter is
  described as readable and not writable, so a write is refused with `property_not_writable` instead
  of doing nothing.

*Settled and built.*

### D8. The package is AOT-compatible

`IsAotCompatible` is `true`. There are no `[RequiresUnreferencedCode]` or `[RequiresDynamicCode]`
annotations on anything, because there is nothing in the feature that needs them: the accessors are
generated code that references properties and events directly, and the JSON layer writes with
`Utf8JsonWriter` and reads with `JsonDocument` rather than with the reflection serializer.

The cost is **retention**, and it is honest to state it: generating accessors for a control type
roots that type's public surface, so an application that attaches automation keeps members it would
otherwise have trimmed. That is the price of universal access, it is confined to applications that
opted in - test builds rather than shipping builds - and it is measured rather than asserted: layer 3
publishes a small sample with `PublishAot=true`, automation attached, and reports the image-size
delta against the same sample without it. A claim of AOT support that was never published does not
count.

**Measured in layer 3, and published again in layer 4.** `src/demo/Kolvir.Automation.Fixture` was
published for `win-x64` with `PublishAot=true` three ways and each image was driven over a socket -
`hello`, `tree`, `control.props list`/`get`/`set`, an `events.subscribe` followed by a `textChanged`
notification, a `wait`, and `window.action close`. No warnings other than the AOT publish's own, no
`[RequiresUnreferencedCode]`, `IsAotCompatible` still `true`. Layer 4 republished the attaching build
(`dotnet publish -c Release -r win-x64 -p:PublishAot=true`): **0 warnings, a 10,206 KiB executable**,
and it was driven through the two commands this layer adds - `input` `click` and `text` on the
fixture's text box, each settling on a frame, and a `shot` of its window returning a 480 by 240 PNG
with a `sha256`, unchunked because 1,817 bytes of PNG is nothing against the line cap. `hello` in that
image lists `input` and `shot` in `capabilities` and reports `modes` with `native` unavailable and the
platform named, which is the portable-assembly case section 7 documents. So the new code is not merely
AOT-compatible on paper: `[DllImport]` over blittable structs and hand-written
`Utf8JsonWriter`/`JsonDocument` JSON survive the publish, and the fixture is the evidence.

| Build | Image |
|---|---|
| No automation attached (`KOLVIR_AUTOMATION_OFF`) | 8,435 KiB |
| Automation attached, accessors for the `Control` floor only | 9,504 KiB |
| Automation attached, accessors for all 38 control types | 9,986 KiB |

**Attaching automation costs about 1,552 KiB on this application; the generated accessors are about
483 KiB of that**, the rest being the protocol, the listener, both directions of JSON, the snapshot
machinery and the settle. Two things are worth reading into that: the accessor cost is the retention
the decision accepted and is under a third of the total, and the parts that are not retention - the
protocol and the settle - are the larger half, which is a fact about how much is being shipped rather
than about whether it can be trimmed. The figures are measured on the merged tree, so the settle layer
2 forced into `sync` is in them.

This is one application's number. It is reported so the tradeoff is something a reader can argue with
rather than an adjective, and `KolvirAutomationTypes` is the lever if the number is wrong for theirs.

### D9. Event stream discipline

- **Subscriptions are per connection** and are ended when that connection ends. A test that crashes
  mid-run does not leave the application pushing events into a socket nobody reads.
- **Pointer-move class events are coalesced to one per frame, per subscription.** A mouse stream
  generates far more moves than a frame; forwarding them all would fill the socket with information the
  application has already overwritten, and would make the client's own processing the bottleneck rather
  than the application. Coalescing across subscriptions would be the wrong unit - one client's interest
  would silently absorb another's - so it is per subscription, and two subscriptions on one control
  produce two notifications.
- **Argument writers are generated one level deep** and report `$unsupported` for a member they
  cannot write, rather than guessing. A property whose type is not representable is named in the
  event as unsupported, so the omission is visible in the data instead of being a key that silently
  is not there.

**Amended by layer 3, twice, for subscription identity and lifetime.** D9's "removed when the connection
ends" turned out to be one of exactly two endings, and the pair of them needed an identity to be
expressible at all (D16 has the model).

- **A `(control, event)` pair is not an address.** A client may hold several subscriptions on one pair,
  so each has an id - supplied by the client or generated as `s1`, `s2`, … - carried on the subscribe
  reply and on every notification. A duplicate client id is refused, and unsubscribing an unknown id is
  an error rather than a success.
- **Tree removal does not end a subscription; collection does.** A control may leave the tree and come
  back, so "the control left" is not "the subscription ended". While it is out, nothing is delivered
  (it has no window and no dispatch) but nothing is forgotten. When it is *collected* there is nothing
  left to observe, and the server says so with a `subscriptionEnded` notification carrying the id and a
  reason - retired from the connection's table first, so the message and the server's state agree.
- **Nothing keeps a control alive, and the server holds controls weakly** in the registry and in
  subscriptions. The cost is that the truth about a collected control has to be *told*, which is why
  the notification exists and why the detach/reattach case had to be a test rather than a claim.

**Built in layer 3.** The two rules survived contact with the real surface, and the implementation
added one thing they did not anticipate: **notifications are written on a thread of the connection's
own, not on the UI thread.** The event handlers run on the UI thread, as the rules above require;
they append to a per-connection outbox and nothing else, and that connection's notification thread
writes and flushes. The alternative - writing to the socket from inside a control's handler - makes
the UI thread's speed a function of the client's read rate, so a client that stops reading freezes
the application. The outbox is also why a subscription removed at disconnect cannot fire into a
closed socket: the writer is joined before the socket is disposed.

Coalescing is narrow on purpose, and the narrowness is the decision worth recording: **only
`mouseMove` is coalesced**, per `(control, event)` pair and per frame, keeping the latest position.
The rule reads "pointer-move class" and it was tempting to apply it to `mouseWheel` as well; that
would be wrong, because a wheel notification carries a delta and dropping one drops scroll distance
the script asked for. A burst of moves inside one frame is information the application has already
overwritten, which is why the first is droppable and the second is not.

*Settled and built.*

**Extended by layer 4, and the extension is what makes the stream scriptable rather than merely
observable.** The rules above were written for events the *application* raises. Layer 4 makes the
client a source of them: a synthesized `move` raises `mouseMove`, a `wheel` raises `mouseWheel`, a
`text` raises `textChanged`, and in `native` mode the platform's own dispatch raises them for real.

- **Coalescing applies to synthesized input exactly as it does to a device**, because it is keyed on
  the event rather than on where it came from - so a `drag`'s four intermediate moves produce one
  notification per frame, not four. Nothing about the rule changed, and it is worth saying that
  nothing needed to.
- **A subscription is not a substitute for `input`.** An event tells a script what already happened;
  `input` tells it what to make happen. A script that only subscribed would be watching a stream it
  could not steer, and one that only sent input would be guessing what the application did with it.

### D10. Security posture

This is a remote-control socket, and it is treated as one:

- **Loopback by default**, and a non-loopback bind fails at startup unless it is explicitly enabled.
- **An optional shared token**, presented as the first line, compared in constant time; every command
  before it is refused with `not_authenticated`.
- **Every connection logged** with its remote endpoint, and the server's start and stop logged.
- **Deliberate opt-in at startup.** No environment variable, no default port, no configuration file:
  an application that did not call `UseAutomation` has no socket.

The bind default is load-bearing for a **second, practical reason that is not about security at all**:
on Windows, binding anything but loopback makes the system raise a firewall prompt for the process,
and that prompt is modal. During an automated run nothing can dismiss it, so the run hangs rather
than failing with a reason - which makes `127.0.0.1` the only address a pipelined test can safely use,
and makes "the listener is created from an explicit `IPEndPoint`" a rule rather than a style choice.
Binding every interface is what `new TcpListener(port)` does by accident, so the address form is used
deliberately and a test asserts the bound endpoint is loopback.

The non-loopback opt-in is therefore the one action in this feature that may stop and ask a human for
permission at the operating-system level, and the documentation says so where an application author
will read it.

*Settled and implemented in layer 1.*

### D11. Layers

Five layers, each its own pull request with its own tests, each leaving `hello` truthful about what it
added.

| Layer | Contents | State |
|---|---|---|
| 1 | Transport, protocol, process-wide information (`hello`, `app`, `ping`, `sync`, `auth`), and the tick-then-render that makes `sync` work against a window nothing will paint | **Built** |
| 2 | Windows: enumeration, description, subwindows, the menu bar, window actions | **Built** |
| 3 | The control tree: addressing, generated property access, events, `wait`, the source generator | **Built** |
| 4 | Input and screenshots, in both `virtual` and `native` modes | **Built** |
| 5 | `native` on macOS: CoreGraphics input, ScreenCaptureKit capture, two permissions reported per half | **Built** |

**All five are built.** Layer 4 landed the commands, the mode machinery and the first platform half;
layer 5 is the second, and it was a layer rather than a translation because macOS gates the two halves
with two permissions that fail silently, measures a window in three coordinate systems and offers no
public seam to the window it is asked to photograph. What is *not* built is a native input path on Linux,
which is a platform boundary stated in `AUTOMATION.md` section 7 rather than a layer still owed -
`virtual` works everywhere, and `native` answers `mode_not_supported` naming the platform.

The split is not only about review size. Each layer landed with the platform work it needed and the
tests that could prove it, and each is independently useful: layer 2 alone answers "what windows does
this application have", which is worth having before any property can be read. Layer 5 is the exception
that proves the rule: it adds no command, no reply field and no protocol version, and its whole subject
is what one platform does behind a command that already existed.

The one requirement the ordering imposes on this layer is already met: capabilities come from the
command table and the protocol has a version, so layers 2 to 5 added registrations rather than
rewriting the transport. Layer 4 added two, and `hello` lists eighteen commands without anyone editing
a second list.

### D12. How this gets proven

Three kinds of evidence, because each covers what the others cannot:

1. **Protocol unit tests.** Framing as bytes - two objects on one line, a line split across reads, a
   blank line, an oversized line, CRLF - and the envelope and every error code as JSON. These are
   fast, deterministic, and need no display.
2. **A transport test over a real loopback socket**, and **end-to-end tests** that spawn the sample
   on a free port. Neither can be faked: the first proves several clients, a split request and a stop
   with a connection open; the second proves the feature works in an application with a window and a
   real message loop.
   - The windowed one (`--automation`, `hello` → `app` → `sync`) is Windows-only, because it opens a
     real window, and the CI matrix filters its category out deliberately. **Layer 4 added a second
     one beside it**: `--automation-mode native`, a `PrintWindow` capture with a real assertion on the
     decoded image, a native pointer move, a virtual one, and the mixed-mode report that follows.
   - **The headless one (`--automation-headless`, every window command) is not, and that is layer 2's
     answer to a real gap**: with only the windowed test, a green matrix said nothing at all about a
     real application on any leg, and the feature's only evidence against one was a manual run. The
     sample runs on `Kolvir.Backend.Headless` there, so Linux, macOS and Windows all drive it. Layer 4
     added a virtual screenshot of that window to it, reassembled from however many lines it takes.
3. **A real `PublishAot=true` build** of a small sample with automation attached, exercised through
   the generated accessors, with its image-size delta reported against the same sample without the
   feature. This is layer 3's obligation, and it is the only evidence that counts for D8.

**Layer 4's own evidence is mostly pixels, and that is the shape it should be.** A click is proved by
a button's handler running, a wheel by a panel's offset moving, typing by the characters landing at
the caret, a drag by a text selection existing, a screenshot by the pixel at a control's centre being
the colour that control paints, and a control shot by its dimensions being the control's rather than
the window's. The large-payload path is **driven with a real 1920 by 1080 image over a real socket**,
not asserted from a constant - and the image is noise, because a flat 1080p window compresses to tens
of kilobytes and would leave the chunking code untested while the suite reported green.

**What layer 5 actually ran on a Mac**, in place of the CI a stacked PR does not get by default - its
base is not `develop`, so `tests.yml` does not trigger on it, though layer 5 dispatched it by hand and
section D12's closing note has that run. The host was `macvm` (`ssh macvm`), macOS **27.2** on
`arm64`, .NET 10.0.403, Xcode 27.2, with a logged-in desktop session, a **2x** Retina display, and both
permissions granted (`AXIsProcessTrusted` = 1, `CGPreflightScreenCaptureAccess` = 1, measured by a probe
binary before anything else ran). The checkout on that host is the user's and was left alone: the work was
built and run in a scratch clone of a `git bundle` of this branch.

- **The macOS inner build**: `dotnet build -c Release src/features/Kolvir.Feature.Automation` on the Mac
  produces both the `net10.0` and the `net10.0-macos` assembly with **0 warnings and 0 errors**, as does
  `dotnet build -c Debug src/demo/Kolvir.Demo.App`, which compiles the macOS half inside the whole
  solution. That is the compile this Windows VM cannot do, and it is where three real defects surfaced
  that no portable build could have: `DllImport` resolving entry points by the C# method's name (macOS
  symbols are case-sensitive, so `CgEventPost` is not `CGEventPost`), a block ABI mistake in the
  ScreenCaptureKit path, and `kCGImageAlphaPremultipliedFirst` being 2 rather than 1 - which swapped red
  and blue in every capture until it was seen.
- **The whole gesture set, natively, against the windowed sample** (`--automation 4711`): a `move`, a
  `click`, a `keyDown`, a `wheel`, a `text` and a `doubleClick` each answered with a frame that advanced,
  and each reported its `screen` point as the client point plus the client origin, doubled by the
  display's 2x scale - client (40, 40) of a window at (108, 30) with a 32-point title bar became global
  (148, 102) points and reported (296, 204) pixels. **The typing was proved rather than assumed**: after
  three native `text` requests the sample's own search box reported `"value":"nativnativnative"`, so the
  characters went through the platform's queue into the focused control.
- **A native capture of the real window**: 2560 by 1592 pixels for a 1280 by 796 client area at
  `scaleFactor` 2, delivered as two continuation lines, reassembled with `sha256` matching, and - decoded
  and looked at - the window's own content in the right colours and the right orientation, with the title
  bar cropped away exactly as the Windows half crops it.
- **The states this layer exists to make legible**: a minimised window answers `native_unavailable`
  naming the state; a window moved 4000 points off the left edge is clamped to the display and captures
  normally; `hello` reports both halves available with `"reason":null`.

**What the deprecated call did when it was measured, because that decided the design.** It is not merely
deprecated on this SDK: `CGWindow.h` marks `CGWindowListCreateImage` `obsoleted in macOS 15.0` and a C
file that calls it does not compile, while the framework still exports it and the call still returns an
image. That image is **all zeros for the process that owns the window** - measured three ways on the same
window at the same moment, with a second process and `screencapture` both getting content from the same
rectangles - so the deprecated path cannot photograph a window whose content the application presents
itself. `SCScreenshotManager` returns 2560 by 1656 with 99.98% of its bytes non-zero for the same window
in the same process. The layer therefore uses ScreenCaptureKit, and `AUTOMATION.md` section 5.19 carries
the table.

**What could not be run there**: nothing about the Windows half, because that half is not in this layer's
diff and the Mac cannot run it; and the permission-refusal paths against a real TCC denial, because
revoking Screen Recording on the only Mac available would have left the host unusable for the run that
proves the working path. Those are covered by injecting the probe value instead - five states, in a unit
test that runs on every CI leg - which is exact for the policy and says nothing about TCC itself. A CI
runner cannot close that gap either: it has no logged-in session to grant anything to.

**Layer 5 re-verified after the base branch moved, because a green run from before a merge says nothing
about the merged tree.** Layer 4 pushed six commits into the base (the shared settle, the subscription
redesign, the headless pump), so the whole session was repeated against the merge `719b97d`:

- **The settle landed in the middle of the input path and the layer already used it.** `input` settles
  through `FrameSync` in `InputCommand`, so a native input against a **minimised** window answers
  `settled:true` with `painted:true` and `forced:true` rather than timing out - measured, on the merged
  tree, three times out of three runs. No second wait existed to remove.
- **A native capture did *not*, and that was a defect the merge exposed.** With a faster `window.get`, the
  first capture of a freshly launched window started arriving before the window had presented a frame, and
  answered "not in ScreenCaptureKit's shareable list". `ShotCommand`'s native path now settles through the
  same `FrameSync` first, `force: false`, with its `sync_timeout` swallowed; measured, the first capture
  after launch went from refused at 480 ms to 2560 by 1592 at 815 ms.
- **Two more interop defects surfaced under repetition, both now fixed and measured.** The captured image
  was drawn after the filter and content that keep its surface alive had been released - an intermittent
  `SIGSEGV` inside `CGContextDrawImage`; and the hand-built block's literal and descriptor were freed while
  `_Block_copy`'s copy still pointed at the descriptor - a crash a second later on an unrelated thread,
  about one run in three. Both are gone: **6 of 6 runs** of "launch, capture, minimise, restore, ask the
  window" survived, and `MacNativeSessionTests` passed **3 of 3** with **no new crash reports** (33 before,
  33 after).
- **The numbers on the merged tree**: `dotnet build -c Release src/features/Kolvir.Feature.Automation`
  gives both inner builds with 0 warnings; the automation suite on the Mac is **160 passed, 0 failed, 2
  skipped** (the two Windows-only session tests); the full gesture set, both captures and the minimised
  states were driven by hand over the socket three times, clean.

**The matrix was dispatched on this branch, because a stacked PR gets no run of its own.** `gh workflow
run tests.yml --ref feature/automation-macos-native`, which is what `tests.yml` asks for when a branch has
no pull request against `develop`. All three legs are green: the automation feature's suite reports 146
passed and none skipped on every leg, the AppKit backend builds and its tests run on macOS, and the
`Platform.AppKit` session test is filtered out there as designed. One macOS leg failed first on
`Kolvir.Tests`' `AFrameSpeedIsAFloorOnHowOftenTheSpinnerAdvances` - a timing assertion in the core busy
overlay, a 20 ms observation against a 120 ms floor on a loaded runner - and passed on a re-run of that
job; nothing in this layer's diff is in `Kolvir.Tests`. **What the macOS leg does not compile is this
feature's `net10.0-macos` build**: the job builds the AppKit backend for that framework, but nothing there
builds the sample, whose NativeAOT publish is skipped on macOS, so the macOS half's compile evidence is the
build on `macvm` above rather than CI.


**What layer 4 actually ran**, in place of the CI this stacked PR does not get - its base is not
`develop`, so `tests.yml` does not trigger on it:

- `dotnet build -c Release Kolvir.slnx`: **0 warnings, 0 errors** across the tree, the `net10.0`
  and `net10.0-windows` face of the feature both included.
- The whole suite, project by project with CI's category filter: **2,744 passed, 0 failed, 3
  skipped**, on the tree merged with layer 3's subscription redesign and its forced settle.
  `Kolvir.Feature.Automation.Tests` contributes 136 under the filter and 138 with it removed, the two
  extra being the Windows-only sample sessions, which also passed. Run again with the filter taken
  off entirely - which is what actually exercises the platform-only tests here - the same nineteen
  projects give **2,963 passed, 0 failed, 21 skipped**. One project cannot run at
  all: `Kolvir.Backend.AppKit.Tests` targets `net10.0-macos` and has no binary on Windows. It builds
  cleanly, and CI runs it on macOS.
- **The native path, driven by hand and by test on this machine.** This VM is an RDP session at
  **200% display scaling**, which turned out to be the interesting case rather than a limitation: the
  windowed sample took a `PrintWindow` capture at 2560 by 1640 for a 1280 by 820 client area, a native
  pointer move reported physical screen (720, 314) for logical client (40, 40), a native `Tab` really
  reached the application - the menu bar took it and opened its first menu - and a shot of a window
  resized to 1600 by 1000 came back as two continuation lines because 3200 by 2000 physical is past
  the line cap. All of it is in `AUTOMATION.md` section 11.
- The AOT publish and drive described in D8, on the same machine.
- The generator's own report, which is written to the generated file's header and read out of the
  build log: assemblies walked, types seen, control types covered, conversions emitted, and the wall
  time generation took. Both were layer 3's, and layer 4 republished the fixture afterwards.

**What could not be run here, and should be run on a machine that can**: anything that needs a GPU
driver still could not. The Windows backend was exercised through `PrintWindow`, which asks the window
to render itself and therefore does not depend on what the compositor presents - but that means the
capture path proved itself without proving anything about the *present* path, and a machine with a
real GPU is what would show whether the two agree. Linux and macOS `native` do not exist to run.
`SendInput` into an RDP session is also not the same as into a desktop session: it worked here, but a
locked workstation or a session at the logon screen silently drops the events, which is why the refusal
names that case and why the native test reports a `SendInput` refusal as inconclusive rather than
turning it into a failure the machine cannot help. The headless backend and the AOT fixture both run
fully in software, which is why most of the evidence above is headless evidence.

**Layer 3's own run is in the history of this document and is superseded by the numbers above.** It
was 2,701 passed with 93 in this suite under the filter; this run is 2,744 with 136. The difference is
layer 4's twenty input and screenshot tests plus the tests layer 3 landed after that run - the
subscription redesign and the shared settle. An earlier revision of this paragraph said the two totals
could not be reconciled; they can now, because those tests are in the tree rather than still to come,
and what remains worth saying is that the growth is theirs as much as this layer's. The AOT publish
described in D8 was republished and driven again here -
`input` and `shot` included - and the size figures below are layer 3's, which layer 4 did not
re-measure three ways because it adds P/Invoke only: `[DllImport]` over blittable structs, with no
string marshalling and no `Marshal.GetDelegateForFunctionPointer`, which is the one kind of native
call a trimmed application can always make.

### D13. Windows, as layer 2 built them

Four decisions the wire in [AUTOMATION.md](AUTOMATION.md) now states, recorded here because they were
made against the real API rather than in advance.

**Ids are a registry, not a position.** `w1`, `w2`, … assigned on first sighting, kept for as long as
the window is open, never reused. D6's amendment has the reasoning, and the rejected alternative is
worth being explicit about: an index into `Application.Windows` is stable right up until another
window opens, which is exactly when a script is least likely to be looking. A window that has answered
`closed` is gone from the protocol's view at once, even while the application is still finishing a
teardown it deferred to a loop turn - which is a rule the Windows CI leg found rather than one that was
designed, and it is now asserted by closing a window from inside a paint.

**Subwindows are what the public surface offers, and nothing more.** Owned windows (nested as they are
owned, because a dialog owned by a dialog has to be expressible) and `UiHost.Overlays` - which is
where popups, menu drop-downs and tooltips actually live - plus which menu bar the window shows and
who draws it. A popup kind exists only behind `PopupSession`, which is internal; the layer reports
overlays as overlay controls and says so rather than widening core to name a taxonomy.

**The menu model is authoritative, not a view of it.** `Window.MenuBar`, falling back to
`ApplicationOptions.MenuBar`, for every presentation mode: `MenuBarView` draws the same object, and
macOS mirrors the active window's bar into the system bar. A view would be the wrong answer even
where one exists, because a bar view knows what is open but not what the model contains.

**Window actions are virtual-only, and a request for `native` is refused rather than performed.**
`mode_not_supported` is the whole point of a per-request mode: a native minimise runs the window
manager's animation and taskbar behaviour, a virtual one sets the model, and a script that asked for
one and got the other would find out from a screenshot that does not match. `deactivate` goes
further and is `unsupported_action`, because the API has no way to do it at all - activating the
window that should take focus is what expresses it, and the reply says so.

### D14. Controls, as layer 3 built them

The decisions layer 3 made that this plan did not anticipate, recorded because each one could
reasonably have gone the other way and a reader should be able to see why it did not.

**A union is written as `{"case":…,"value":…}`, and `"inherit"` is accepted on write.** Kolvir's
`Union<T…>` is how a control says "I have a value here" or "I take the one from above me", and the
wire has to be able to express both, because setting a property back to inheriting is a thing a test
does. Two alternatives were rejected: flattening the payload - which loses the case, and therefore
loses the difference between `SKColor` and `InheritedValue` when both are present in the type - and
writing the payload alone with the case inferred from its type, which cannot work when two cases
share a type. The `InheritedValue` case is also accepted as the bare string `"inherit"` on write,
because `{"case":"InheritedValue","value":null}` is a mouthful and a script reads the short form more
honestly than it does a sentinel type name.

**`$unsupported` is a read shape, not an absence.** A property whose declared type has no generated
conversion - `Control.Tag`, typed `object`, is the canonical one, and it must be in that set rather
than special-cased - is still described, is still listed, and answers `{"$unsupported":"object"}` on
read. On write it is refused. The rejected alternative was to omit the property from the descriptor
table, which would have made "this control has no `Tag`" and "this build cannot write `Tag`"
indistinguishable - exactly the confusion `hello`'s coverage field exists to prevent one level up.

**Every reply names the accessor that answered.** `control.props` carries `type`, `accessor` and
`covered`, so a control falling back to the `Control` floor is visible in the reply that came back
from it rather than only in `hello` an hour earlier. The floor is a design feature and it should be
legible at the point of use.

**The tree is bounded twice.** `depth` (default 3, cap 64) bounds how deep the walk goes, and a
2,000-node cap bounds how wide it gets, so an application that puts ten thousand rows in a list
cannot produce a reply large enough to exhaust the client. Both are reported: `depth` is the depth
that was actually used and `truncated` says a bound stopped the walk, because a partial tree that
looks whole is worse than an error.

**Effective flags, not stored ones.** `visible`, `enabled` and `inert` in a node are the control's own
state combined with everything above it. A control inside a hidden panel reports `visible:false`,
because that is the question a script is asking; if it wanted the stored flag it would be asking
about a control it cannot see anyway.

**`set` settles and the window actions do not.** D4 says a mutating command returns the frame it
settled at, and section D13 says window actions are the exception because a minimised or closed window
paints nothing more. A property write is on D4's side of that line - a control that is on screen paints
after being written to, and settling is the difference between reading the model and reading the
screen - so `control.props set` and `control.action` go through the same settle `sync` does. That
includes the forced path D4 gained in layer 2: writing to a minimised window returns a rendered frame
with `forced` beside it rather than a timeout, which is the case a script actually writes, and it is
tested against a real loop with a real minimised window.

### D15. `wait`

D4 left it open whether `wait` is a command or a parameter on the commands that already wait. It is a
command, and the deciding argument is that the interesting waits are not waits for this feature's own
work: "the value became 5", "the control went away", "the window is maximised" are conditions the
*application* satisfies on its own schedule, possibly with no request outstanding at all. A
per-command timeout covers only the case where the request and the condition are the same event.

Four predicates: `frame`, `exists`, a property `equals` a value, and a window `state`. The shape is
one predicate per request, and a timeout is an answer rather than an error - `satisfied:false` plus
the final reading - because "the value never became 5" and "the value was 4" are different facts and
the second one is usually the bug report. `equals` compares structurally against the value as the
wire reports it, so `1` matches `1.0` and a rect matches however its members were written.

### D16. Subscriptions have identity, and a lifetime of exactly two endings

What layer 3 built after the first two attempts were corrected, recorded because the corrections are
the decision.

**The pair is not the identity.** Several subscriptions on one `(control, event)` pair are legal and
each fires, so the pair cannot name one. Every subscription gets an id - the client's or a generated
`s1`, `s2`, … - and the id is what `events.unsubscribe` takes and what every notification carries. A
client id that is already live is `duplicate_subscription`; replacing it would cancel a subscription
the client still believes it holds, and the symptom would arrive much later than the mistake. An id
that is not live is `unknown_subscription`, because a client that has lost track needs to know rather
than to be told "fine".

**Exactly two things end a subscription: the client asking, and the connection ending.** The first
attempt ended them when the control left the tree, which is wrong for a control that comes back - a row
scrolled out of view, a panel swapped out and restored - and the second attempt inherited it. The
correction cost a test that asserts the whole sequence: subscribe, detach, raise the event, re-attach,
raise it again, and see one id throughout with nothing between.

**Collection is the one ending the server initiates, and it is announced.** A control that nothing
holds is gone; the subscription observing it cannot outlive it meaningfully, so it is retired and the
client is told with `{"event":"subscriptionEnded","data":{"subscriptionId":…,"reason":"control_collected"}}`.
Two independent mechanisms deliver it:

- **The sweep, which is the guarantee.** Every request sweeps the connection's subscriptions, so a
  client that is still scripting learns within one request. No finalizer involved, nothing
  timing-dependent.
- **A finalizer on a tracker in a `ConditionalWeakTable`**, for a client that has gone quiet. It is a
  courtesy: finalizers need not run at process exit and their timing is unspecified. Writing it safely
  is most of the work - no throwing (a throwing finalizer ends the process), no blocking, no touching
  the control, no lock, and no dependence on the table entry still being there.

**The tracker exists only where somebody is watching.** It is created by the first subscription on a
control and dropped when the last one on that connection ends, so an unfollowed control is collected
silently, and a connection that stops watching stops keeping anything alive.

**The tracker holds its hub strongly, and that is not a mistake.** A report that cannot be delivered is
worse than one that arrives late, and the hub is otherwise only reachable through the table's dependent
edge - so holding it here keeps the reporter alive without making the tracker reachable, and the entry
still dies with the control. A weak reference to the hub looked tidier and silently lost the
notification in testing, which is exactly the class of failure the notification exists to remove.

**Nothing keeps a control alive.** The registry holds controls weakly and drops the entry when one is
collected, and subscriptions hold them weakly too. The consequence is that the id can no longer tell
you anything: `unknown_control` means "not a live control right now", and the terminal notification is
the only thing that says a control went away. That is why it exists, and why it is a message about the
subscription rather than about the control.

### D17. A large result is a continuation, not a bigger line

The problem the layer had to solve rather than discover: **the protocol caps a line at 1,048,576
bytes** (D2), and a 1080p PNG base64-encoded is past it. Three mechanisms were on the table, and the
choice is worth recording because the other two are still the right answer for something else.

| Mechanism | Why not |
|---|---|
| Raise the cap | One screenshot would let one client make the server hold megabytes, and the cap is also what bounds a single request. |
| An explicit binary frame after the JSON line | It breaks "one JSON object per line" for every client, in both directions, to serve one command. That is a framing change for a payload change. |
| A documented `maxBytes`, refused with a typed error, so the client asks for a smaller region | Honest, and it leaves a script unable to photograph a 1080p window at all - it would have to implement a retry and a region arithmetic to get a picture of the thing it asked for. |
| **Chunked continuation inside the existing envelope** | **Chosen.** A `shot` reply is one or more response lines with the same `id`; the header is chunk zero, each line carries a `chunk` index and a slice of base64, the last is marked; `sha256` over the encoded PNG proves the reassembly. |

Three properties made it the choice. **Every line is an ordinary response**, so a client already
dispatching on `id` needs no new parser. **The header is chunk zero**, so a small result is one line
of exactly the same shape and a client never special-cases it. And **nothing that existed before can
return one**, which is why the protocol version does not move - see D5's counterpart in
`AUTOMATION.md` section 4. A client written against version 1 cannot send `shot`, so it cannot be
handed a continuation it does not understand.

The cost is that a client has to read until `last`, and the specification says so twice: in the
framing section and in the command's own. That is a smaller cost than a version bump for every client
in existence, and it is the reason `bytes` and a digest are in the header rather than inferred.

## Non-goals

Named so that a reader knows these were decided against rather than forgotten.

- **No browser or WebSocket client.** The protocol is a socket and a line of JSON. A browser client
  would need an origin story, a WebSocket upgrade, and a reason to exist that this one does not have.
- **No record/replay DSL.** Layer 1 records nothing and plays nothing. A format for driving an
  application is a project of its own, and inventing one before the commands are complete would
  freeze the wrong shape.
- **No coverage of dynamically loaded control types.** D7's accepted loss.
- **No virtual clock or time control in version 1.** The obvious next thing a test harness wants -
  "make this animation take ten seconds", "tell the application it is Tuesday" - is deliberately
  deferred rather than forgotten: it wants a seam the library does not have yet, and a half-seam
  would be worse than none. It is the first candidate for a version 2.

## Open

Three of these are still genuinely open, and three more were settled by layer 4 without being able to
be settled before it.

- **Whether a window action should ever deactivate.** `deactivate` is answered `unsupported_action`
  in layer 2 because the public API has no such call: focus is moved by activating the window that
  should have it. Whether the library should grow a `Deactivate()` - or whether "activate the other
  window" is the honest whole of it - is a question for the core API rather than for this feature.
- **Whether the menu bar should be addressable by path, and what invokes an item.** `window.menu`
  reports an index path for every item and the model behind it. Layer 3 did not turn a menu item into
  a control-like address or give it a `control.action` verb, and layer 4 did not add a `menu.invoke`:
  invoking an item is input, and a script can already do it - a `click` at the item's bounds, or the
  mnemonic as a `keyDown` with `Alt`. **The capture in `AUTOMATION.md` section 11 shows a native `Tab`
  opening the sample's menu bar**, which is the input path working on a menu rather than a new command
  for menus. Whether a `menu.invoke` would add anything a click at the path's rectangle does not is
  still open, and it is now a question with an answer available rather than a guess.
- **Whether `wait` should take more than one predicate.** One per request is enough for every wait a
  script has wanted so far, and `satisfied:false` on the first condition is a clear answer. A
  combinator would be a language rather than a command.

Settled since the last revision, and no longer open: **whether `wait` is a command or a parameter**
(it is a command - D15), and **the exact shape of a generated descriptor for an indexed property or a
custom-delegate event** (indexers are excluded and events are the `Action` family only - D7). Layer 4
settled three more: **the mode is per request** (D3, and `hello`'s `modes` block is how a client asks
rather than guesses); **`window.action` has no native form and never will** (D3's amendment - the
model-level call is the window-manager call on every backend); and **a result larger than a line is a
continuation** (D17).

One defect layer 4 found and did not fix, because it is layer 3's code and a layer-4 PR that rewrote
it would make the stack read wrong: **`control.props` with `action:"get"` and no `names` fails with
`internal_error` on any control.** `Control.MaximumSize` is `SKSize(Single.PositiveInfinity,
Single.PositiveInfinity)` on a control with no maximum - the setter itself maps any non-positive side
to infinity - and `Utf8JsonWriter` refuses to write an infinite number. Asking for
named properties works, so the workaround is `names`, and the fix belongs where the `size` family is
written - the same answer `window.get` already gives, where `maximumClientSize` is `null` rather than
a number "no limit" cannot be. It surfaced while driving the published AOT image, not in a test,
which is why it is recorded here rather than made to disappear in this layer.
