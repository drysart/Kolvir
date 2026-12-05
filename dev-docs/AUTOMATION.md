# The automation protocol, version 1

Status: **layer 1 built.** This document is the specification a client is written against: the
framing, the envelope, the error codes, the commands that exist and how they behave. It describes
the wire, and it changes only when the wire changes.

The plan behind it - why the feature exists, what was decided, how the four layers are being built -
is [AUTOMATION-PLAN.md](AUTOMATION-PLAN.md). The split is deliberate: a specification that changes
shape whenever a decision changes is a bad specification, and a plan that only lists commands is a
bad plan.

**This document is not a changelog, and it does not describe what does not exist.** Everything in
sections 3 to 7 is implemented in this build. Commands for windows, the control tree, control
properties, events, input and screenshots are named in section 9 as *not yet* because they are not
in version 1 - not because they are forgotten. When a later layer adds one, the command joins
section 5 and `hello` starts listing it; nothing else in this document needs to move.

`hello`'s `capabilities` list is the authority on what any given build supports. This document says
what the protocol allows; the server says what it implements.

---

## 1. What this is

`Kolvir.Feature.Automation` makes a running application scriptable. An application that opts in
opens a TCP socket at startup and speaks newline-delimited JSON on it; a client can then ask what
the process is, wait for it to paint a frame, and - in layers above this one - enumerate windows,
walk the control tree, read and write control properties, subscribe to events, drive input and take
screenshots.

The feature is a separate package and a deliberate opt-in: nothing in the core library and nothing
in any backend references it, and an application that does not attach it carries none of it. Section
8 is the recipe and the security posture.

## 2. Transport and framing

- **TCP.** Connections are accepted on the endpoint the application configured, `127.0.0.1` by
  default. Several clients may be connected at once; each has its own connection state, its own
  authentication and its own command sequence.
- **One UTF-8 JSON object per line, in both directions.** Lines are terminated by `\n` and only by
  `\n`. A client that sends `\r\n` is served: a carriage return immediately before the newline is
  trimmed from the line before it is parsed.
- **Requests are answered in the order they arrive on a connection.** A connection is served by a
  thread of its own, so a request that waits - `sync` does - delays only its own connection.
- **A blank line is ignored.** It is not a request, and answering it would mean inventing an `id`.
  Whitespace-only lines are treated the same way.
- **Two objects on one line are not two requests.** The line is parsed as one JSON value; a second
  object after the first makes the line unparseable and it is answered `malformed_json`.
- **Maximum line length: 1,048,576 bytes**, counted before the terminating newline and enforced as
  the bytes arrive. A line that reaches the limit is accepted; one byte more and the line is
  abandoned: the server answers once with `line_too_long`, discards everything up to the next
  newline, and carries on serving the connection. The buffer never grows past the limit.
- **The server never closes a connection because of a request.** A malformed line, an oversized
  line, an unknown command or a failed authentication is an answer, not a disconnection.

## 3. The envelope

Three shapes exist on the wire. Every one of them is a single JSON object on one line.

**Request** - client to server. `id` and `cmd` are required.

```json
{"id":1,"cmd":"ping"}
```

**Response** - server to client, echoing the request's `id`.

```json
{"id":1,"result":{"pong":true}}
```

**Error** - server to client, echoing the request's `id` where there was one.

```json
{"id":5,"error":{"code":"unknown_command","message":"No command named \"window.list\" is implemented by this build. Ask `hello` for the list."}}
```

**Notification** - server to client, unsolicited, with no `id` and no `result`. Notifications exist
in the protocol so that later layers have somewhere to put events; **this layer sends none.**

```json
{"event":"control.event","data":{}}
```

The rules that hold for all of them:

- **Every request carries an `id`.** It is a string or an integer with no fractional part. Every
  response echoes it exactly as it was sent - a string comes back as the same string, an integer as
  the same integer - because the id is written from the request's own JSON rather than re-encoded
  from a parsed value.
- **A request without a usable `id` is refused** with `unknown_id`, and the error carries
  `"id":null`, because there is nothing to echo.
- **An error for a line the server could not attribute** - malformed JSON, an oversized line - also
  carries `"id":null`.
- **`result` and `error` never appear together**, and exactly one of them appears in a response.
- **Property order is not significant.** It is stable in practice, and a client must not rely on it.

## 4. Protocol version

The protocol has a version, and `hello` reports it (`"protocol":1`).

A client that was written against a particular version may say so in its own `hello`:

```json
{"id":1,"cmd":"hello","protocol":1}
```

A version this build does not speak is answered with `unsupported_protocol` and a message naming
both numbers, rather than a session of commands that behave subtly differently from what the client
expects. Omitting `protocol` accepts whatever the build speaks.

Adding a command is a compatible change and does not move the version. Changing the meaning of an
existing field, or the shape of an existing response, does.

## 5. Commands

`hello` lists the commands a build implements, sorted. **This build implements exactly these five.**
The list is read from the dispatch table the commands are registered in, so a build cannot advertise
a command it does not have, or have one it does not advertise.

### 5.1 `hello`

The handshake. Everything a client needs to know before its first real request.

```json
{"id":1,"cmd":"hello"}
```

```json
{"id":1,"result":{
  "protocol":1,
  "server":"Kolvir.Feature.Automation",
  "application":"Kolvir",
  "processId":9276,
  "defaultMode":"virtual",
  "authenticationRequired":false,
  "authenticated":true,
  "capabilities":["app","auth","hello","ping","sync"]
}}
```

| Field | Meaning |
|---|---|
| `protocol` | The protocol version this build speaks. |
| `server` | The feature that answered: `Kolvir.Feature.Automation`. |
| `application` | The application's name, as it configured itself. |
| `processId` | The operating system's process id. |
| `defaultMode` | `virtual` or `native`: the input and screenshot mode this session starts in. |
| `authenticationRequired` | True when a token is configured and this connection has not presented it. |
| `authenticated` | True when this connection may run commands. When no token is configured, every connection is authenticated. |
| `capabilities` | The commands this build implements, sorted. **The authority on what works.** |

Optional request field: `protocol` (integer), the version the client wants. A different version is
`unsupported_protocol`.

When authentication is required, `hello` itself is refused unless it is preceded by `auth`.

### 5.2 `app`

Process-wide information: what is running, what it costs, what runtime it is on, and which displays
it has. This is the one command that touches the operating system on the server's behalf.

```json
{"id":2,"cmd":"app"}
```

```json
{"id":2,"result":{
  "processId":9276,
  "name":"Kolvir",
  "privateBytes":14479360,
  "workingSetBytes":48144384,
  "managedHeapBytes":1895584,
  "threadCount":17,
  "uptimeMs":1076.256,
  "runtime":".NET 10.0.14",
  "os":"Microsoft Windows 10.0.26300",
  "backend":"Kolvir.Backend.Win32.Win32ApplicationBackend",
  "defaultMode":"virtual",
  "screens":[
    {"bounds":{"x":0,"y":0,"width":1920,"height":1080},
     "workingArea":{"x":0,"y":0,"width":1920,"height":1032},
     "scaleFactor":2,
     "dpi":192,
     "isPrimary":true,
     "refreshRate":32}
  ]
}}
```

| Field | Meaning |
|---|---|
| `processId` | The process's id. |
| `name` | The application's name. |
| `privateBytes` | `Process.PrivateMemorySize64`: what the process has committed. The number a task manager shows. `null` where the platform does not report it — macOS answers zero, which is reported as `null` rather than as a measurement. |
| `workingSetBytes` | `Process.WorkingSet64`: what is resident. The number that moves when a surface is uploaded to the GPU. |
| `managedHeapBytes` | `GC.GetTotalMemory(false)`: what the .NET heap is holding, before a collection. Always a number: it comes from the runtime, not from the operating system. |
| `threadCount` | The process's threads, or `null` where the platform will not enumerate them. |
| `uptimeMs` | How long the process has been up. |
| `runtime` | The framework description, from `RuntimeInformation`. |
| `os` | The operating system description, from `RuntimeInformation`. |
| `backend` | The type name of the application's backend. |
| `defaultMode` | `virtual` or `native`. |
| `screens` | One object per display, in the backend's order. |

**Both memory figures are reported, labelled, because they answer different questions.** This
repository's measurements depend on knowing which is which: private bytes is what was committed,
working set is what is resident, and the managed heap is the third, different, number. A client that
reports "memory" without saying which of them it used is reporting nothing.

**A figure the platform does not report is `null`, never zero.** macOS answers `0` for
`Process.PrivateMemorySize64`, and "0 private bytes" is a false statement about a process holding
megabytes; the `0` is read as "no figure" and sent as `null`. `managedHeapBytes` is the exception
that is always a number, because it comes from the runtime rather than from the operating system. A
client that needs a figure should therefore check for `null` rather than assuming a number, and one
that averages a series should skip the nulls rather than dragging the average down with zeros.

A screen's `bounds` and `workingArea` are in logical pixels, `scaleFactor` is logical-to-physical,
`dpi` is `96 * scaleFactor`, and `refreshRate` is in Hz or `null` when the backend cannot say.

The screen list is live while the application's loop is running: it is read from the backend, on the
UI thread, when the command arrives — which also means an `app` request answers once the UI thread is
free, so a command issued while the application is inside a native modal dialog waits for it.
Before the loop starts (a client may connect during startup) the list is the snapshot taken when the
feature was attached, which is why a connection made very early can see the displays before the
first window exists.

### 5.3 `ping`

Liveness, and nothing else.

```json
{"id":4,"cmd":"ping"}
```

```json
{"id":4,"result":{"pong":true}}
```

It deliberately touches nothing that can fail. Anything worth learning about the application is in
`app`; anything worth learning about timing is in `sync`.

### 5.4 `sync`

Blocks until the application has painted one more frame, and reports the frame count it settled at.
**This is the primitive every script above this layer depends on.**

```json
{"id":3,"cmd":"sync","timeoutMs":10000}
```

```json
{"id":3,"result":{"frame":1}}
```

| Field | Meaning |
|---|---|
| `frame` | The frame counter's value when the frame that woke the wait finished painting. |

Optional request fields:

| Field | Meaning |
|---|---|
| `timeoutMs` | A whole number of milliseconds, zero or greater. It defaults to the application's configured sync timeout (5 seconds) and is capped at 30,000 ms whatever it says. |
| `force` | True to render whether or not a window could have painted. Defaults to false. It is not needed to make a minimised window work - that is what `sync` does on its own - but a client that wants a frame from a *visible* window without waiting for the application to paint one asks for it this way. |

Failure: `sync_timeout` when no frame arrived in time, and `no_render_size` when a frame was asked
for explicitly and no window has a size to render at. Both are error codes rather than a hung
connection, by design: a script that waits forever has to be killed, and one that gets an error can
report which step was slow.

**What it means.** The counter is advanced by the application's own windows as they paint, through
`UiHost.AddFramePaintedHandler`, so it counts frames the application really drew rather than time
that passed - and, as below, by a frame this feature renders for a window nothing will paint. `sync`
first asks the UI thread to repaint every open window and then waits, which is
what makes it usable against an application that has gone idle: a script that changed something and
an application that has nothing to do look the same from the socket, and without that request the
wait would be for a frame nothing was going to produce.

Because the repaint request is queued rather than waited for, a `sync` cannot deadlock against the
UI thread it is waiting on. Several clients may wait at once and are woken by the same frame.

#### A window the platform will not paint is ticked and rendered instead

A minimised, hidden or otherwise unpaintable window gets no paint at all, and a platform whose frame
clock stops with it - Win32's stops on `IsIconic` and on a cloaked window - produces no frame either.
Waiting there would spend the whole timeout to report that a write which succeeded had not finished,
which is the worst of both answers.

So when no window is in a state where the platform would paint it, `sync` **runs the application's
frame handlers once and then renders the tree itself**, through the same public `UiHost` entry points
a backend uses, into a bitmap the feature owns. The answer says so:

```json
{"id":4,"result":{"frame":7,"painted":true,"forced":true}}
```

| Field | Meaning |
|---|---|
| `painted` | The frame was painted, whether by the application or by the feature. |
| `forced` | The feature rendered it, because nothing was going to. A client that needs to know whether the run was really on screen reads this; its **absence** means the application painted its own frame. |

**The two halves do different things, and the order matters.**

| Half | What it does |
|---|---|
| The tick | Runs each window's registered frame handlers once, out of band, through `IFrameRequestManager.ForceTick`. Handlers measure the gap themselves with a `TimeProvider`, so the animation advances by **the real time that has passed**. After a pause that is one large jump, which is correct: one forced tick is *not* one frame interval, and squeezing it into one would leave the animation out of step with the clock that drives it. |
| The render | Paints the tree as it now is, at the window's last non-empty client size. It shows where the tick moved the animation to; it does not move anything itself. |

The tick comes first because that is the only order that is useful: rendered first, the frame would
show the state the pause left behind. An application whose windows have **no** frame manager - core
registers none, the headless backend registers none, and a backend may decline - skips the tick and
still renders, because having no animation to advance is not a failure.

- **The size is the window's last non-empty client size.** A minimised Win32 window can report no
  client size at all, and rendering at zero pixels produces a blank image that looks like a defect in
  the application rather than in the request. The feature remembers the last size the window had and
  renders at that. A window that has never had a size is not rendered, and a request that forced one
  is answered `no_render_size` instead of an empty picture.
- **A visible window that does not paint is still `sync_timeout`.** It means something is wrong, and
  keeping that distinct from "the platform was never going to paint this" is the value of having two
  paths.
- **An application with no window at all waits**, because a window may yet be created.

#### What a forced settle is not

- **It is not presented.** The pixels go into a bitmap the feature owns and are never given to the
  platform: nothing appears on a display and nothing reaches the compositor.
- **It is not a virtual clock.** The tick advances by real elapsed time; it does not make time
  pass at a rate you choose. Deterministic frame intervals with no real time need a settable time
  source in the application, which is a different feature.
- **It does not un-gate the frame clock.** A minimised window's clock stays paused; the tick asks the
  platform for nothing and cannot make the next real frame deliver twice.
- **It does pass through the application's own paint path.** `UiHost.Paint` is the one entry point a
  backend uses, and it counts the frame and raises the host's frame-painted handlers from any canvas,
  this one included. A forced frame therefore does advance `frame` and does reach handlers watching
  for one. Only the present is absent.

### 5.5 `auth`

Presents the shared secret. When a token is configured, **the first line a client sends has to be
this one**, and every other command is refused with `not_authenticated` until it succeeds.

```json
{"id":1,"cmd":"auth","token":"..."}
```

```json
{"id":1,"result":{"authenticated":true}}
```

- When no token is configured, `auth` succeeds and does nothing. A client that authenticates
  unconditionally works against both configurations.
- A wrong token, or a request with no `token` string, is `authentication_failed`. **The connection
  stays open**: a client may have a stale token and a person may be about to fix it.
- Once accepted, the connection is authenticated for as long as it lives. Authentication is per
  connection, not per process: a second client authenticates separately.

## 6. Error codes

`error.code` is the machine-readable half of an error and never changes meaning; `error.message` is
the human-readable half and may. A client switches on the code.

| Code | When |
|---|---|
| `malformed_json` | The line was not a single JSON object: truncated, not JSON, two objects on one line, or not an object at all. |
| `unknown_id` | The request carried no usable `id`: missing, not a string, or a number with a fractional part. |
| `unknown_command` | `cmd` named nothing this build implements. |
| `line_too_long` | The line exceeded 1,048,576 bytes before its newline, and was discarded. |
| `not_authenticated` | A token is configured and this connection has not presented it. |
| `authentication_failed` | `auth` carried the wrong token, or none. |
| `invalid_request` | The request is a well-formed object but its `cmd` or an argument is unusable. |
| `sync_timeout` | No frame was painted within the timeout `sync` asked for. A window that is visible and still did not paint is this, and it means something is wrong. |
| `no_render_size` | A forced frame was asked for and no window has a client size to render at. A forced frame uses the last non-empty size a window had; a window that has never been shown at one has nothing to render. |
| `unsupported_protocol` | `hello` asked for a protocol version this build does not speak. |
| `internal_error` | A command threw. The message names the command and the exception; the connection stays open. |

## 7. The two input modes

Two modes exist, `virtual` and `native`, and both are declared now even though this layer acts on
neither.

| Mode | Input | Screenshots |
|---|---|---|
| `virtual` | Synthesized at the Kolvir level, through the host's own processing entry points, so the control tree reacts exactly as it does to a real device and nothing has to be on screen, visible or focused. | Taken from the control tree, so the result does not depend on what the compositor is showing. |
| `native` | Sent through the operating system's own input queue, so the platform's window manager, focus and hotkey handling all see it. | Taken of the window as the compositor shows it. |

`virtual` is the default because it is the one that works on a build machine: no desktop, no
visible window, no permission to synthesize input.

**Mixing the two is legal but observable, and that is a property of the feature rather than a
limitation of this layer.** A virtual click does not move the real pointer, so a window whose
interactions arrived that way can have a hover state that disagrees with where the operating system
thinks the pointer is. The server tracks and reports when a window's interactions mixed modes,
rather than leaving a script to discover the divergence from a screenshot.

The mode is a property of the session, reported by `hello` and `app`, and the input layer may let a
client switch it per request.

## 8. Security posture and opt-in

**This is a remote-control surface.** A client that can reach it can drive the application, so what
protects it is that it is off unless an application turns it on, bound to loopback unless an
application says otherwise, and authenticated when an application configures a secret.

### The opt-in recipe

```csharp
using Kolvir.Feature.Automation;

using var application = new Application(new Win32ApplicationBackend(), options);

application.UseAutomation(new AutomationOptions(4711)
{
    Token = Environment.GetEnvironmentVariable("AUTOMATION_TOKEN"),
});

window.Show();
return application.Run();
```

`UseAutomation` is a forward to `AutomationServer.Attach`; either spelling is the whole opt-in. It
registers a startup hook that takes the display snapshot and starts counting painted frames, and an
exit hook that stops the listener.

- **No reference in core or in any backend.** The package is rung 3 in
  [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md); an application that does not call
  `UseAutomation` does not carry a listener, a protocol or a per-platform input path.
- **Nothing opens by accident.** There is no environment variable, no default port and no
  configuration file: an application that did not call `UseAutomation` has no socket.

### What the defaults are, and why

| Option | Default | Why |
|---|---|---|
| `Port` | required | A port is a decision. `0` asks the operating system for a free one, and `AutomationServer.Endpoint` reports what it bound. |
| `BindAddress` | `127.0.0.1` | Loopback only, and IPv4 explicitly. |
| `AllowRemote` | `false` | Binding anywhere else fails at startup unless this is set. |
| `Token` | empty | No authentication. Set one, or do not bind beyond loopback. |
| `DefaultMode` | `virtual` | The mode that works without a desktop. |

**The loopback default is load-bearing for two independent reasons.**

1. **It is a control surface.** Binding it to a routable address makes every credential-less command
   reachable from the network.
2. **Windows raises a firewall prompt for a non-loopback bind.** That prompt is modal, and a modal
   dialog arriving during an automated run is a hang: nothing can dismiss it, so the test times out
   instead of failing with a reason. Loopback raises nothing, so `127.0.0.1` is the only address a
   pipelined run can rely on.

The second reason is why the listener is created from an explicit `IPEndPoint` rather than from
`new TcpListener(port)`: the one-argument constructor binds every interface, which is exactly what
triggers the prompt, and "simplifying" that line back is a behavioural change rather than a tidy-up.

**The endpoint is `127.0.0.1`, and a client should connect to that literal.** `localhost` is not one
address: a client that resolves it may try `::1` first and find nothing bound there. The listener
binds one address, deliberately, so there is exactly one address to document.

`AllowRemote` is the one option whose use may raise an operating-system prompt. An application that
sets it is expected to have a person in front of it.

### What is logged

Every server logs its start (endpoint, default mode, whether a token is configured), every connection
and disconnection with the client's remote endpoint, and its stop. A listener that accepts remote
connections with no token also logs a warning that says so, once, at startup.

### Shutdown

When the application exits, the server stops accepting first, then gives each in-flight request a
short grace to finish, then closes the sockets that remain. A client waiting in `sync` is released by
the shutdown rather than left to its timeout. The exit hook never throws: a failed shutdown is
logged, and the exit proceeds.

## 9. What version 1 does not have

Named here so that a reader knows the difference between "not yet" and "not planned".

- **Windows** - enumeration, a description of a window, subwindows, the menu bar, and window
  management actions.
- **The control tree** - walking it, addressing controls, reading and writing control properties.
- **Control events** - subscribing, and the notifications that would carry them (`event`/`data`).
- **`wait`** - blocking on a predicate with a timeout, rather than on a frame.
- **Input** - pointer, keyboard and text, in both modes.
- **Screenshots** - both modes.
- **A tick on its own** - a `sync` against a window nothing will paint runs the application's frame
  handlers once and then renders (section 5.4), so an animation does advance with no window on screen,
  and the frame that comes back shows it. What does not exist is a request that ticks *without*
  rendering, or one that chooses the tick's advancement: v1 forces one tick of real elapsed time and
  paints the result.

None of these are in the dispatch table, so none of them is in `hello`'s `capabilities`, and this
build answers each with `unknown_command` and a message pointing at `hello`. That is the designed
behaviour of a partial build, not a gap: **the capability list is the authority**, and a client that
asks rather than assumes works against every layer as it lands.

## 10. AOT posture

The feature is trim- and AOT-clean, and `IsAotCompatible` is `true` on the package.

- **No reflection anywhere, at any layer.** Nothing enumerates members, resolves a `MemberInfo`,
  calls `Activator`, uses `dynamic` or does `Type.GetType(string)` for dispatch.
- **JSON is written by hand.** Responses are written with `Utf8JsonWriter` and requests are read
  with `JsonDocument`; `System.Text.Json`'s reflection serializer is never used, and its source
  generator is not needed either because there is no serializer to generate.
- **Dispatch is a dictionary of delegates.** Adding a command is one registration in one table.
- **Property and event access, which the layers above this one add, is source-generated.** A source
  generator emits, per control type reachable in the application's compilation, a descriptor table
  and direct accessors that reference the properties and events themselves. Dispatch is a generated
  switch over the instance, most-derived type first, merged up the base chain, with a `Control` arm
  as the floor - so a type the generator did not cover still answers with the `Control`-level
  surface and reports property access as unavailable for that type, rather than failing. That is a
  graceful floor and not an error case, and `hello` can state the coverage the build was generated
  with.
- **The cost is retention, not safety.** Generating accessors for a control type roots that type's
  public surface, so an application that attaches automation keeps members it would otherwise have
  trimmed. That is the price of universal access, and it is confined to applications that opt in -
  which are test builds rather than shipping builds. [AUTOMATION-PLAN.md](AUTOMATION-PLAN.md) D8
  records that this is measured as an image-size delta in layer 3 rather than asserted.

## 11. A session, on the wire

Captured from `KolvirDemoApp --automation 4713` on Windows, raw socket, one line per message. The
server's own console output is at the end.

```
> {"id":1,"cmd":"hello"}
< {"id":1,"result":{"protocol":1,"server":"Kolvir.Feature.Automation","application":"Kolvir","processId":14376,"defaultMode":"virtual","authenticationRequired":false,"authenticated":true,"capabilities":["app","auth","hello","ping","sync"]}}
> {"id":2,"cmd":"app"}
< {"id":2,"result":{"processId":14376,"name":"Kolvir","privateBytes":14479360,"workingSetBytes":48144384,"managedHeapBytes":1895584,"threadCount":17,"uptimeMs":1076.256,"runtime":".NET 10.0.14","os":"Microsoft Windows 10.0.26300","backend":"Kolvir.Backend.Win32.Win32ApplicationBackend","defaultMode":"virtual","screens":[{"bounds":{"x":0,"y":0,"width":1920,"height":1080},"workingArea":{"x":0,"y":0,"width":1920,"height":1032},"scaleFactor":2,"dpi":192,"isPrimary":true,"refreshRate":32}]}}
> {"id":3,"cmd":"sync","timeoutMs":10000}
< {"id":3,"result":{"frame":1}}
> {"id":4,"cmd":"ping"}
< {"id":4,"result":{"pong":true}}
> {"id":5,"cmd":"window.list"}
< {"id":5,"error":{"code":"unknown_command","message":"No command named \"window.list\" is implemented by this build. Ask `hello` for the list."}}
> {"id":6,"cmd":"ping"}
< {"id":6,"result":{"pong":true}}
```

```
automation: listening on 127.0.0.1:4713 (default mode virtual, authentication off)
automation: client connected 127.0.0.1:50704
automation: client disconnected 127.0.0.1:50704
```

Two things are worth reading twice. `capabilities` has five entries, none of which is a window
command, and the `window.list` request that follows is answered rather than ignored - and the
connection is still answering at the end of the session. That is what a partial build is supposed to
look like.

## 12. Running the tests

```
dotnet test tests/features/Kolvir.Feature.Automation.Tests/Kolvir.Feature.Automation.Tests.csproj
```

The suite drives the wire format twice: the line framer and the protocol session directly, as bytes
and JSON, which is where the awkward framing cases live; and a real loopback socket, which is where
several clients, a split request and a stop with a connection open live. Both need no display.

One test is an end-to-end session against the real sample - it spawns
`Kolvir.Demo.App --automation PORT`, waits for the socket and round-trips `hello` → `app` → `sync`.
It is Windows-only and carries `Platform.Win32`, because it opens a real window; the CI matrix
filters that category out, which is deliberate and is why the other suites run everywhere.

The forced frame of section 5.4 is covered by behaviour rather than by a screenshot: a `sync` against
a window that cannot paint answers `forced: true` inside a timeout too short to have waited for one,
a window that has never had a size is refused with `no_render_size`, the bitmap is the remembered
size rather than zero pixels, and a change made between two forced renders changes the pixels. A
real minimised Win32 window is the one case no portable test can build - a headless window is never
shown - so the end-to-end session covers the other half, a visible window answering with no `forced`
field at all.

The tick half is covered against an application that is really running - a loop on a thread of its
own, a socket, and a window that is shown and minimised - because the tick is dispatched through the
same marshal the render is, and the manager refuses a tick from any other thread. The animation is
driven by a `TimeProvider` the test advances by hand, so "the tick advanced it by 1500 ms" is an
assertion about the feature rather than about the machine, and the same suite asserts that a forced
settle with no frame manager still renders and that a *visible* window is still left to paint and
still times out when it does not.
