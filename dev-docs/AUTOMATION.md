# The automation protocol, version 1

Status: **layers 1, 2, 3 and 4 built.** This document is the specification a client is written against: the
framing, the envelope, the error codes, the commands that exist and how they behave. It describes
the wire, and it changes only when the wire changes.

The plan behind it - why the feature exists, what was decided, how the four layers were built - is
[AUTOMATION-PLAN.md](AUTOMATION-PLAN.md). The split is deliberate: a specification that changes
shape whenever a decision changes is a bad specification, and a plan that only lists commands is a
bad plan.

**This document is not a changelog, and it does not describe what does not exist.** Everything in
sections 3 to 7 is implemented in this build, and everything the four layers were cut into now
exists: the transport, the protocol, the process information, the windows, the control tree with its
generated accessors, `wait`, input and screenshots. Section 9 is what version 1 still does not have,
and nothing left in it is something a later layer owes.

`hello`'s `capabilities` list is the authority on what any given build supports. This document says
what the protocol allows; the server says what it implements.

---

## 1. What this is

`Kolvir.Feature.Automation` makes a running application scriptable. An application that opts in
opens a TCP socket at startup and speaks newline-delimited JSON on it; a client can then ask what
the process is, wait for it to paint a frame, enumerate the application's windows and describe them,
list what a window shows on top of itself, read its menu bar, walk the control tree, read and write
control properties, subscribe to control events, wait for a condition, drive the pointer, the
keyboard and text into it, and take a window's or a control's picture.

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
- **A reply is one or more lines, all carrying the request's id.** Every command but `shot` answers
  with exactly one; `shot` answers with as many as its image needs, each an ordinary response with
  the same `id` and a `chunk` index, the last of them marked `last`. Section 5.19 is the mechanism
  and says why it is not a version bump.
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

**Version 2 is not what `shot` needed.** A `shot` reply may be several lines (section 2), and that is
the one thing in this document that looks like a framing change. It is not one, and the version stays
at 1 for a specific reason: the continuation is a property of a *new* command's reply, the lines are
ordinary responses with the request's id in them, and no command that existed in version 1 can return
one. A client written against version 1 cannot send `shot`, so it cannot be handed a reply it does
not understand - which is the only thing a version number is protecting.

## 5. Commands

`hello` lists the commands a build implements, sorted. **This build implements exactly these
eighteen.** The list is read from the dispatch table the commands are registered in, so a build cannot
advertise a command it does not have, or have one it does not advertise.

The five window commands - `window.list`, `window.get`, `window.subwindows`, `window.menu` and
`window.action` - are in section 5.6 onwards, after the item that describes how any of them is
addressed. The six control commands - `tree`, `control.props`, `control.action`, `events.subscribe`,
`events.unsubscribe` and `wait` - are in section 5.12 onwards. The two that drive and photograph the
application, `input` and `shot`, are in section 5.18 onwards.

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
  "capabilities":["app","auth","control.action","control.props","events.subscribe","events.unsubscribe","hello","input","ping","shot","sync","tree","wait","window.action","window.get","window.list","window.menu","window.subwindows"],
  "modes":{"default":"virtual","available":["native","virtual"],"native":{"available":false,"platform":"macos","mechanism":"CGEventPost and ScreenCaptureKit (CoreGraphics)","reason":"macOS has not granted this process Screen Recording, which a capture needs: …","input":{"available":true,"reason":null},"screenshots":{"available":false,"reason":"macOS has not granted this process Screen Recording, which a capture needs: …"}}},
  "accessors":{"attached":true,"types":41}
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
| `modes` | Which input and screenshot modes this build performs, and why it does not perform the other. |
| `accessors` | Whether generated control accessors are attached, and how many control types they cover. |

**`modes` is what a client reads instead of discovering a mode by failing.** It is
`{"default":…,"available":[…],"native":{…}}`: `available` is the modes this build implements, sorted,
derived from the platform half rather than declared beside it, and a request for a mode that is not in
it is refused with `mode_not_supported`, which section 7 describes. The `native` block then says which
platform the process is on, the facility behind it (`SendInput and PrintWindow (Win32)`,
`CGEventPost and ScreenCaptureKit (CoreGraphics)`, or `none`), and **three answers rather than
one**:

| Field | Meaning |
|---|---|
| `native.available` | Whether `native` can be performed **now**: the platform implements it and every permission it needs is granted. |
| `native.input` | The same question for input alone: `{"available":…,"reason":…}`. |
| `native.screenshots` | The same question for a capture alone: `{"available":…,"reason":…}`. |

**Two halves, because macOS gates them with two permissions.** Accessibility lets a synthesized event
reach the input queue and Screen Recording lets a capture read a window the process does not own; they
are two rows in two System Settings panes and a person can hold one without the other. So a macOS with
Accessibility granted and Screen Recording not says exactly that - `input.available:true`,
`screenshots.available:false` with the sentence naming the pane - and a client decides what to send
before it sends anything. `available` still lists `native`, because the build *implements* it and the
obstacle is a grant rather than the platform, which is why the refusal for that case is
`native_unavailable` and not `mode_not_supported`. Windows needs no permission, so both halves are
available whenever the mode is, and Linux has no path, so both are unavailable with the platform's
reason.


**`accessors` is what tells "this property does not exist" from "this build cannot look".** It is
`{"attached":true,"types":N}` when the application passed the generated accessor set to
`UseAutomation`: `N` is the number of control types the generated set has a descriptor table for,
`Control` itself included. When the application passed none it is
`{"attached":false,"types":0,"reason":"â€¦"}`, and every property and event command answers
`no_accessors` naming the same reason. A script that ignores this field will mistake a missing
accessor set for a missing member.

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
| `privateBytes` | `Process.PrivateMemorySize64`: what the process has committed. The number a task manager shows. `null` where the platform does not report it â€” macOS answers zero, which is reported as `null` rather than as a measurement. |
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
UI thread, when the command arrives â€” which also means an `app` request answers once the UI thread is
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

### 5.6 Addressing a window

Every window command takes the window it acts on in one of two ways, and never both:

| Request field | Meaning |
|---|---|
| `window` | A window id, as `window.list` reports it - `"w1"`, `"w2"`, â€¦ |
| `windowTitle` | The window's title, matched ordinally and exactly as the application wrote it. |

```json
{"id":6,"cmd":"window.get","window":"w1"}
{"id":7,"cmd":"window.get","windowTitle":"Kolvir - Win32"}
```

**The id is assigned by the server and never derived from the window's position.** An index in the
application's window list is not an identity: opening a window shifts every index after it, so a
script that read `"w1"` before a dialog appeared would silently be talking about a different window.
Instead the first time any command mentions a window that window is given the next number - `w1`,
`w2`, â€¦ - which it keeps for as long as it is open. Two properties follow, and a client may rely on
both:

- **An id survives other windows.** A window that opens later gets a new id; nobody else's changes.
- **An id is never handed to another window.** Once a window closes, its id stops resolving. A
  request naming it is answered `unknown_window`, which is a fact the script can act on. A retired id
  is never reused, so an id can never quietly come to mean something else.

Ids are per connection **and** per server: a second client sees the same ids for the same windows,
so a transcript from one connection is meaningful in another. Nothing is durable beyond the process,
and nothing should be: a script that hard-codes an id is wrong the moment the application restarts.

A title is the convenience for a script that has just opened a window it knows about. A title that
names more than one window is answered `ambiguous_window` rather than resolved to the first: the
application is allowed to give two windows the same title, and driving the wrong one silently is the
worst failure a UI test can have.

### 5.7 `window.list`

Every top-level window the application has open - which is every window it registered by showing,
including windows owned by another one.

```json
{"id":6,"cmd":"window.list"}
```

```json
{"id":6,"result":{"windows":[
  {"id":"w1","title":"Kolvir - Win32","state":"normal","shown":true,
   "clientSize":{"width":1280,"height":820},
   "location":{"x":0,"y":0},
   "minimumClientSize":{"width":820,"height":716},
   "maximumClientSize":null,
   "resizable":true,"topMost":false,
   "hasMenuBar":true,"ownsWindows":true,"ownerId":null,
   "scaleFactor":1,"dpi":96},
  {"id":"w2","title":"Owned Window","state":"normal","shown":true,
   "clientSize":{"width":440,"height":170},
   "location":{"x":0,"y":0},
   "minimumClientSize":{"width":300,"height":130},
   "maximumClientSize":null,
   "resizable":true,"topMost":false,
   "hasMenuBar":false,"ownsWindows":false,"ownerId":"w1",
   "scaleFactor":1,"dpi":96}
]}}
```

| Field | Meaning |
|---|---|
| `id` | The server-assigned id. See 5.6. |
| `title` | The title bar text. |
| `state` | `normal`, `minimized`, `maximized` or `fullscreen`. |
| `shown` | True once the window is really on screen. False for one that is registered but has not been shown yet - a window shown before the loop starts, or a connection made during startup. |
| `clientSize` | The client area, in logical pixels. |
| `location` | The top-left corner, in logical screen coordinates. |
| `minimumClientSize`, `maximumClientSize` | The drag limits, in logical pixels. `null` for a limit the backend does not impose - JSON has no infinity, and "no limit" is the fact being asked about. |
| `resizable` | False for a fixed-size window. |
| `topMost` | True for a window kept above the others. Best effort on GTK4, as `Window.TopMost` is. |
| `hasMenuBar` | True when the window shows a menu bar - its own, or the application's. |
| `ownsWindows` | True when at least one other open window is owned by this one. |
| `ownerId` | The id of the window that owns this one, or `null`. |
| `scaleFactor`, `dpi` | The window's display: logical-to-physical, and `96 * scaleFactor`. |

The list is read on the UI thread, so an answer arrives once the loop is free - the same property
`app`'s screen list has, and for the same reason.

**A window that has closed is not listed**, even in the moment before the application has finished
tearing it down. A close asked for while the loop is painting finishes on the next turn - the surface
being painted cannot be destroyed underneath it - so a window can answer `{"closed":true}` and still
be registered for a few milliseconds. The protocol's view of it settles on the answer rather than on
the application's bookkeeping: it is not listed, it is nobody's `ownerId`, it is in nobody's
`ownsWindows`, and its id does not resolve.

### 5.8 `window.get`

One window in more detail: everything `window.list` reports, plus what only makes sense for a single
window.

```json
{"id":7,"cmd":"window.get","window":"w1"}
```

```json
{"id":7,"result":{
  "id":"w1","title":"Kolvir - Win32","state":"normal","shown":true,
  "clientSize":{"width":1280,"height":820},
  "location":{"x":0,"y":0},
  "minimumClientSize":{"width":820,"height":716},
  "maximumClientSize":null,
  "resizable":true,"topMost":false,
  "hasMenuBar":true,"ownsWindows":true,"ownerId":null,
  "scaleFactor":1,"dpi":96,
  "chrome":"system",
  "captionButtons":"none",
  "chromeCapabilities":{"borderless":false,"captionButtons":false,"windowColors":false},
  "hostClientSize":{"width":1280,"height":820},
  "focused":null,
  "hovered":null,
  "overlayCount":0,
  "desync":{"mixed":false,"modes":[]},
  "menu":{"presentation":"kolvir","owner":"window","open":false,"openIndex":null}
}}
```

| Field | Meaning |
|---|---|
| `chrome` | `system` (the platform draws the title bar and frame) or `borderless` (the application owns every visible pixel). |
| `captionButtons` | `platform` when the platform draws the window's caption buttons, `none` when the application does. |
| `chromeCapabilities` | What the backend says it can honour: `borderless`, `captionButtons`, `windowColors`. Read before asking for chrome; a backend that cannot honour it refuses. |
| `hostClientSize` | The size the control tree was laid out at. Normally the same as `clientSize`; different while a resize is deferred to the next loop turn. |
| `focused`, `hovered` | The control with focus and the control under the pointer, each as `{"id":â€¦,"name":â€¦,"type":â€¦}`, or `null`. **A name and a type, not a description**: layer 3 owns the control surface. |
| `overlayCount` | How many controls are painted above the tree. `window.subwindows` lists them. |
| `desync` | Which input modes this window's interactions have arrived in: `modes` is `["virtual"]`, `["native"]` or both, and `mixed` is true when it is both. Section 7 has the rule. |
| `menu` | The menu bar's live state, or `null` when the window shows no bar. `presentation` is `kolvir` (the library draws it) or `native` (the platform does); `owner` is `window`, `application` or `none`; `open` and `openIndex` say whether a drop-down is showing, and are `null` when the bar is the platform's - an application cannot ask AppKit which menu is down, and reporting "closed" would be inventing an answer. |

There is deliberately no scroll state. A scroll position belongs to a control, and reading one from
the window would mean asking a particular control - which is layer 3's surface, not this layer's.

### 5.9 `window.subwindows`

The things a window shows on top of itself. There are two, and the reply reports exactly those
rather than a taxonomy the library does not have.

```json
{"id":8,"cmd":"window.subwindows","window":"w1"}
```

```json
{"id":8,"result":{
  "window":"w1",
  "overlays":[{"index":0,"name":"Panel","id":"the-popup","type":"Kolvir.Panel",
               "bounds":{"x":120,"y":64,"width":240,"height":160}}],
  "ownedWindows":[{"id":"w2","title":"Dialog","shown":true,"overlayCount":0,
                   "children":[{"id":"w3","title":"Nested","shown":true,"overlayCount":0,"children":[]}]}],
  "menuBarPresentation":"kolvir",
  "menuBarOwner":"window"
}}
```

- **`ownedWindows`** are real windows of their own that this window shows on top of itself. They
  nest: a dialog owned by a dialog appears under the first one's `children`, and the list is as deep
  as the application's ownership chain. Each carries its id, title, whether it is shown, how many
  overlays it has, and its own children. They are also in `window.list` - both questions are real and
  a script should not have to walk one to answer the other.
- **`overlays`** are the controls painted above the tree and hit tested before it. That is where a
  popup lives when the platform gives it no window of its own, and a popup is what a menu drop-down,
  a context menu and a tooltip bubble all are - so those three arrive here, as controls, with an
  index, a name, an id, a type and bounds. **The public surface does not say which kind each one is**,
  and this command does not invent the distinction: a client that needs the kind has to ask the
  control, which is layer 3.
- **The menu bar is not a subwindow.** It is either drawn inside the client area by the library (part
  of the host rather than the overlay layer) or owned by the platform. It is reported as
  `menuBarPresentation` and `menuBarOwner` so a script knows which, and `window.menu` reports its
  contents.

### 5.10 `window.menu`

The window's menu bar as a tree.

```json
{"id":9,"cmd":"window.menu","window":"w1"}
```

```json
{"id":9,"result":{
  "window":"w1",
  "menuBar":{
    "presentation":"kolvir",
    "owner":"window",
    "menus":[
      {"path":"0","text":"&View","displayText":"View","mnemonic":"V","items":[
        {"path":"0.0","text":"&Theme","displayText":"Theme","enabled":true,"checked":false,
         "default":false,"separator":false,"submenu":true,"control":false,"shortcut":null,
         "items":[
           {"path":"0.0.0","text":"&Appearance","displayText":"Appearance","enabled":true,
            "checked":false,"default":false,"separator":false,"submenu":true,"control":false,
            "shortcut":null,"items":[
              {"path":"0.0.0.0","text":"&Dark Mode","displayText":"Dark Mode","enabled":true,
               "checked":false,"default":false,"separator":false,"submenu":false,"control":false,
               "shortcut":"Ctrl+D","items":[]}
            ]}
        ]}
      ]}
    ]
  }
}}
```

**Which bar is authoritative: the model, for every presentation mode.** The reply is built from
`Window.MenuBar`, falling back to the application's own bar, because the presentations are built from
it rather than the other way round - the library's own bar draws the same `MenuBar` object inside the
window, and the macOS backend mirrors the active window's bar into the system bar AppKit owns. The
reply names which of the two the window is showing in `owner` (`window` or `application`) and who
draws it in `presentation` (`kolvir` or `native`), so a client reading a macOS transcript knows it is
looking at the bar the system will show.

| Field | Meaning |
|---|---|
| `bar.presentation` | `kolvir` or `native`: who draws the bar. The system bar on macOS is the platform's whatever was asked for. |
| `bar.owner` | `window` when the window carries its own bar, `application` when it inherits the application's. |
| `menus[].path` | The menu's index in the bar, as a string - `"0"`. |
| `menus[].text` | The label as written, with `&` marking the mnemonic. |
| `menus[].displayText` | The label as drawn, with the marker removed. |
| `menus[].mnemonic` | The character the label marked, upper-cased, or `null`. |
| `items[].path` | The item's index path: `"0"`, `"0.2"`, `"0.2.1"`. `MenuItem` has no id, so this is its address and the text beside it is what a script checks it against. |
| `items[].enabled`, `checked`, `default` | Live state, read at the moment of the request. |
| `items[].separator` | True for a divider. A separator is an item, so paths do not shift when one is present. |
| `items[].submenu` | True when the item opens a submenu rather than running a command itself. |
| `items[].control` | True for a row that hosts a control instead of a label. |
| `items[].shortcut` | The accelerator hint a presentation draws, or `null`. |
| `items[].items` | The submenu's items, always present - an empty array for a leaf. |

`menuBar` is `null` for a window that shows no bar.

### 5.11 `window.action`

The window-management verbs. In this build they are **virtual**: they go through the window's own
properties and methods - `Window.State`, `Location`, `ClientSize`, `Title`, `Activate()`,
`Close()` - on the UI thread, so they work with no display, no pointer and no window manager.

```json
{"id":10,"cmd":"window.action","window":"w1","action":"minimize"}
{"id":11,"cmd":"window.action","window":"w1","action":"move","x":120,"y":64}
{"id":12,"cmd":"window.action","window":"w1","action":"resize","width":640,"height":480}
{"id":13,"cmd":"window.action","window":"w1","action":"set_title","title":"Renamed by a script"}
```

| `action` | What it does | Request fields |
|---|---|---|
| `close` | Closes the window, running the application's closing handlers; one may cancel it. | - |
| `minimize` | `Window.State = Minimized`. | - |
| `maximize` | `Window.State = Maximized`. | - |
| `restore` | `Window.State = Normal`. | - |
| `activate` | Brings the window forward and gives it focus. | - |
| `deactivate` | **Not performed by this build** - see below. | - |
| `move` | Moves the window to a logical screen position. | `x`, `y` |
| `resize` | Sets the client area, in logical pixels. Both must be greater than zero. | `width`, `height` |
| `set_title` | Sets the title bar text. It may be empty. | `title` |

```json
{"id":10,"result":{
  "window":"w1","action":"minimize","closed":false,"state":"minimized","shown":true,
  "title":"Kolvir - Win32",
  "clientSize":{"width":1280,"height":820},
  "location":{"x":0,"y":0}
}}
```

The reply reports what the window looked like once the action had been applied, so a test asserts the
change from the same line that made it; `closed` says whether the window is still open, and a close
that a closing handler cancelled answers `false`. A closed window reports only
`{"window":â€¦,"action":"close","closed":true}` - there is nothing left to describe - and from that
answer on it is gone: not in a listing, not anyone's child, and its id answers `unknown_window`.

**`mode_not_supported` is the rule that keeps the two modes honest, and layer 4 did not give window
management a second one.** An optional `mode` field - `virtual` or `native` - says which semantics the
request wants; omitted, it is the session's own default from `hello`. A request for `native` is
answered `mode_not_supported` rather than quietly performed the virtual way - including when the
session's default mode is `native` and the request says nothing - because a script must never get a
different meaning than the one it asked for.

The reason there is no native form is worth stating, because "layer 4 will add it" was the reason for
a while and it is now the wrong one. **`Window.State`, `Location`, `ClientSize`, `Title`, `Activate`
and `Close` are already the backend's own platform calls**: on Win32, `State = Minimized` is
`ShowWindow(hwnd, SW_MINIMIZE)`, and `Close` runs the application's closing handlers and then the
platform's teardown. So on a real backend the action this command performs *is* the window-manager
action, and the only thing a second path built on `WM_SYSCOMMAND` would add is another owner for the
bookkeeping the library already does. `input` and `shot` are where the two modes genuinely differ, and
those two have both.

**`deactivate` answers `unsupported_action`.** The public API has no way to deactivate a window: focus
is moved by activating the window that should have it, which is what `activate` on that window
expresses. The gap is named in the reply rather than worked around, because a command that reached
past the window's own surface into a backend would not be the virtual action it claims to be.

**These commands do not wait for a frame.** D4's rule that a mutating command returns the frame it
settled at does not survive a minimise, a close or a deactivate: those windows paint nothing further,
so waiting would turn a successful action into `sync_timeout`. The action reports the state it
observed the moment it finished, and the script's own `sync` is what waits for the change to reach
the screen. That `sync` (section 5.4) now succeeds against a window the platform will not paint, by
ticking and then rendering it, and says which happened in `painted` and `forced` - so the sequence a
script should write, action and then `sync`, gets it a picture of a minimised window rather than a
timeout. What does not change is the action itself: it still does not wait, because it would still be
waiting for a frame nobody promised, and the caller is better served by a frame that tells it exactly
what it got.

### 5.12 Addressing a control

Every control command takes the control it acts on in one of two ways, and never both:

| Request field | Meaning |
|---|---|
| `control` | A control id, as `tree` reports it - `"c1"`, `"c2"`, â€¦ |
| `controlName` | The control's `Name`, matched ordinally and exactly as the application wrote it. A request that names a control this way must also say where to look: `window` or `windowTitle`. |

```json
{"id":20,"cmd":"control.props","control":"c2","action":"get"}
{"id":21,"cmd":"control.props","window":"w1","controlName":"input","action":"get"}
```

The rules are the window layer's, for the same reasons. **An id is assigned by the server and never
derived from a position**: it is `c1`, `c2`, â€¦ in the order controls are first sighted, it is kept
for as long as the control is alive, and it is never handed to another one - so an id a script holds
can never quietly come to mean a different control. Ids are per server, so a transcript from one
connection is meaningful in another, and they outlive no process.

A tree numbers its own root first, so the first `tree` of a window answers `c1` for the window's
root and numbers the rest in a pre-order walk of that reply.

`controlName` is refused with `ambiguous_control` when the tree holds two controls of that name,
rather than resolved to the first: the application may give two controls the same `Name`, and driving
the wrong one silently is the worst failure a UI test can have. The id is what to use instead.

Layering on top of layer 2's rule: **a control whose type the generator did not cover still answers.**
It reports the `Control`-level surface, and `control.props list` says `"covered":false` with a note
saying why. That is the designed floor, not an error.

#### A control that is not in a tree

A control can be removed from its parent and added back later. While it is out, its **id still
resolves** - the server is holding the object, so answering `unknown_control` would be a lie about
something it can see - and what each command does with it is a single rule, applied by all four:

| Command | For a control that is in no tree |
|---|---|
| `tree` | `control_detached`. A tree reports positions in window coordinates, and there is no window to be positioned against. |
| `control.props` `list`, `get` | **Works.** The control exists, its type is what it is, and its properties are its own. |
| `control.props` `set` | `control_detached`. A write returns the frame it settled at, and a control that is in no tree has nothing that paints one. |
| `control.action` `focus`, `blur` | `control_detached`. There is no host to take focus. |
| `events.subscribe`, `events.unsubscribe` | **Works**, and the subscription survives the detach. See 5.16. |

`tree` of a *window* does not list a detached control, because it is not in that window's tree any
more. A control addressed by `controlName` is found by searching a window's tree, so a detached
control is not findable that way - an id is a handle the server gave out, a name is a search.

**A control the application has collected is a different answer.** Ids are held weakly: when nothing
holds a control any more it is collected, its id stops resolving, and the answer is `unknown_control` -
whose message says what that means. Ids are taken from a counter that only goes up and are never
reused, so an id that stops resolving never starts naming something else: a stale id fails permanently
instead of silently retargeting.

### 5.13 `tree`

The control tree under a window or under a control.

```json
{"id":22,"cmd":"tree","window":"w1","depth":3}
{"id":23,"cmd":"tree","control":"c4"}
```

```json
{"id":22,"result":{
  "window":"w1","depth":3,"nodes":3,"truncated":false,
  "root":{
    "id":"c1","name":"root","type":"Kolvir.Panel",
    "bounds":{"x":0,"y":0,"width":480,"height":240},
    "parentBounds":{"x":0,"y":0,"width":480,"height":240},
    "visible":true,"enabled":true,"inert":false,"childCount":2,
    "children":[
      {"id":"c2","name":"greeting","type":"Kolvir.Label",
       "bounds":{"x":0,"y":0,"width":72,"height":18},
       "parentBounds":{"x":0,"y":0,"width":72,"height":18},
       "visible":true,"enabled":true,"inert":false,"childCount":0,"children":[]}
    ]
  }
}}
```

| Field | Meaning |
|---|---|
| `id` | The server-assigned control id. See 5.12. |
| `name` | The control's `Name`, or `""` when the application assigned none. |
| `type` | The control's full type name. |
| `bounds` | The control's rectangle in the window's coordinates. |
| `parentBounds` | The same rectangle in its parent's client coordinates - what the control actually stores. |
| `visible`, `enabled`, `inert` | The **effective** flags: this control's own state combined with everything above it. A control inside a hidden panel reports `visible:false`, which is the question a script is asking. |
| `childCount` | How many children the control has, whether or not they were walked. |
| `children` | The children, walked as far as `depth` allows. |
| `depth` | The depth the walk used, after the cap below. |
| `nodes` | How many nodes the reply describes. |
| `truncated` | True when a bound stopped the walk, so a partial tree never looks whole. |

Optional request field: `depth`, a whole number of levels, zero or greater; it defaults to 3 and is
capped at 64. A **node cap of 2,000** bounds the reply as well, so a tree whose size the application
decides - a list with ten thousand rows - cannot produce a response large enough to exhaust a client.

Only the control tree is walked. Overlays are a separate layer and `window.subwindows` reports them,
so including them here would mean inventing a parent for controls that have none.

`"control":"c4"` roots the walk at a control that is in a tree. A control that has been removed from
its parent answers `control_detached`, because a report of positions in window coordinates needs a
window (5.12).

### 5.14 `control.props`

The descriptor table for one control, its current values, and a write.

```json
{"id":24,"cmd":"control.props","control":"c2","action":"list"}
{"id":25,"cmd":"control.props","control":"c2","action":"get","names":["Text","Dock"]}
{"id":26,"cmd":"control.props","control":"c2","action":"set","property":"Text","value":"Set by a script"}
```

`list`:

```json
{"id":24,"result":{
  "control":"c2","type":"Kolvir.Label","accessor":"Kolvir.Label","covered":true,
  "properties":[
    {"name":"AutoSize","type":"bool","readable":true,"writable":true,"kind":"boolean"},
    {"name":"Dock","type":"DockStyle","readable":true,"writable":true,"kind":"enum"},
    {"name":"Tag","type":"object?","readable":true,"writable":true,"kind":"unsupported"}
  ],
  "events":["click","mouseDown","textChanged"]
}}
```

`get`:

```json
{"id":25,"result":{
  "control":"c2","type":"Kolvir.Label","accessor":"Kolvir.Label","covered":true,
  "values":{"Text":"Hello, Kolvir.","Dock":"Top"}
}}
```

`set`:

```json
{"id":26,"result":{
  "control":"c2","type":"Kolvir.Label","accessor":"Kolvir.Label","covered":true,
  "property":"Text","value":"Set by a script","frame":2
}}
```

| Field | Meaning |
|---|---|
| `type` | The control's own type. |
| `accessor` | The generated accessor that answered. Equal to `type` when the type is covered, and `Kolvir.Control` when it is the floor. |
| `covered` | False when the accessor is the floor, i.e. this build has no generated table for this control's type. |
| `properties[].kind` | `boolean`, `number`, `string`, `enum`, `color`, `size`, `point`, `rect`, `union` or `unsupported`. |
| `properties[].readable`, `writable` | Whether the property has a public getter / setter. A property with a private setter is readable and not writable, and a write is refused with `property_not_writable` rather than doing nothing. |
| `events` | The event names `events.subscribe` accepts for this control. |
| `names` | Optional, on `get`: the properties to read. Absent means every property - with one defect in this layer worth knowing about, recorded in `AUTOMATION-PLAN.md`'s Open section: a control with no maximum size holds `PositiveInfinity` in `MaximumSize`, which JSON cannot carry, so an unqualified `get` answers `internal_error`. Name the properties you want. |
| `frame` | On `set`: the frame the change settled at. |

**`set` writes on the UI thread and then settles, exactly as `sync` does.** D4's rule survives here for
the reason it does not survive `window.action`: a window that is written to stays on screen and paints,
so settling is the difference between reading the model and reading the screen. It goes through the
same settle `sync` uses, which means the forced path as well: a window the platform will not paint - a
minimised one, say - is rendered rather than waited for, and the reply then carries `painted` and
`forced` beside `frame`, so a script can tell a frame the application drew from one this feature
rendered. A window that *could* paint and does not is still `sync_timeout`, with the write already
done. Section 5.4 has the whole of that decision.

**`list` and `get` work on a control that is not in a tree; `set` does not.** The control exists and
its properties are its own, so reading it is honest. Writing it is not, because the write's contract is
the frame it settled at and there is no window to paint one; it answers `control_detached` (5.12).

**Values are converted by generated code, never reflected.** The families above are what can cross the
wire:

| Family | Read | Write |
|---|---|---|
| `boolean` | `true` / `false` | `true` / `false` |
| `number` | a JSON number, or `null` for a non-finite float | a JSON number |
| `string` | a string, or `null` | a string, or `null` |
| `enum` | the member's name, or a number when no member holds the value | the member's name, or a number |
| `color` (`SKColor`) | `{"r":â€¦,"g":â€¦,"b":â€¦,"a":â€¦}` | the same object with `a` optional, or `"#RRGGBB"` / `"#AARRGGBB"` |
| `size` (`SKSize`) | `{"width":â€¦,"height":â€¦}` | the same |
| `point` (`SKPoint`) | `{"x":â€¦,"y":â€¦}` | the same |
| `rect` (`SKRect`) | `{"x":â€¦,"y":â€¦,"width":â€¦,"height":â€¦}` | the same |
| `union` | `{"case":"SKColor","value":{â€¦}}`; the payload-less arm reports `"value":null` | the same, or the bare string `"inherit"` when the union has an `InheritedValue` case |
| `unsupported` | `{"$unsupported":"TypeName"}` | refused with `unsupported_value` |

**`$unsupported` is a fact, not a failure.** A property whose declared type has no generated
conversion - `Control.Tag`, which is `object`, is the canonical one - is still listed, is still
readable, and on read answers the object above rather than a guess or a missing key. On write it is
refused with a typed error, because a property that quietly kept its old value is the worst answer a
test can get.

**A union reports its case and that case's value**, and accepts `"inherit"` on write wherever the
union has an `InheritedValue` case - which is the union's own spelling of "nothing was assigned here",
so a script can put a control back to inheriting the colour or font above it without knowing a
sentinel type name.

### 5.15 `control.action`

The verbs a script can perform on one control that are not a property write.

```json
{"id":27,"cmd":"control.action","control":"c3","action":"focus"}
{"id":28,"cmd":"control.action","control":"c3","action":"blur"}
```

```json
{"id":27,"result":{"control":"c3","action":"focus","focused":true,"frame":4}}
```

| `action` | What it does |
|---|---|
| `focus` | Gives the control focus, through the host's own `SetFocus`. |
| `blur` | Removes focus from the control if it has it, and does nothing otherwise. |

**Clicking and typing are not here.** They are input, they arrive in layer 4, and they mean something
different in each of its two modes; a `click` that meant "virtual click" in this layer would be a
promise the native mode could not keep. Like a property write, both actions return the frame the
change settled at.

**Both need the control to be in a window.** A control that has been removed from its parent has no
host to take focus from and nothing that paints the frame the reply reports, so it answers
`control_detached` (5.12) rather than pretending either worked.

**Both settle the same way as a property write does**, including the forced path: a focus change on a
window the platform will not paint returns a rendered frame with `painted` and `forced` beside it,
rather than a timeout that would say the application was slow when it was not.

### 5.16 `events.subscribe` and `events.unsubscribe`

Make a control's events arrive on this connection, and stop one.

```json
{"id":29,"cmd":"events.subscribe","control":"c2","event":"textChanged"}
{"id":30,"cmd":"events.subscribe","control":"c2","event":"textChanged","subscriptionId":"mine"}
{"id":31,"cmd":"events.unsubscribe","subscriptionId":"s1"}
```

```json
{"id":29,"result":{"control":"c2","event":"textChanged","subscriptionId":"s1","subscribed":true,"subscriptions":1}}
{"id":30,"result":{"control":"c2","event":"textChanged","subscriptionId":"mine","subscribed":true,"subscriptions":2}}
{"id":31,"result":{"control":"c2","event":"textChanged","subscriptionId":"s1","unsubscribed":true,"subscriptions":1}}
```

| Field | Meaning |
|---|---|
| `subscriptionId` | Optional on subscribe: the id to know this subscription by. Absent, the server generates one. The reply **always** reports the id in force. |
| `subscriptionId` | Required on unsubscribe, and the only thing it accepts. |

**A `(control, event)` pair is not an address.** A client may hold several subscriptions on one pair,
so the pair cannot name one of them: it has to pick, and picking is the silent choice this layer
refuses to make. The id can.

* **A client id that is already live on this connection is refused with `duplicate_subscription`**,
  never silently substituted. Replacing the existing subscription would cancel one the client still
  believes it holds, and the symptom would be events that stop arriving for no stated reason.
* **A server-generated id is `s1`, `s2`, â€¦** from a counter that only goes up, and the generator steps
  past any id a client happens to have chosen - so the two namespaces cannot meet, and a generated id
  is never handed out twice.
* **Unsubscribing an id that is not live is `unknown_subscription`**, not a success. A client that has
  lost track needs to know. That includes an id whose subscription the server ended: see the terminal
  notification below, whose whole value is that the server's state and the message agree.

The accepted event names are the ones `control.props list` reports for that control - the
`Addâ€¦Handler` pairs the generator found on its type - and a name that is not one is answered
`unknown_event` with the list it could have asked for.

A notification for an event is one line, with no `id`:

```json
{"event":"control","data":{"control":"c2","event":"textChanged","subscriptionId":"s1","args":{}}}
{"event":"control","data":{"control":"c5","event":"mouseMove","subscriptionId":"mine","args":{
  "location":{"x":12,"y":30},"button":"Left","modifiers":"None","clickCount":1,"delta":0,"handled":false}}}
```

| Field | Meaning |
|---|---|
| `data.control` | The control that raised the event, by its id. |
| `data.event` | The event name, as it was subscribed to. |
| `data.subscriptionId` | **The subscription this notification belongs to.** Two subscriptions on one control produce two notifications. |
| `data.args` | The generated argument writer's output. An argument type the generator does not know is reported as `{"$unsupported":"TypeName"}` rather than guessed at. |

#### When a subscription ends

**There are exactly two ways: the client unsubscribes it, or the connection ends.** Nothing else ends
one.

* **A control leaving the tree does not end it.** A control can leave and come back - a row scrolled
  out of view and back in, a panel swapped out and restored - and a client that subscribed before the
  removal expects the events after it. The subscription, its handler and its id all survive; what
  stops, while the control has no window, is delivery, because a detached control has no window
  coordinates and no dispatch to report against.
* **A control being collected does end it**, because there is no longer anything to observe. The
  server says so (below) rather than letting events quietly stop.
* **The connection ending ends all of them**, so a client that crashes mid-run does not leave the
  application pushing events into a socket nobody reads.

**Subscription ids are never reused either**, for the same reason control ids are not: a client that
holds `s7` and receives nothing for it has a permanent fact, not a handle that may later mean a
different subscription.

#### A subscription the server ends

When the control a subscription observes is collected - the application dropped it and nothing else
held it - the subscription is retired and one line is queued for the client:

```json
{"event":"subscriptionEnded","data":{"subscriptionId":"s1","reason":"control_collected"}}
```

| Field | Meaning |
|---|---|
| `data.subscriptionId` | Which subscription is no longer active. |
| `data.reason` | Why it ended. `control_collected` is the only reason version 1 emits; the field exists so other endings can use this shape without a new message. |

The message is about the *subscription*, not about the control, because the client's model is the set
of subscriptions it holds. It is emitted **after** the subscription has been dropped from the
connection's table, so an `events.unsubscribe` for that id afterwards answers `unknown_subscription`:
the message and the server's state agree.

It is delivered by two mechanisms, and their difference matters:

* **The sweep is the reliable half.** Before answering any request, the connection checks each of its
  subscriptions against the control it was made on. A client that is still scripting therefore always
  finds out, within one request, with no dependence on garbage collection timing.
* **The finalizer is the best-effort half**, for a client that has gone quiet. A tracker attached to the
  control through a `ConditionalWeakTable` becomes collectible when the control does, and its finalizer
  queues the notification. Finalizers may never run at process exit and their timing is unspecified, so
  this is a courtesy and not a guarantee - which is exactly why the sweep exists and why the protocol
  never presents a quiet timeout as sufficient evidence that nothing happened.

A client with subscriptions on that control in another connection is told on that connection, about
its own ids, and nothing else: the notification concerns only the subscriptions it is about.

**A server never watches a control nobody subscribed to.** The tracker is created by the first
subscription on a control and dropped when the last one on that connection ends, so an unfollowed
control that is collected is collected silently, and a connection that stops watching a control stops
keeping anything alive.

**And nothing about a subscription keeps the control itself alive.** The subscription holds the
control weakly: observing an application is not a reason to pin one of its objects. `tree` is where a
control the application still holds is found; a subscription is not a place it is kept.

**Pointer-position events are coalesced to one notification per frame, per subscription.** `mouseMove`
is the event that qualifies: a drag produces far more moves than the application paints frames, and
forwarding every one of them would fill the socket with positions the application has already replaced.
The rule is per subscription and per frame - two subscriptions on one control produce two notifications
per frame, one each, because coalescing across subscriptions would silently drop one client's interest
in favour of another's. `mouseWheel` is deliberately **not** coalesced: its notification carries a
delta, and dropping one would drop scroll distance the script asked for.
### 5.17 `wait`

Block until a predicate holds or a timeout expires, and answer with the predicate's final reading
either way. This is the primitive that makes a script deterministic when the change it is waiting for
is the application's rather than its own.

```json
{"id":31,"cmd":"wait","frame":10}
{"id":32,"cmd":"wait","control":"c2","property":"Text","equals":"Settled"}
{"id":33,"cmd":"wait","control":"c2","exists":false}
{"id":34,"cmd":"wait","window":"w1","state":"maximized"}
```

```json
{"id":32,"result":{"predicate":"property","satisfied":true,"frame":3,"elapsedMs":12,"value":"Settled"}}
```

| Predicate | Request fields | `value` when the wait ends |
|---|---|---|
| A frame has been painted | `frame`, the count | The frame count now. |
| A control exists, or is gone | `control` (an id), or `controlName` and the window, plus `exists`: `true` or `false` | Whether it was there. |
| A property equals a value | `control`, `property` and `equals` | The property's final value, whatever it was. |
| A window is in a state | `window` or `windowTitle`, and `state` | The state, or `null` when the window is gone. |

`equals` is compared structurally against the property's current value as the wire reports it, so
`{"x":0,"y":0}` matches however it was written and `1` matches `1.0`.

Optional request field: `timeoutMs`, as `sync` takes it; it defaults to the application's configured
sync timeout and is capped at 30,000 ms.

**A timeout is an answer, not an error.** The reply reports `satisfied:false` and the reading the
predicate had when it gave up, so a script learns what it was looking at rather than only that it
failed - "the value never became 5" and "the value was 4" are different facts, and the second one is
usually the bug report. Exactly one predicate is named per request; two conditions are two waits.

### 5.18 `input`

Pointer, keyboard and text, in either mode, addressed to a control or to a window.

```json
{"id":40,"cmd":"input","action":"click","window":"w1","controlName":"go"}
{"id":41,"cmd":"input","action":"click","window":"w1","x":40,"y":22}
{"id":42,"cmd":"input","action":"doubleClick","window":"w1","controlName":"row"}
{"id":43,"cmd":"input","action":"drag","window":"w1","controlName":"editor","x":2,"y":14,"to":{"x":140,"y":14}}
{"id":44,"cmd":"input","action":"wheel","window":"w1","controlName":"scroller","x":150,"y":100,"delta":-144}
{"id":45,"cmd":"input","action":"keyDown","window":"w1","key":"D","modifiers":"Control"}
{"id":46,"cmd":"input","action":"keyUp","window":"w1","key":"D","modifiers":"Control"}
{"id":47,"cmd":"input","action":"text","window":"w1","controlName":"editor","text":"typed by a script"}
{"id":48,"cmd":"input","action":"leave","window":"w1"}
{"id":49,"cmd":"input","action":"contextMenu","window":"w1","x":40,"y":22}
```

```json
{"id":40,"result":{
  "action":"click","mode":"virtual","window":"w1","control":"c2",
  "point":{"x":240,"y":120},
  "frame":12,"settled":true,
  "desync":{"mixed":false,"modes":["virtual"]}
}}
```

| `action` | What it does | Request fields |
|---|---|---|
| `move` | Moves the pointer, with no button held. | the point |
| `click` | Moves, presses and releases. | the point, `button` |
| `doubleClick` | The same with the press counted as the second of two. | the point, `button` |
| `drag` | Moves, presses, moves through four intermediate positions, releases. | the point, `to`, `button` |
| `wheel` | Moves, then turns the wheel. | the point, `delta` |
| `contextMenu` | Moves, then presses and releases the right button. | the point |
| `leave` | The pointer left the window. | - |
| `keyDown`, `keyUp` | A key's press or release. | `key`, `modifiers` |
| `text` | Types characters at the caret of whatever has the focus. | `text` |

| Field | Meaning |
|---|---|
| `window`, `windowTitle` / `control`, `controlName` | **One** target, exactly as sections 5.6 and 5.12 say. A control names its own window, so the two forms do not combine. |
| `x`, `y` | A point, in **logical pixels of what the request names** - the window's client area, or the named control's own client area. Optional for a control, where it defaults to the control's centre; required for a window, whose client area has no centre a click can be assumed to mean. |
| `to` | A drag's end point, `{"x":…,"y":…}`, in the same space as `x` and `y`. Required for `drag`. |
| `delta` | A wheel turn, in logical pixels, not zero. Positive scrolls toward the start of the content. |
| `key` | The `Key` member name, matched case-insensitively: the letters `A` to `Z`, the digits `D0` to `D9`, and `Tab`, `Enter`, `Space`, `Escape`, `Backspace`, `Delete`, `Left`, `Right`, `Up`, `Down`, `Home`, `End`, `PageUp`, `PageDown`. Case is not part of a key - `a` and `A` are one physical key and Shift is a modifier. |
| `modifiers` | A set, as a string: `"Control"`, `"Shift"`, `"Alt"`, `"Control,Shift"`. `,`, `\|` and `+` all separate. |
| `button` | `left` (the default), `right` or `middle`. |
| `mode` | `virtual` or `native`, per request. Omitted, it is the session's default from `hello`. |
| `timeoutMs` | How long to wait for the frame the input settled at, as `sync` takes it. |

| Reply field | Meaning |
|---|---|
| `action`, `mode`, `window`, `control` | What was performed, in which mode, on what. |
| `point`, `to` | Where it landed and where a drag ended, in the host's **logical** pixels. A control's centre resolved for you is reported here, so a script can see where its click went. |
| `screen` | Native only: where the pointer was moved to, in **physical screen pixels**. The one number in the protocol in that unit, and the one to check against a fractionally-scaled display. Both platforms reach it differently and report it the same way - Windows' `ClientToScreen` answers in pixels, and on macOS the global display point the event carried is multiplied by the window's `scaleFactor` - so a script compares this against a display's pixel geometry on either of them. |
| `delta` | For `wheel`: the distance actually delivered. Virtual delivers what was asked; native carries whole notches, so a delta that is not a multiple of one is delivered as the nearest whole number of them and reported as such. |
| `characters` | For `text`: how many UTF-16 code units were **sent**, not how many landed - see below. |
| `key` | For `keyDown` and `keyUp`: the key, by its own name. |
| `handled` | For `keyDown`, `wheel` and `contextMenu`: the host's own answer to "did anything consume it". Absent for the actions that have no such answer. |
| `frame`, `settled` | The frame count the input settled at, and whether that frame arrived. |
| `painted`, `forced` | Present together only when the frame came from a render rather than a paint, in the same shape `sync` uses. A client that cannot tell them apart cannot tell a run that happened on screen from one that did not. |
| `desync` | Section 7's mixed-mode report for this window, which the input has just contributed to. |

**A click is a move, a press and a release, in both modes.** That is what a person's click is. A press
alone would land on the right control and leave the window's `hovered` disagreeing with it, which is
the divergence section 7 asks this layer not to create by accident.

**`text` goes to whatever has the focus, and with nothing focused it goes nowhere.** `virtual` calls
`UiHost.ProcessTextInput`, which routes to the focused control's text sinks and then to the focused
control; `native` sends the same characters through `SendInput`'s unicode path, and the window the
focus is in decides what to do with them. Neither mode can say what was *inserted*: the characters
reached the application, and whether a field wanted them is the application's business, exactly as
with a real keyboard. So the reply reports `characters`, the count it sent, rather than pretending to
report an insertion it cannot see - a script that means one particular field clicks it first, and
`control.props` reads `IsFocused` and `Text` back. A `text` that reached an application with no focus
is a legitimate no-op and not an error.

**This command waits for a frame, through the same settle as `sync` and `control.props set`.** D4's
rule is that a command that causes a repaint returns the frame it settled at, and `click` followed by
`shot` must not race - so the wait happens before the reply, and it is `FrameSync`'s rather than this
command's, so "the frame it settled at" means one thing everywhere. That includes the forced path: an
input aimed at a window the platform will not paint - minimised, or a window created outside the
application's own list - gets a rendered frame, reported with `painted` and `forced`, instead of
waiting out a timeout for a paint that was never coming. It asks for `force: false` on purpose: a
visible window really does paint its own response to an input, and a render there would report a tree
the compositor is about to draw rather than the frame that was presented.

**A genuine missing frame is still an answer.** An input that nothing handles paints nothing, and
answering `sync_timeout` would make a script believe its key never arrived, so the wait gives up and
the reply says `settled:false` with the frame count it saw. That can only happen for a window that
could have painted and did not, which is the case `sync` also refuses to soften - and it is the
difference from `control.props set`, where the repaint is the whole point of the write.

**Addressed to a window, a point is window-client; addressed to a control, it is that control's.** A
control's own coordinates are usually what a script has - a text selection is from column 2 to column
140 of the text box, not of the window - so the conversion into the host's space is the command's job
and `ClientToHost` is what does it, zoom included. A request that names a control and gives no point
gets the control's centre.

**A control in a popup is addressable virtually and refused natively.** A popup has a host of its own,
and where that host sits inside the window is not part of the public surface; the virtual path
addresses the popup's host directly and needs no conversion, and the native one answers
`native_unavailable` rather than guessing a screen point.

### 5.19 `shot`

A window or a control as a PNG, in either mode.

```json
{"id":60,"cmd":"shot","window":"w1"}
{"id":61,"cmd":"shot","window":"w1","controlName":"chart"}
{"id":62,"cmd":"shot","control":"c7","mode":"native"}
```

```json
{"id":60,"result":{
  "window":"w1","mode":"virtual","format":"png",
  "width":1280,"height":820,"bytes":51234,
  "sha256":"1f8a…","scaleFactor":1,
  "chunked":true,"chunks":2,
  "chunk":0,"data":"iVBORw0KGgo…","last":false
}}
```

| Field | Meaning |
|---|---|
| `window`, `control` | What was captured. A control names its own window. |
| `mode` | `virtual` or `native`. |
| `format` | `png`, and the only format this build writes. |
| `width`, `height` | The image's pixels. **Logical** for a virtual shot, **physical** for a native one - see `scaleFactor`. |
| `bytes` | The encoded PNG's length, before base64. |
| `sha256` | A lowercase hex digest of the encoded PNG, so a client can prove its reassembly before decoding it. |
| `scaleFactor` | What one logical pixel of the control tree is worth in this image: `1` for a virtual shot by construction, and the window's own scale natively. It is how a script tells a 1x capture from a 2x one without inferring it from the dimensions. |
| `chunked`, `chunks` | Whether the reply continues past this line, and how many lines it has in total. |
| `chunk`, `data`, `last` | This line's slice: its index from zero, a base64 fragment, and whether it is the final one. **Concatenate the `data` fields in `chunk` order and base64-decode the result**; each `data` is a fragment of one base64 string, not a base64 string of its own. |

**A virtual shot paints the control tree and involves no window and no compositor.** It calls the same
`UiHost.Paint` the headless backend's `RenderTo` and the sample's `--render` use, into an `SKBitmap`
sized to the target, so nothing has to be on screen, visible, attached or focused. A control shot is
that same paint with the canvas translated by the control's position: the subtree lands at the origin
of a surface the control's size, and the surface's own bounds do the clipping. That is why a control
shot is the control's size and not the window's, and why it costs one paint rather than a second
implementation of painting.

**A virtual shot is in logical pixels and a native one is in physical pixels.** A 1280 by 820 window
at 150% is 1280 by 820 virtually and 1920 by 1230 natively. Multiplying the virtual paint by the scale
would mean inventing a device transform for a tree that has none and would still not match what the
screen shows, so the two are reported honestly and `scaleFactor` is how a client reconciles them.

**A shot of something bigger than a line is a continuation.** This is the large-payload mechanism, and
it is the reason section 2 says a reply may be more than one line:

- The line cap is 1,048,576 bytes, and a 1080p PNG in base64 is past it. Raising the cap would let one
  screenshot make the server hold megabytes per client; truncating silently would hand back an image
  that decodes halfway.
- So the reply is `chunks` response lines, each an ordinary response carrying the request's `id` and
  a `chunk` index, the last marked `last:true`. The header is chunk zero, so a single-line reply and a
  chunked one have the same shape and a client never has to special-case the small one.
- Each `data` is at most 262,144 base64 characters - a quarter of the line cap - and a multiple of
  four, so lines are comfortably under it even with their envelope.
- The lines are written immediately after one another and before anything else on that connection,
  so a client reading line by line sees a header and its slices with nothing in between.
- `bytes` and `sha256` are over the whole decoded payload, so `sha256(concat(data)) == sha256` is the
  check that proves the reassembly.

**What a native shot reports when the window cannot give it one.** A native capture asks the platform
for the window's own pixels, and there are four cases where that cannot be a picture. Both platforms
answer them the same way, because a script must not have to know which one it is on:

- **Minimised** answers `native_unavailable` naming the state. On Windows a minimised window has no
  client area to print; on macOS the window server stops drawing it and it leaves ScreenCaptureKit's
  shareable list, so the capture would be a blank image rather than the window. Restore it
  (`window.action restore`) and ask again.
- **Occluded** works on both. Windows asks the window to render itself with `PrintWindow` and
  `PW_RENDERFULLCONTENT`; macOS asks ScreenCaptureKit for that one window rather than for the screen.
  Neither is a screen grab of whatever is on top, which is also why the shot does not need the window to
  be foreground.
- **Off every display** is a window that still exists and no longer intersects a display. Measured on
  macOS 27.2: a window moved 4000 points to the left is clamped to the nearest display edge by the
  platform and captures normally; one that a window server places entirely off every display leaves
  ScreenCaptureKit's shareable list, and the answer is `native_unavailable` naming that rather than a
  blank PNG.
- **Gone** answers `unknown_window`, by the id rule in section 5.6, and a window that closes between the
  resolve and the capture is answered the same way.

**On Windows, the window DC is deliberately not used**, and this repository measured why: the Win32
backend presents through a swap-chain tier, and a swap chain does not paint through GDI, so
`GetDC(hwnd)` returns the class brush - black - while `PrintWindow` returns the frame's real content.

**On macOS, an empty image is a refusal and is reported rather than returned.** Screen Recording is what
lets a capture read a window, and without it macOS produces an empty image instead of failing. So a
capture that comes back with no pixels answers `native_unavailable` naming that permission and the pane
that grants it; it is never encoded into a black PNG that a client could mistake for the window. A
genuinely black window still has opaque pixels, so the two cannot be confused. See section 7 for how the
permission is probed and reported before the request is made.

**The macOS capture is ScreenCaptureKit, and the measurement is why.** The first version of this layer
used `CGWindowListCreateImage` - the call section 9 used to name as "what the Apple path would be" -
resolved at run time, because the macOS 27 SDK marks it `obsoleted in macOS 15.0` and a C file that calls
it does not compile even though the framework still exports it. Run on a Mac, it produced an image whose
bytes were **all zero** for the window the feature exists to photograph. Three measurements on the same
window, at the same moment, settled what that meant:

| Taken by | Result |
|---|---|
| the process that owns the window, `CGWindowListCreateImage` with the window's number | 2560 by 1656, every byte zero |
| the same process, the same call for the compositor's rectangle over it | 2560 by 1656, every byte zero |
| a different process, the same window | content |
| `screencapture` of the same rectangle | content |
| **the owning process, `SCScreenshotManager`** | **2560 by 1656, 99.98% of bytes non-zero** |

So the deprecated call cannot photograph a window whose content the application presents itself, and
`SCScreenshotManager` - ScreenCaptureKit's one-shot capture, macOS 14 and later - can. It is also what
Apple's own header points at, so the measurement and the platform's direction agree. The reply is
unchanged: the same PNG, the same `width`, `height`, `scaleFactor` and continuation chunking, cropped to
the client area the same way. What changed is that it is asynchronous, so the capture blocks on the
completion with a bounded wait and answers `native_unavailable` naming the timeout rather than hanging.

**Three things that were wrong on the way there, each with the measurement that found it.** They are
worth stating because each one is a plain-looking line of interop that fails as something else entirely.

- **A native capture settles first, through the same `FrameSync` that `input` and `sync` use.**
  ScreenCaptureKit lists only windows the window server has seen drawn, so a capture issued after
  `window.list` has reported a window - which is before it has presented anything - said the window was
  "not in the shareable list", which is also what a hidden window looks like. Measured on a freshly
  launched sample: refused at 480 ms, and the identical request behind a `sync` returned 2560 by 1592 at
  815 ms. The settle is `force: false`, so a capture still shows what the compositor drew rather than
  what the feature painted, and its `sync_timeout` is swallowed: Windows can photograph a window nothing
  painted, and macOS has its own sentence for one it cannot.
- **The image is drawn while the filter and content that own its bytes are alive.** A `CGImage` from
  ScreenCaptureKit reads through a surface those two keep alive; drawing it after they were released is a
  use-after-free, and it presented as an intermittent `SIGSEGV` inside `CGContextDrawImage` - about one
  capture in three on a paravirtual display - rather than as an error anyone could read.
- **A hand-built block's literal and descriptor are never freed.** `_Block_copy` duplicates the literal
  but keeps a *pointer* to the descriptor, so freeing either leaves a live copy pointing at freed memory.
  The symptom was a crash afterwards, on a thread that had nothing to do with the capture - CoreGraphics
  in one report, LaunchServices in the next - roughly one run in three, and it went away completely
  (0 crashes in 6 runs, and no new crash reports) when the memory was left alone, at 96 bytes a capture.

**ScreenCaptureKit needs the window number, and there is no public seam to the `NSWindow` that owns it.**
The backend keeps its `NSWindow` `internal`, with `InternalsVisibleTo` for its own tests, and neither
`Window` nor `IWindowBackend` exposes a native handle - deliberately, because a handle is exactly the
platform state the portable surface exists to hide. Widening a backend's public surface for a feature's
benefit is what the cost policy says not to do, so the number is found instead:
`CGWindowListCopyWindowInfo` lists every window with its owner process, its layer and its frame, and the
window being addressed is the entry whose frame top-left and width are the portable `Window`'s own. That
match is exact rather than approximate, because a macOS window has no side borders and so its frame's
width *is* its client area's; the title bar changes the frame's height and not its corner. Two windows of
one process at the same place and size are answered as ambiguous rather than guessed at. The window's
title is deliberately not part of the match: the window server withholds `kCGWindowName` from a process
without Screen Recording, and input must not need that permission to find a window.

The capture is the **client area**, in both modes, because the two have to frame the same thing: a
virtual shot paints the tree, which is the client area, and a native shot that included the platform's
title bar would be a picture a script could not compare with anything.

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
| `unknown_window` | A window command named a window that is not open: an id that was never issued, an id whose window has closed, or a title nothing has. |
| `ambiguous_window` | A request named two or more open windows by one title. Ids are what to use instead. |
| `mode_not_supported` | The request named a mode this build does not perform: `native` for `input` or `shot` on a build with no platform input path - the portable assembly, or Linux, where XTest has no Wayland equivalent - or `native` for `window.action` on any build. Answered rather than approximated. `hello`'s `modes` block listed it as unavailable before the request was sent. |
| `native_unavailable` | This build does perform the mode, but this particular request cannot be performed natively: a permission macOS has not granted this process (Accessibility for input, Screen Recording for a capture), no composited platform window (a headless backend, or one the window server does not list), a minimised window, a window server that returned no image, or a control in a popup whose origin is not public. The message names which - and, when it is a permission, names the System Settings pane that grants it. This is the code that means "fixable", as against `mode_not_supported` which means "not on this platform". |
| `unsupported_action` | `window.action` named an action this build has no public way to perform. The message says what to do instead. |
| `unknown_control` | The request named a control id that does not currently name a live control - never issued, or its control has since been collected - or a name nothing in the named window's tree has. Ids are never reused, so such an id will never start naming a different control; a client whose control was collected learns it from `subscriptionEnded` on its subscriptions. |
| `control_detached` | The command needed the control to be in a window's tree, and it is not: something removed it from its parent. `tree`, `control.props set` and `control.action` answer this; `list`, `get` and the event commands work. See 5.12. |
| `duplicate_subscription` | `events.subscribe` was given a `subscriptionId` that is already live on this connection. Refused rather than replacing the subscription the client still believes it has. |
| `unknown_subscription` | `events.unsubscribe` named an id that is not a live subscription on this connection. |
| `ambiguous_control` | A request named two or more controls by one name in the same tree. Ids are what to use instead. |
| `unknown_property` | `control.props` named a property the accessor set does not describe. The message lists the ones it does. |
| `property_not_writable` | `control.props set` named a property whose setter is not public. |
| `unsupported_value` | A write named a property whose declared type has no generated conversion - including one this build could not write for that particular value. The value is refused rather than guessed at. |
| `unknown_event` | `events.subscribe` named an event the control's accessor set does not have. The message lists the ones it does. |
| `no_accessors` | A property or event command arrived and the application attached no generated accessor set. The message gives the reason, and `hello`'s `accessors` block reported it before the first request. |
| `internal_error` | A command threw. The message names the command and the exception; the connection stays open. |

## 7. The two input modes

Two modes exist, `virtual` and `native`, and **section 5.18 and 5.19 implement both** - with one
platform boundary, stated here rather than discovered by a script:

| Mode | Input | Screenshots | Where it works |
|---|---|---|---|
| `virtual` | Synthesized at the Kolvir level, through the host's own `Process*` entry points, so the control tree reacts exactly as it does to a real device and nothing has to be on screen, visible or focused. | Painted from the control tree into an `SKBitmap`, so the result does not depend on what the compositor is showing. | Everywhere. It is the default for that reason. |
| `native` | Sent through the operating system's own input queue - `SendInput` on Windows, `CGEventPost` at the HID tap on macOS - so the platform's window manager, focus and hotkey handling all see it. | Taken of the window's own pixels - by `PrintWindow` with `PW_RENDERFULLCONTENT` on Windows, by ScreenCaptureKit's `SCScreenshotManager` on macOS. | **Windows, and macOS with its two permissions granted.** Linux answers `mode_not_supported`, because XTest has no Wayland equivalent and a portable Linux path is a design of its own. Neither falls back to virtual. |

| Platform | `native` input | `native` screenshots | What it needs |
|---|---|---|---|
| Windows | yes | yes | A desktop and a window the window manager owns; no permission to grant. |
| macOS | yes | yes | **Accessibility** for input and **Screen Recording** for a capture - two separate grants in two System Settings panes, reported per half in `hello` so a client can see which one is missing. |
| Linux | no | no | Nothing to grant: the platform has no cross-compositor path yet, so the answer is `mode_not_supported` naming the platform. |

`virtual` is the default because it is the one that works on a build machine: no desktop, no visible
window, no permission to synthesize input.

**Where to grant them, on macOS.** Input needs **System Settings > Privacy & Security > Accessibility**:
without it a posted `CGEvent` returns no error and does nothing observable, so a click would look
delivered and be a no-op. A capture needs **System Settings > Privacy & Security > Screen & System Audio
Recording** (called "Screen Recording" on macOS 14 and earlier): without it the window server returns an
empty image rather than failing. Both are asked for by the application's own binary, and **a grant
usually does not reach a process that is already running**, so the refusal says to relaunch. `hello`
probes both - `AXIsProcessTrusted` and `CGPreflightScreenCaptureAccess`, neither of which prompts - and
reports them as `native.input` and `native.screenshots`, each with the sentence that names its pane.

**What "native" means on Windows, in the three places it is not obvious.**


- **Pointer.** The request's point is logical client pixels and the platform wants physical screen
  pixels, so it is multiplied by the window's `scaleFactor` and then passed through `ClientToScreen`,
  which is the platform's own answer to where the client origin is. On a 200% display a click at
  client (40, 40) of a window at (313, 88) lands at physical screen (720, 314), and every native input
  reply reports that number as `screen` so the conversion is checkable rather than assumed.
  `Window.LogicalToScreen` is deliberately *not* used: it adds the point to `Window.Location`, which is
  the **frame's** top-left, so a point put through it lands on the title bar.
- **Keys and modifiers.** A key is sent as a scan code and a virtual-key code together, with
  `KEYEVENTF_EXTENDEDKEY` for the keys that need it. A modifier is not data on Windows - the
  application reads `GetKeyState` - so the modifiers are really pressed before the key and released
  after it, in the order a person would use, which is also what makes a hotkey table see them.
- **Text** goes through `SendInput`'s unicode path, two events per UTF-16 code unit, so it is
  independent of the keyboard layout and of whatever modifiers happen to be down.

**What "native" means on macOS, in the five places it is not obvious.**

- **Pointer, and the three coordinate systems.** A request's point is logical client pixels, measuring
  from the client area's top-left and growing down. `CGEventPost` takes its mouse location in
  **CoreGraphics' global display space**: origin at the top-left of the *main* display, `y` growing
  down, and measured in **points** rather than pixels - so a 1440-point display is 1440 wide there and
  2880 pixels wide on a 2x panel. AppKit's own geometry is the third system and the one that disagrees
  most: bottom-left origin, `y` growing up, and a secondary display to the left of the main one at a
  negative `x`. A client point therefore becomes a global point by adding it to the client area's
  origin - the window's frame top-left plus the title bar's height, both in points - and by scaling
  nothing at all. The backing scale enters only where pixels do: a capture's dimensions, and the
  `screen` figure this command reports. The whole conversion is `MacCoordinateSpace` in the source and
  it is asserted by arithmetic in the suite, on a 2x display, on a non-integral scale and on a display
  not at the origin.
- **Keys, and the modifier the protocol does not have.** A key is a `CGKeyCode`, which is an ANSI
  *position* - A is 0x00, S is 0x01, Z is 0x06, and they are not in alphabetical order. A modifier is a
  key that is really down: a `kCGEventFlagsChanged` event for the modifier's own key code, plus the
  flag on the key event, which is what an application reading `NSEvent.ModifierFlags` and a global
  hotkey table both compare against. **`modifiers:"Control"` is Control (^), not Command (⌘).** The
  protocol carries three modifiers and Command is not one of them, so a ⌘-shortcut cannot be invoked
  natively in protocol version 1 - see section 9.
- **Wheel.** `kCGScrollEventUnitPixel` with the same pixel `delta` the request gave, so a notch is the
  same `UiHost.WheelPixelsPerDetent` on both platforms and the reply's `delta` describes what was
  delivered. A line-unit event would deliver whatever this platform thinks a line is - the AppKit
  backend measures a line at 15 points to make three lines land near 48 pixels - which is neither a
  constant a client could predict nor the number the reply would report.
- **Text.** `CGEventKeyboardSetUnicodeString` on a key event, so the characters are independent of the
  keyboard layout and of the modifiers that happen to be down. The platform truncates a string past 20
  UTF-16 units, so a longer `text` is several events - the request is still one request and the reply
  still reports one `characters` count.
- **A double click is a click count.** Two down/up pairs are two single clicks to AppKit however quickly
  they arrive, because the count travels in the event: the second press within the double-click interval
  and at nearly the same place carries `kCGMouseEventClickState` 2, which is what the window server sets
  for a person's double click.

**Mixing the two is legal but observable, and the server says so rather than leaving a script to
discover it.** A virtual click does not move the real pointer, so a window whose interactions arrived
that way can have a `Hovered` control that disagrees with where the operating system thinks the
pointer is - and the next native screenshot shows a tooltip a virtual one would not. That is not a bug
in either mode; it is what happens when a test mixes a fiction with a fact. So the server keeps a
**per-window** ledger of which modes that window's input has arrived in, and reports it as
`"desync":{"mixed":true,"modes":["native","virtual"]}` on every `input` reply and in `window.get`. It
belongs to the window rather than to the session or the connection, because two clients driving one
window are in the same world, and it is not reset when a client leaves: the hover state outlives the
script that set it. `[]` means nothing has been sent to that window yet.

**The mode is per request**, and the session's default from `hello` - set by
`AutomationOptions.DefaultMode` - is what a request that says nothing gets. `hello`'s `modes` block is
how a client asks instead of failing: it lists the modes this build performs, names the platform, and
gives the reason the other one is missing.

**A command that performs an action rather than synthesizing input still states its mode**, and
`window.action` is the one that has only a virtual form - so it refuses `native` with
`mode_not_supported` rather than performing the model-level action and letting the script believe
something else happened. Section 5.11 has the reasoning, and it is no longer "a later layer will add
it": the model-level call *is* the window-manager call on every backend, so there is nothing to add.

## 8. Security posture and opt-in

**This is a remote-control surface.** A client that can reach it can drive the application, so what
protects it is that it is off unless an application turns it on, bound to loopback unless an
application says otherwise, and authenticated when an application configures a secret.

### The opt-in recipe

```csharp
using Kolvir.Feature.Automation;
using Kolvir.Feature.Automation.Generated;

using var application = new Application(new Win32ApplicationBackend(), options);

application.UseAutomation(new AutomationOptions(4711)
{
    Token = Environment.GetEnvironmentVariable("AUTOMATION_TOKEN"),
}, ControlAccessors.All);

window.Show();
return application.Run();
```

`UseAutomation` is a forward to `AutomationServer.Attach`; either spelling is the whole opt-in. It
registers a startup hook that takes the display snapshot and starts counting painted frames, and an
exit hook that stops the listener.

**The second argument is the generated accessor set, and it is passed by name on purpose.** A source
generator emits it, and naming it - `ControlAccessors.All` - is what puts it in the build: there is no
module initialiser, no static constructor and no registration hook, so an application that does not
name it does not contain it. The overload that takes no accessor set is equally legal, and then every
`control.props` and `events.subscribe` answers `no_accessors` with the reason. That is the "I did not
opt in to properties" build, and a script can tell it apart from "this property does not exist"
because `hello` said so.

- **No reference in core or in any backend.** The package is rung 3 in
  [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md); an application that does not call
  `UseAutomation` does not carry a listener, a protocol or a per-platform input path.
- **Nothing opens by accident.** There is no environment variable, no default port and no
  configuration file: an application that did not call `UseAutomation` has no socket.

### Which types get accessors

By default the generator emits an accessor for **every type in the compilation that derives from
`Kolvir.Control`, plus every such type in the assemblies the compilation references** - because
`Panel`, `TextBox`, `VirtualList` and `ScrollBar` live in the `Kolvir` assembly, and a generator that
only saw the application's own source would cover almost nothing worth scripting.

An application that would rather not carry the surface of every control it links can narrow it with
the **`KolvirAutomationTypes` MSBuild property**, a semicolon-separated list of namespaces and types:

```xml
<PropertyGroup>
  <KolvirAutomationTypes>MyApp.Views;MyApp.Controls.Editor;Kolvir.TextBox</KolvirAutomationTypes>
</PropertyGroup>
```

Untyped as it is, it applies from the project that sets it down into the project references, the way
the rest of this repository's source generators are configured. A type outside the list still
answers: it gets the `Control` floor, and `control.props list` reports `"covered":false`. **The floor
is always kept**, so narrowing the allowlist trades coverage for image size - which is the whole point
of the property - and never changes the shape of a reply. The measured cost of full coverage is in
section 10.

The generated set reports what it covers: `ControlAccessors.All.Types.Count` at the application's own
call site, and `hello`'s `accessors.types` over the wire.

### What the defaults are, and why

| Option | Default | Why |
|---|---|---|
| `Port` | required | A port is a decision. `0` asks the operating system for a free one, and `AutomationServer.Endpoint` reports what it bound. |
| `BindAddress` | `127.0.0.1` | Loopback only, and IPv4 explicitly. |
| `AllowRemote` | `false` | Binding anywhere else fails at startup unless this is set. |
| `Token` | empty | No authentication. Set one, or do not bind beyond loopback. |
| `DefaultMode` | `virtual` | The mode that works without a desktop. |
| `LogRequests` | `false` | Traces each request as it reaches dispatch. Off because a busy client would drown the log; on for a scripted run, where the question is which request a hang reached. |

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

A disconnection says which of the four ways it ended - the client closed, a read failed, writing an
answer failed, or the server stopped it - because "connected, then nothing" has several causes and a
log that only says "disconnected" leaves the reader with all of them.

`LogRequests` adds two lines per request: the line as it reaches dispatch and again when its answer is
written. It is off by default and belongs on in a scripted run, because the first question about a
client that is connected and never answered is whether the request reached dispatch at all. With the
trace on, the log either names the request that hung or shows nothing after `client connected` - and
those two silences mean different things.

### Shutdown

When the application exits, the server stops accepting first, then gives each in-flight request a
short grace to finish, then closes the sockets that remain. A client waiting in `sync` is released by
the shutdown rather than left to its timeout. The exit hook never throws: a failed shutdown is
logged, and the exit proceeds.

## 9. What version 1 does not have

Named here so that a reader knows the difference between "not yet" and "not planned". **Input and
screenshots are not on this list any more:** they are sections 5.18 and 5.19, they are in the dispatch
table, and `hello` lists them.

- **Native input and screenshots on Linux.** `virtual` works everywhere and is the default; `native` is
  Windows and macOS in this build, and Linux answers `mode_not_supported` naming the platform. XTest has
  no Wayland equivalent, so a portable Linux path is a design of its own - per compositor, or through a
  portal - rather than a translation of either of the two that exist.
- **Command (⌘) as a modifier.** The protocol's `modifiers` carries `Control`, `Shift` and `Alt`, and on
  macOS those are Control, Shift and Option. No request therefore produces a ⌘-shortcut natively, which
  is the one place the Apple half is materially weaker than a person at a keyboard. Adding a fourth
  modifier is a protocol change and not a platform detail - `Modifiers` is the control tree's own type
  and every mode shares it - so it is a decision for a later version. A script that needs ⌘ today drives
  the menu through `window.menu` and `control.action` instead.
- **ScreenCaptureKit's live stream, and the `NSWindow` seam.** A capture uses `SCScreenshotManager`, the
  one-shot half of ScreenCaptureKit, and reaches it through the Objective-C runtime because the package
  has no bindings. What is not here: a continuous `SCStream` (a video of a window is a different
  feature), and a public way for a feature to ask a backend for the window it owns. The window number is
  found through `CGWindowListCopyWindowInfo` instead - section 5.19 - which works and does not widen a
  backend for one feature's benefit, but a public `NSWindow` (or a native handle on `IWindowBackend`)
  would be the tidier path and is a core decision rather than a platform one.
- **Native window actions** - and not for the reason the earlier version of this list gave. There is
  no separate native path to build: `Window.State`, `Location`, `ClientSize`, `Title`, `Activate` and
  `Close` are already the backend's own platform calls, so the action `window.action` performs *is*
  the window-manager action on a real backend. A request for `native` is therefore refused
  `mode_not_supported`, with that reasoning in the message. Section 5.11.
- **Screenshot formats other than PNG**, and a default encoding that is not lossless.
- **Choosing a region or a scale for a shot.** A shot is the whole of what it names, at the density
  the mode paints in. `maxBytes` and a cropped region were the alternatives to the continuation in
  section 5.19 and were not needed once a large result could span lines.
- **A tick on its own** - a `sync` against a window nothing will paint runs the application's frame
  handlers once and then renders (section 5.4), so an animation does advance with no window on screen,
  and the frame that comes back shows it. What does not exist is a request that ticks *without*
  rendering, or one that chooses the tick's advancement: v1 forces one tick of real elapsed time and
  paints the result.

**The capability list is still the authority.** A client that asks rather than assumes works against
any build of this package, whatever it was cut down to.

## 10. AOT posture

The feature is trim- and AOT-clean, and `IsAotCompatible` is `true` on the package. This is not an
assertion: **an AOT image was published and driven** - see the measurement below.

- **No reflection anywhere, at any layer.** Nothing enumerates members, resolves a `MemberInfo`,
  calls `Activator`, uses `dynamic` or does `Type.GetType(string)` for dispatch. The source generator
  exists so that this does not need rethinking when the layers above arrive.
- **JSON is written by hand.** Responses are written with `Utf8JsonWriter` and requests are read
  with `JsonDocument`; `System.Text.Json`'s reflection serializer is never used, and its source
  generator is not needed either because there is no serializer to generate.
- **Dispatch is a dictionary of delegates.** Adding a command is one registration in one table.
- **The native half is P/Invoke, which is AOT-safe by construction.** `SendInput`, `ClientToScreen`,
  `PrintWindow`, `CreateDIBSection` and their neighbours are declared `[DllImport]` over blittable
  structs, with no marshalling of strings and no `Marshal.GetDelegateForFunctionPointer`. That is the
  one kind of native call a trimmed application can always make, and it is why attaching this feature
  does not change how an application publishes.
- **Property and event access is source-generated.** For each control type reachable in the
  application's compilation, the generator emits a descriptor table, direct `switch` arms that
  reference the properties and events themselves, and a value converter per property family.
  Dispatch is a generated `switch` over the instance, most-derived type first, with a `Control` arm
  as the floor - so a type the generator did not cover still answers with the `Control`-level
  surface and reports `"covered":false`, rather than failing. The arm order is the correctness
  mechanism: sorted the other way, every `Panel` would answer as a `Control`.
- **The cost is retention, not safety**, and it is measured rather than described.

### The measured cost

`src/demo/Kolvir.Automation.Fixture` is a headless application with automation attached, published
with `PublishAot=true` for `win-x64`, and driven over a socket by a script that connects, reads the
control tree, gets and sets a property, and receives an event. All three images below come from the
same source; the middle one sets `KolvirAutomationTypes` to a namespace that contains no control, so
only the `Control` floor is generated.

| Build | Image |
|---|---|
| Fixture, `KOLVIR_AUTOMATION_OFF` - no automation attached | 8,435 KiB |
| Automation attached, accessors generated for the `Control` floor only | 9,504 KiB |
| Automation attached, accessors generated for all 38 control types | 9,986 KiB |

**Attaching automation costs about 1,552 KiB on this application, of which the generated accessors
are about 483 KiB.** The remainder is the protocol, the listener, the JSON in both directions, the
snapshot machinery and the settle - the forced render and the tick that layer 2 and layer 3 share. The
accessor figure is the root cost of covering 38 types' public surface: it is what D8 accepted, and it
is what `KolvirAutomationTypes` exists to buy back for an application that would rather not pay it.

This is one application's measurement, not a law: an application with more control types pays more,
and one that references fewer pays less. It is reported here so the tradeoff is a number a reader can
argue with instead of an adjective.

Generation itself is fast enough to be unremarkable. On this repository's demo the generator walks
16 assemblies, sees 1,170 types, covers 41 control types and emits 92 value conversions; on the
smaller AOT fixture the same walk covers 38. Emitting that - 2.4 MB of C# - takes between a few
milliseconds and about 180 ms depending on how warm the compiler is. The generator writes all of it
into the header of the file it emits, so the measurement travels with the build rather than with this
document:

```csharp
// 16 assemblies walked, 1170 types seen, 41 control types covered, 92 value conversions.
// Generation took 7 ms.
// KolvirAutomationTypes was not set, so every namespace was covered.
```

## 11. A session, on the wire

Captured from `KolvirDemoApp --automation-headless 4783 --owned` on Windows, raw socket, one line per
message: the sample on the headless backend, with no display anywhere, driven through the control and
window commands this build has. Three replies are elided where the sample's own content makes them
very long - the control tree, the descriptor table, and the window's menu - because their shapes are
section 5.13, 5.14 and 5.10 respectively and what matters here is the sequence. The server's own
console output is at the end.

```
> {"id":1,"cmd":"hello"}
< {"id":1,"result":{"protocol":1,"server":"Kolvir.Feature.Automation","application":"Kolvir","processId":19304,"defaultMode":"virtual","authenticationRequired":false,"authenticated":true,"capabilities":["app","auth","control.action","control.props","events.subscribe","events.unsubscribe","hello","input","ping","shot","sync","tree","wait","window.action","window.get","window.list","window.menu","window.subwindows"],"modes":{"default":"virtual","available":["native","virtual"],"native":{"available":true,"platform":"windows","mechanism":"SendInput and PrintWindow (Win32)","reason":null}},"accessors":{"attached":true,"types":41}}}
> {"id":2,"cmd":"sync","timeoutMs":10000}
< {"id":2,"result":{"frame":1}}
> {"id":3,"cmd":"window.list"}
< {"id":3,"result":{"windows":[{"id":"w1","title":"Kolvir - Win32","state":"normal","shown":true,"clientSize":{"width":1280,"height":820},"location":{"x":0,"y":0},"minimumClientSize":{"width":820,"height":716},"maximumClientSize":null,"resizable":true,"topMost":false,"hasMenuBar":true,"ownsWindows":true,"ownerId":null,"scaleFactor":1,"dpi":96},{"id":"w2","title":"Owned Window","state":"normal","shown":true,"clientSize":{"width":440,"height":170},"location":{"x":0,"y":0},"minimumClientSize":{"width":300,"height":130},"maximumClientSize":null,"resizable":true,"topMost":false,"hasMenuBar":false,"ownsWindows":false,"ownerId":"w1","scaleFactor":1,"dpi":96}]}}
> {"id":4,"cmd":"tree","window":"w1","depth":6}
< (elided: 24 nodes, `truncated`:true - four of the sample's controls are still counted but not walked at depth 6)
> {"id":5,"cmd":"control.props","control":"c16","action":"list"}
< (elided: 82 properties and 25 events on Kolvir.TextBox, `"covered":true`)
> {"id":6,"cmd":"control.props","control":"c16","action":"get","names":["Text","Dock","Tag"]}
< {"id":6,"result":{"control":"c16","type":"Kolvir.TextBox","accessor":"Kolvir.TextBox","covered":true,"values":{"Text":"","Dock":"Top","Tag":{"$unsupported":"object?"}}}}
> {"id":7,"cmd":"events.subscribe","control":"c16","event":"textChanged"}
< {"id":7,"result":{"control":"c16","event":"textChanged","subscriptionId":"s1","subscribed":true,"subscriptions":1}}
> {"id":8,"cmd":"events.subscribe","control":"c16","event":"textChanged","subscriptionId":"mine"}
< {"id":8,"result":{"control":"c16","event":"textChanged","subscriptionId":"mine","subscribed":true,"subscriptions":2}}
> {"id":9,"cmd":"control.props","control":"c16","action":"set","property":"Text","value":"typed by a script","timeoutMs":10000}
< {"event":"control","data":{"control":"c16","event":"textChanged","subscriptionId":"s1","args":{}}}
< {"event":"control","data":{"control":"c16","event":"textChanged","subscriptionId":"mine","args":{}}}
< {"id":9,"result":{"control":"c16","type":"Kolvir.TextBox","accessor":"Kolvir.TextBox","covered":true,"property":"Text","value":"typed by a script","frame":3}}
> {"id":10,"cmd":"control.action","control":"c16","action":"focus"}
< {"id":10,"result":{"control":"c16","action":"focus","focused":true,"frame":5}}
> {"id":11,"cmd":"wait","control":"c16","property":"Text","equals":"typed by a script","timeoutMs":5000}
< {"id":11,"result":{"predicate":"property","satisfied":true,"frame":6,"elapsedMs":0,"value":"typed by a script"}}
> {"id":12,"cmd":"control.props","control":"c16","action":"set","property":"Tag","value":"x"}
< {"id":12,"error":{"code":"unsupported_value","message":"\"Tag\" is of type object?, and this build generated no conversion for that type, so it cannot be written. The value is never guessed at: `control.props list` marks it unsupported, and reading it answers {\"$unsupported\":\"...\"}."}}
> {"id":13,"cmd":"control.props","control":"c16","action":"get","names":["NoSuchProperty"]}
< {"id":13,"error":{"code":"unknown_property","message":"\"NoSuchProperty\" is not a property of Kolvir.TextBox. `control.props list` reports the ones that are."}}
> {"id":14,"cmd":"control.props","control":"c99","action":"get"}
< {"id":14,"error":{"code":"unknown_control","message":"The control id \"c99\" does not currently name a live control. An id is issued by `tree`, stops working when that control goes away, and is never given to another control - so this one will not start working again. `tree` reports the controls that are there."}}
> {"id":15,"cmd":"events.unsubscribe","subscriptionId":"s1"}
< {"id":15,"result":{"control":"c16","event":"textChanged","subscriptionId":"s1","unsubscribed":true,"subscriptions":1}}
> {"id":16,"cmd":"events.unsubscribe","subscriptionId":"s1"}
< {"id":16,"error":{"code":"unknown_subscription","message":"No live subscription on this connection has the id \"s1\". An id stops existing when its subscription ends - by this command, by its connection closing, or by the control leaving the tree."}}
> {"id":17,"cmd":"wait","frame":20,"timeoutMs":2000}
< {"id":17,"result":{"predicate":"frame","satisfied":false,"frame":9,"elapsedMs":2000,"value":9}}
> {"id":18,"cmd":"window.get","window":"w2"}
< {"id":18,"result":{"id":"w2","title":"Owned Window","state":"normal","shown":true,"clientSize":{"width":440,"height":170},"location":{"x":0,"y":0},"minimumClientSize":{"width":300,"height":130},"maximumClientSize":null,"resizable":true,"topMost":false,"hasMenuBar":false,"ownsWindows":false,"ownerId":"w1","scaleFactor":1,"dpi":96,"chrome":"system","captionButtons":"none","chromeCapabilities":{"borderless":false,"captionButtons":false,"windowColors":false},"hostClientSize":{"width":440,"height":170},"focused":null,"hovered":null,"overlayCount":0,"desync":{"mixed":false,"modes":[]},"menu":null}}
> {"id":19,"cmd":"window.subwindows","window":"w1"}
< {"id":19,"result":{"window":"w1","overlays":[],"ownedWindows":[{"id":"w2","title":"Owned Window","shown":true,"overlayCount":0,"children":[]}],"menuBarPresentation":"kolvir","menuBarOwner":"window"}}
> {"id":20,"cmd":"window.menu","window":"w1"}
< (elided: the sample's View and Window menus, three levels deep)
> {"id":21,"cmd":"window.action","window":"w2","action":"minimize","mode":"native"}
< {"id":21,"error":{"code":"mode_not_supported","message":"`window.action` has no native form of \"minimize\" to offer, so it is refused rather than answered with the model-level one. The two are not interchangeable here because there is no second, lower path: Window.State, Location, ClientSize, Title, Activate and Close are already the backend's own platform calls - State is ShowWindow on Win32 - so the virtual action IS the window-manager action on a real backend, and the only thing reaching past it with WM_SYSCOMMAND would change is which layer owns the bookkeeping. Input and screenshots do have two modes (see `input` and `shot`); window management does not. Send \"mode\":\"virtual\" to accept the action."}}
> {"id":22,"cmd":"window.action","window":"w2","action":"deactivate"}
< {"id":22,"error":{"code":"unsupported_action","message":"No public API deactivates a window: focus is moved by activating the window that should have it, so `activate` on that window is the action that expresses this. The gap is recorded rather than worked around, because a command that reached past the window's own surface into a backend would not be the virtual mode it claims to be."}}
> {"id":23,"cmd":"window.action","window":"w2","action":"close"}
< {"id":23,"result":{"window":"w2","action":"close","closed":true}}
> {"id":24,"cmd":"window.get","window":"w2"}
< {"id":24,"error":{"code":"unknown_window","message":"No open window has the id \"w2\". An id is issued by `window.list` and stops working when that window closes."}}
> {"id":25,"cmd":"window.action","window":"w1","action":"close"}
< {"id":25,"result":{"window":"w1","action":"close","closed":true}}
> {"id":26,"cmd":"ping"}
< {"id":26,"result":{"pong":true}}
```

Five things in that capture are worth pointing at.

**Two notifications for one write, because two subscriptions.** `id:7` and `id:8` subscribed to the same
control and event and got different ids, and `id:9` produced one notification per subscription - each
naming the subscription it belongs to. That is the identity rule visible in one exchange: a client can
hold both, tell them apart, and end one without touching the other.

**The notifications arrived before the reply to `id:9`.** That is the design and not a race: the write
happens on the UI thread, the control raises `textChanged` there, the handlers queue their
notifications, and only then does the command wait for the frame it reports. A client that reads
replies strictly in id order and ignores notification lines will read a notification as the answer to
its set - so a client must dispatch on `event` versus `id`, which section 3 says anyway, and this is
what makes that concrete.

**`id:15` ends one subscription and `id:16` is told it is gone.** The same id, once: unsubscribing it
again is `unknown_subscription` rather than a success, because the server's table and the client's
belief have to agree.

**The capability list on `id:1` is the eighteen in section 5, and `accessors` says this build covers
41 control types.** Neither is aspirational: both are read out of the tables that answer the requests.

**`id:17` is a timeout, and it is an answer.** `satisfied:false` with `frame:9` says the sample painted
nine frames in two seconds and never reached twenty. A test that turns that into a failure has a number
to print; one that slept two seconds and looked would have had nothing.

```
automation: listening on 127.0.0.1:4783 (default mode virtual, authentication off)
automation: client connected 127.0.0.1:59810
automation: client disconnected 127.0.0.1:59810 (the client closed the connection)
automation: stopped
```

### A session with input and a screenshot

A second capture, and this one from a desktop: `KolvirDemoApp --automation 4813 --automation-mode
native` on Windows, at **200% display scaling**, driven over a raw socket. It is the layer-4 half of
the protocol against a real window with a real compositor, and every number in it was measured rather
than written down.

```
> {"id":1,"cmd":"hello"}
< {"id":1,"result":{"protocol":1,"server":"Kolvir.Feature.Automation","application":"Kolvir","processId":15396,"defaultMode":"native","authenticationRequired":false,"authenticated":true,"capabilities":["app","auth","control.action","control.props","events.subscribe","events.unsubscribe","hello","input","ping","shot","sync","tree","wait","window.action","window.get","window.list","window.menu","window.subwindows"],"modes":{"default":"native","available":["native","virtual"],"native":{"available":true,"platform":"windows","mechanism":"SendInput and PrintWindow (Win32)","reason":null}},"accessors":{"attached":true,"types":41}}}
> {"id":2,"cmd":"window.list"}
< {"id":2,"result":{"windows":[{"id":"w1","title":"Kolvir - Win32","state":"normal","shown":true,"clientSize":{"width":1280,"height":820},"location":{"x":313.5,"y":88},"minimumClientSize":{"width":820,"height":716},"maximumClientSize":{"width":0,"height":0},"resizable":true,"topMost":false,"hasMenuBar":true,"ownsWindows":false,"ownerId":null,"scaleFactor":2,"dpi":192}]}}
> {"id":3,"cmd":"shot","window":"w1","mode":"native"}
< {"id":3,"result":{"window":"w1","mode":"native","format":"png","width":2560,"height":1640,"bytes":172877,"sha256":"115de6e2db30054e2313b52a02785afeb127f91d810bf5b26d6b1f145a7af2c8","scaleFactor":2,"chunked":false,"chunks":1,"chunk":0,"data":"(elided: 230,504 base64 characters)","last":true}}
> {"id":4,"cmd":"input","action":"move","window":"w1","x":40,"y":40,"mode":"native"}
< {"id":4,"result":{"action":"move","mode":"native","window":"w1","point":{"x":40,"y":40},"screen":{"x":720,"y":314},"frame":3,"settled":true,"desync":{"mixed":false,"modes":["native"]}}}
> {"id":5,"cmd":"input","action":"move","window":"w1","x":60,"y":60,"mode":"virtual"}
< {"id":5,"result":{"action":"move","mode":"virtual","window":"w1","point":{"x":60,"y":60},"frame":4,"settled":true,"desync":{"mixed":true,"modes":["native","virtual"]}}}
> {"id":6,"cmd":"input","action":"click","window":"w1","x":24,"y":24}
< {"id":6,"result":{"action":"click","mode":"native","window":"w1","point":{"x":24,"y":24},"screen":{"x":688,"y":282},"frame":5,"settled":true,"desync":{"mixed":true,"modes":["native","virtual"]}}}
> {"id":7,"cmd":"input","action":"wheel","window":"w1","x":24,"y":24,"delta":-48}
< {"id":7,"result":{"action":"wheel","mode":"native","window":"w1","point":{"x":24,"y":24},"screen":{"x":688,"y":282},"delta":-48,"frame":6,"settled":true,"desync":{"mixed":true,"modes":["native","virtual"]}}}
> {"id":8,"cmd":"input","action":"keyDown","window":"w1","key":"Tab"}
< {"id":8,"result":{"action":"keyDown","mode":"native","window":"w1","key":"Tab","frame":7,"settled":true,"desync":{"mixed":true,"modes":["native","virtual"]}}}
> {"id":9,"cmd":"window.get","window":"w1"}
< {"id":9,"result":{"id":"w1","title":"Kolvir - Win32","state":"normal","shown":true,"clientSize":{"width":1280,"height":820},"location":{"x":313.5,"y":88},"minimumClientSize":{"width":820,"height":716},"maximumClientSize":{"width":0,"height":0},"resizable":true,"topMost":false,"hasMenuBar":true,"ownsWindows":false,"ownerId":null,"scaleFactor":2,"dpi":192,"chrome":"system","captionButtons":"none","chromeCapabilities":{"borderless":true,"captionButtons":true,"windowColors":true},"hostClientSize":{"width":1280,"height":820},"focused":null,"hovered":null,"overlayCount":1,"desync":{"mixed":true,"modes":["native","virtual"]},"menu":{"presentation":"kolvir","owner":"window","open":true,"openIndex":0}}}
> {"id":12,"cmd":"window.action","window":"w1","action":"resize","width":1600,"height":1000,"mode":"virtual"}
< {"id":12,"result":{"window":"w1","action":"resize","closed":false,"state":"normal","shown":true,"title":"Kolvir - Win32","clientSize":{"width":1600,"height":1000},"location":{"x":313.5,"y":88}}}
> {"id":13,"cmd":"shot","window":"w1","mode":"native"}
< {"id":13,"result":{"window":"w1","mode":"native","format":"png","width":3200,"height":2000,"bytes":197456,"sha256":"…","scaleFactor":2,"chunked":true,"chunks":2,"chunk":0,"data":"(elided: 262,144 base64 characters)","last":false}}
< {"id":13,"result":{"chunk":1,"data":"(elided: 1,132 base64 characters)","last":true}}
```

**`id:3` is the physical-versus-logical answer, and it is the one worth reading twice.** `window.list`
says the client area is 1280 by 820 and the display is at 200%; the native capture is 2560 by 1640,
because a native shot is in the pixels the compositor presents. `scaleFactor:2` is how a client
reconciles the two without inferring it. The virtual shot of the same window is 1280 by 820.

**`id:4` is the conversion, reported rather than assumed.** A logical client point of (40, 40) became
physical screen (720, 314): 40 times the scale, then the client origin that `ClientToScreen` knows and
this document does not. `id:6` shows the same arithmetic at a second point, so it is not a constant
offset that happened to fit.

**`id:5` is the divergence, named before anyone takes a screenshot.** The window's input has now
arrived in two modes, and every reply from that point says `"mixed":true`. This is D3's silent
convergence made loud: without it, the tooltip in the next native capture would be a mystery.

**`id:8` produced `id:9`'s `"open":true`.** The native `Tab` really reached the application - the
menu bar took it and opened its first menu, `overlayCount` went from 0 to 1 - which is the difference
between a key that goes through the host's own dispatch and a key the platform's input queue really
delivered.

**`id:13` is the continuation, from a window that grew.** 3200 by 2000 physical is 197,456 bytes of
PNG, which is 263,276 base64 characters: one byte past the 262,144 a single line carries, so the reply
is two lines with the same id, the second 1,132 characters long and marked `last`. A client
concatenates the two `data` fields, base64-decodes them, and checks the result against `sha256`.

## 12. Running the tests

```
dotnet test tests/features/Kolvir.Feature.Automation.Tests/Kolvir.Feature.Automation.Tests.csproj
```

The suite drives the wire format twice: the line framer and the protocol session directly, as bytes
and JSON, which is where the awkward framing cases live; and a real loopback socket, which is where
several clients, a split request and a stop with a connection open live. Both need no display.

The generated accessors are tested as behaviour of a build, not as generated text: the test project
references the generator, so its own compilation carries a real accessor set for `Control` and for the
two probe controls it declares. That is what lets the suite assert the things that would otherwise be
silent - that a `Panel` is described by the `Panel` accessor and not by `Control`, that an inherited
property set through a derived accessor reaches the base property, that a `new`-hidden member resolves
to the derived one, that an uncovered type answers from the `Control` floor, and that each value
family round-trips, including `$unsupported` on read and the refused write.

Two tests go end to end against the real sample, and they exist because a suite that only drives its
own objects proves nothing about an application:

- **`HeadlessDemoAutomationTests`** spawns `KolvirDemoApp --automation-headless PORT --owned`, waits
  for the socket and drives every window command this layer has against the sample's own windows -
  and, since layer 4, a virtual screenshot of that window too, reassembled from however many lines
  it took. It carries no `Platform` category, so it runs on Linux, macOS and Windows alike: the
  sample is on `Kolvir.Backend.Headless`, which needs no display.
- **`DemoAutomationSessionTests`** spawns the sample as a windowed application - `--automation PORT`
  - and round-trips `hello` â†’ `app` â†’ `sync` against a real window. It is Windows-only and carries
  `Platform.Win32`, because it opens a real window; the CI matrix filters that category out, which is
  deliberate. It is the check to run on a desktop after touching the Win32 backend, not the check CI
  relies on. Since layer 4 it also drives `--automation-mode native`: a `PrintWindow` capture of the
  window with a real assertion on it, a native pointer move, a virtual one, and the mixed-mode report
  that follows - so the Windows half has an end-to-end test that is not CI's, and the suite says so
  rather than pretending otherwise.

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

The input and screenshot cases are ordinary tests over a headless application, and they assert what
the application did rather than what the host was called with: a click is proved by the button's own
handler running, a wheel by a panel's offset moving, typing by the characters landing at the caret, a
drag by a text selection existing, and a screenshot by the pixel at a control's centre being the
colour that control paints. **The large-payload path is exercised with a real 1920 by 1080 image over
a real socket**, because a flat 1080p window compresses to tens of kilobytes and would never reach a
continuation - so the test paints noise, which is the only content that reliably does, and then
reassembles the slices and checks the digest.

### The macOS native path, which a CI runner cannot run

Everything above is portable and runs on all three legs. The macOS half of `native` cannot:
`CGEventPost` needs a logged-in desktop session and the Accessibility grant, and a window capture needs
a window the window server draws and the Screen Recording grant. A hosted runner has neither the session
nor the grants, and neither can be given to it. So, exactly as the Windows half does:

- **The arithmetic and the policy are unit tests that run everywhere.** `MacCoordinateSpaceTests`
  asserts the point-to-global conversion on a 2x display, on a display not at the origin, on a
  non-integral scale, and the flip between AppKit's bottom-left space and CoreGraphics' top-left one;
  `NativeCapabilityTests` asserts `hello`'s block under each permission combination - both granted,
  neither, input only, screenshots only, and a probe that cannot answer at all - and the refusal each
  one produces. Neither calls TCC: the two probes are injectable precisely so that a unit test can
  state a permission rather than ask for one.
- **The posting and the capturing carry `Platform.AppKit` and are skipped visibly.** The CI filter drops
  that category (`tests.yml`), so the suite reports them as filtered out rather than as passing, and a
  run on a Mac with the grants executes them for real.
- **The recipe, when there is no Mac in CI.** On a Mac with a logged-in session, `dotnet build
  Kolvir.Demo.App -c Debug`, then `dotnet run --project src/demo/Kolvir.Demo.App --launch-profile mac --
  --automation 4711` (`dev-docs/MACOS-TESTRUN.md` has the details and the traps). Then, from a shell:
  `hello` and read `modes.native.input.available` and `modes.native.screenshots.available` - both true
  is the working case, and a false one names the pane to open; `{"cmd":"input","action":"click",...}`
  replies with a `screen` point that is the window's own client origin plus the point, doubled by the
  display's scale; `{"cmd":"shot","mode":"native"}` returns a PNG whose `width` and `height` are the
  client area at the display's backing scale, which on a 2x Retina display is exactly twice the numbers
  `window.get` reports. If Screen Recording is revoked mid-run, the capture answers `native_unavailable`
  rather than returning a black image.

**The compile check is a build on a Mac, not CI.** `tests.yml`'s macOS job installs the macOS workload
and builds `Kolvir.Backend.AppKit` for `net10.0-macos`, but nothing on that job builds the sample (its
NativeAOT publish is skipped there), so this feature's own `net10.0-macos` inner build - the whole of
`macos/` - is not something the matrix compiles. `dotnet build -c Release
src/features/Kolvir.Feature.Automation` on a Mac with the workload is the check, and both inner builds
come out with no warnings.

