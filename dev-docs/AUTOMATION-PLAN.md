# The automation plan

Status: **layer 3 of 4 built.** The transport, the protocol, the process-wide commands, the window
commands, the control tree, the generated property and event accessors and `wait` exist. Layer 4 -
input and screenshots - does not, and nothing in this document should be read as describing it as if
it did.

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

**Measured in layer 3.** `src/demo/Kolvir.Automation.Fixture` was published for `win-x64` with
`PublishAot=true` three ways and each image was driven over a socket - `hello`, `tree`,
`control.props list`/`get`/`set`, an `events.subscribe` followed by a `textChanged` notification, a
`wait`, and `window.action close`. No warnings other than the AOT publish's own, no
`[RequiresUnreferencedCode]`, `IsAotCompatible` still `true`.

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
| 3 | The control tree: addressing, generated property access, events, `wait`, the source generator | **Built** |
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

**What layer 3 actually ran**, in place of the CI this stacked PR does not get - its base is not
`develop`, so `tests.yml` does not trigger on it:

- `dotnet build -c Release Kolvir.slnx`: **0 warnings, 0 errors** across the tree, the generator
  project included.
- The whole suite, project by project with CI's category filter: **2,721 passed, 0 failed, 3
  skipped** across 19 test projects, on the tree merged with layer 2's forced settle.
  `Kolvir.Feature.Automation.Tests` contributes 115 of those under the filter and 116 with it removed,
  the extra one being the Windows-only sample session, which also passed. The one project that could
  not run here is `Kolvir.Backend.AppKit.Tests`, which targets `net10.0-macos` and has no binary on
  Windows; it builds cleanly, and CI runs it on macOS.
- The AOT publish and drive described in D8, on the same machine.
- The generator's own report, which is written to the generated file's header and read out of the
  build log: assemblies walked, types seen, control types covered, conversions emitted, and the wall
  time generation took.

**What could not be run on this machine, and should be run on a machine that has it**: anything that
needs a GPU driver - the Windows and Linux backends were not exercised here beyond the headless
sample, because this VM has neither a GL nor a Vulkan driver, and it is an RDP session, so a real
window's compositor path is not what a person at a desk would see. The headless backend and the AOT
fixture both run fully in software, which is why the evidence above is headless evidence.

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

- **Whether the mode can be switched per request, per connection, or not at all.** The declaration
  says per request; the input layer is where that gets tested against the mixed-mode reporting in D3.
- **Whether a window action should ever deactivate.** `deactivate` is answered `unsupported_action`
  in layer 2 because the public API has no such call: focus is moved by activating the window that
  should have it. Whether the library should grow a `Deactivate()` - or whether "activate the other
  window" is the honest whole of it - is a question for the core API rather than for this feature,
  and layer 4's native path is where a real answer would have to be checked against three
  window managers.
- **Whether the menu bar should be addressable by path, and what invokes an item.** `window.menu`
  reports an index path for every item and the model behind it. Layer 3 did not turn a menu item into
  a control-like address or give it a `control.action` verb: invoking an item is input, input is
  layer 4, and a `menu.invoke` written before the input layer would have to guess whether it meant a
  virtual activation or a real click. The index path is already the address; layer 4 decides who
  walks it.
- **Whether `wait` should take more than one predicate.** One per request is enough for every wait a
  script has wanted so far, and `satisfied:false` on the first condition is a clear answer. A
  combinator would be a language rather than a command, and layer 4's input timed waits are where it
  would first earn its keep.

Settled since the last revision, and no longer open: **whether `wait` is a command or a parameter**
(it is a command - D15), and **the exact shape of a generated descriptor for an indexed property or a
custom-delegate event** (indexers are excluded and events are the `Action` family only - D7).
