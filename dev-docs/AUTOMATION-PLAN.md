# The automation plan

Status: **layer 2 of 4 built.** The transport, the protocol, the process-wide commands and the window
commands exist. Layers 3 and 4 - the control tree, input and screenshots - do not, and nothing in
this document should be read as describing them as if they did.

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

## Decisions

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

`wait` arrives in layer 3, when there is a predicate worth waiting on - a control property reaching a
value, a window appearing.

**Amended by layer 2, for the window actions.** "Every mutating command above this layer returns the
frame it settled at" does not survive a minimise, a deactivate or a close: those windows paint no
further frame, so waiting for one would turn a successful action into `sync_timeout`. `window.action`
therefore reports the state it observed the moment it finished and leaves the frame to the caller's
own `sync`, which is the primitive this decision exists to provide. Layer 3's property writes have no
such problem - the window stays on screen and paints - and they keep the rule as written.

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

The same rule is what layer 3 should adopt for control handles, and its item 1 - `Control.Id`, the
application's own intent - remains the one a script should prefer when the application assigned one.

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
and `hello` can state the coverage a build was generated with.

*Settled; the generator and the accessors arrive in layer 3.*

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

### D9. Event stream discipline

- **Subscriptions are per connection** and are removed when that connection ends. A test that crashes
  mid-run does not leave the application pushing events into a socket nobody reads.
- **Pointer-move class events are coalesced to one per frame.** A mouse stream generates far more
  moves than a frame; forwarding them all would fill the socket with information the application has
  already overwritten, and would make the client's own processing the bottleneck rather than the
  application.
- **Argument writers are generated one level deep** and report `$unsupported` for a member they
  cannot write, rather than guessing. A property whose type is not representable is named in the
  event as unsupported, so the omission is visible in the data instead of being a key that silently
  is not there.

*Settled; arrives in layer 3.*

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

Four layers, each its own pull request with its own tests, each leaving `hello` truthful about what it
added.

| Layer | Contents | State |
|---|---|---|
| 1 | Transport, protocol, process-wide information (`hello`, `app`, `ping`, `sync`, `auth`), and the tick-then-render that makes `sync` work against a window nothing will paint | **Built** |
| 2 | Windows: enumeration, description, subwindows, the menu bar, window actions | **Built** |
| 3 | The control tree: addressing, generated property access, events, `wait`, the source generator | Not started |
| 4 | Input and screenshots, in both `virtual` and `native` modes | Not started |

The split is not only about review size. Each layer lands with the platform work it needs and the
tests that can prove it, and each is independently useful: layer 2 alone answers "what windows does
this application have", which is worth having before any property can be read.

The one requirement the ordering imposes on this layer is already met: capabilities come from the
command table and the protocol has a version, so layers 2 to 4 add registrations rather than
rewriting the transport.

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
     real window, and the CI matrix filters its category out deliberately.
   - **The headless one (`--automation-headless`, every window command) is not, and that is layer 2's
     answer to a real gap**: with only the windowed test, a green matrix said nothing at all about a
     real application on any leg, and the feature's only evidence against one was a manual run. The
     sample runs on `Kolvir.Backend.Headless` there, so Linux, macOS and Windows all drive it.
3. **A real `PublishAot=true` build** of a small sample with automation attached, exercised through
   the generated accessors, with its image-size delta reported against the same sample without the
   feature. This is layer 3's obligation, and it is the only evidence that counts for D8.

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

- **Whether `wait` is a command or a parameter on the commands that already wait.** D4 puts it in
  layer 3; its shape is not settled.
- **Whether the mode can be switched per request, per connection, or not at all.** The declaration
  says per request; the input layer is where that gets tested against the mixed-mode reporting in D3.
- **The exact shape of a generated descriptor for an indexed property or an event with a custom
  delegate.** Layer 3 decides it against the real control surface rather than in advance.
- **Whether a window action should ever deactivate.** `deactivate` is answered `unsupported_action`
  in layer 2 because the public API has no such call: focus is moved by activating the window that
  should have it. Whether the library should grow a `Deactivate()` - or whether "activate the other
  window" is the honest whole of it - is a question for the core API rather than for this feature,
  and layer 4's native path is where a real answer would have to be checked against three
  window managers.
- **Whether the menu bar should be addressable by path.** `window.menu` reports an index path for
  every item and the model behind it, but layer 2 does not invoke a menu item: the index is what the
  item would be addressed by, and clicking it belongs to layer 4's input. Layer 3 should decide
  whether a menu item is a control-like address or a command of its own.
