# The automation protocol, version 1

Status: **layers 1 and 2 built.** This document is the specification a client is written against: the
framing, the envelope, the error codes, the commands that exist and how they behave. It describes
the wire, and it changes only when the wire changes.

The plan behind it - why the feature exists, what was decided, how the four layers are being built -
is [AUTOMATION-PLAN.md](AUTOMATION-PLAN.md). The split is deliberate: a specification that changes
shape whenever a decision changes is a bad specification, and a plan that only lists commands is a
bad plan.

**This document is not a changelog, and it does not describe what does not exist.** Everything in
sections 3 to 7 is implemented in this build. Commands for the control tree, control properties,
events, input and screenshots are named in section 9 as *not yet* because they are not in version 1 -
not because they are forgotten. When a later layer adds one, the command joins section 5 and `hello`
starts listing it; nothing else in this document needs to move.

`hello`'s `capabilities` list is the authority on what any given build supports. This document says
what the protocol allows; the server says what it implements.

---

## 1. What this is

`Kolvir.Feature.Automation` makes a running application scriptable. An application that opts in
opens a TCP socket at startup and speaks newline-delimited JSON on it; a client can then ask what
the process is, wait for it to paint a frame, enumerate the application's windows and describe them,
list what a window shows on top of itself, read its menu bar, and manage it - and, in the layers
above this one, walk the control tree, read and write control properties, subscribe to events, drive
input and take screenshots.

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

`hello` lists the commands a build implements, sorted. **This build implements exactly these ten.**
The list is read from the dispatch table the commands are registered in, so a build cannot advertise
a command it does not have, or have one it does not advertise.

The five window commands - `window.list`, `window.get`, `window.subwindows`, `window.menu` and
`window.action` - are in section 5.6 onwards, after the item that describes how any of them is
addressed.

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
  "capabilities":["app","auth","hello","ping","sync","window.action","window.get","window.list","window.menu","window.subwindows"]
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

### 5.6 Addressing a window

Every window command takes the window it acts on in one of two ways, and never both:

| Request field | Meaning |
|---|---|
| `window` | A window id, as `window.list` reports it - `"w1"`, `"w2"`, … |
| `windowTitle` | The window's title, matched ordinally and exactly as the application wrote it. |

```json
{"id":6,"cmd":"window.get","window":"w1"}
{"id":7,"cmd":"window.get","windowTitle":"Kolvir - Win32"}
```

**The id is assigned by the server and never derived from the window's position.** An index in the
application's window list is not an identity: opening a window shifts every index after it, so a
script that read `"w1"` before a dialog appeared would silently be talking about a different window.
Instead the first time any command mentions a window that window is given the next number - `w1`,
`w2`, … - which it keeps for as long as it is open. Two properties follow, and a client may rely on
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
  "menu":{"presentation":"kolvir","owner":"window","open":false,"openIndex":null}
}}
```

| Field | Meaning |
|---|---|
| `chrome` | `system` (the platform draws the title bar and frame) or `borderless` (the application owns every visible pixel). |
| `captionButtons` | `platform` when the platform draws the window's caption buttons, `none` when the application does. |
| `chromeCapabilities` | What the backend says it can honour: `borderless`, `captionButtons`, `windowColors`. Read before asking for chrome; a backend that cannot honour it refuses. |
| `hostClientSize` | The size the control tree was laid out at. Normally the same as `clientSize`; different while a resize is deferred to the next loop turn. |
| `focused`, `hovered` | The control with focus and the control under the pointer, each as `{"id":…,"name":…,"type":…}`, or `null`. **A name and a type, not a description**: layer 3 owns the control surface. |
| `overlayCount` | How many controls are painted above the tree. `window.subwindows` lists them. |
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
`{"window":…,"action":"close","closed":true}` - there is nothing left to describe - and from that
answer on it is gone: not in a listing, not anyone's child, and its id answers `unknown_window`.

**`mode_not_supported` is the rule that keeps the two modes honest.** An optional `mode` field -
`virtual` or `native` - says which semantics the request wants; omitted, it is the session's own
default from `hello`. `native` actions are layer 4's and are not interchangeable: a native minimise
goes through the window manager, so the platform's animation, its taskbar entry and its restore
behaviour all run, while a virtual one only sets the model. A request for `native` is therefore
answered `mode_not_supported` rather than quietly performed the virtual way - including when the
session's default mode is `native` and the request says nothing. A script must never get a different
meaning than the one it asked for, and it must not find out later from a screenshot that does not
match.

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
| `mode_not_supported` | The request named an input mode this layer does not perform for that command - `native` for `window.action`. Answered rather than approximated. |
| `unsupported_action` | `window.action` named an action this build has no public way to perform. The message says what to do instead. |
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

**A command that performs an action rather than synthesizing input still states its mode**, and
`window.action` is the first: it is virtual-only in this build, and it refuses `native` with
`mode_not_supported` rather than performing the model-level action and letting the script believe
something else happened. Section 5.11 has the reasoning.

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

- **The control tree** - walking it, addressing controls, reading and writing control properties.
- **Control events** - subscribing, and the notifications that would carry them (`event`/`data`).
- **`wait`** - blocking on a predicate with a timeout, rather than on a frame.
- **Input** - pointer, keyboard and text, in both modes.
- **Screenshots** - both modes.
- **Native window actions** - `window.action` is virtual-only, so a request for `native` is refused
  rather than performed. Layer 4 adds the platform path.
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

Captured from `KolvirDemoApp --automation-headless 49472 --owned` on Windows, raw socket, one line per
message: the sample's whole window tree on the headless backend, with no display anywhere, driven
through every window command this layer has. The server's own console output is at the end.

```
> {"id":1,"cmd":"hello"}
< {"id":1,"result":{"protocol":1,"server":"Kolvir.Feature.Automation","application":"Kolvir","processId":7808,"defaultMode":"virtual","authenticationRequired":false,"authenticated":true,"capabilities":["app","auth","hello","ping","sync","window.action","window.get","window.list","window.menu","window.subwindows"]}}
> {"id":2,"cmd":"app"}
< {"id":2,"result":{"processId":7808,"name":"Kolvir","privateBytes":35786752,"workingSetBytes":81432576,"managedHeapBytes":15016656,"threadCount":14,"uptimeMs":548.6478,"runtime":".NET 10.0.14","os":"Microsoft Windows 10.0.26300","backend":"Kolvir.Demo.App.PumpingHeadlessBackend","defaultMode":"virtual","screens":[{"bounds":{"x":0,"y":0,"width":1920,"height":1080},"workingArea":{"x":0,"y":0,"width":1920,"height":1080},"scaleFactor":1,"dpi":96,"isPrimary":true,"refreshRate":null}]}}
> {"id":3,"cmd":"sync","timeoutMs":10000}
< {"id":3,"result":{"frame":3}}
> {"id":4,"cmd":"window.list"}
< {"id":4,"result":{"windows":[{"id":"w1","title":"Kolvir - Win32","state":"normal","shown":true,"clientSize":{"width":1280,"height":820},"location":{"x":0,"y":0},"minimumClientSize":{"width":820,"height":716},"maximumClientSize":null,"resizable":true,"topMost":false,"hasMenuBar":true,"ownsWindows":true,"ownerId":null,"scaleFactor":1,"dpi":96},{"id":"w2","title":"Owned Window","state":"normal","shown":true,"clientSize":{"width":440,"height":170},"location":{"x":0,"y":0},"minimumClientSize":{"width":300,"height":130},"maximumClientSize":null,"resizable":true,"topMost":false,"hasMenuBar":false,"ownsWindows":false,"ownerId":"w1","scaleFactor":1,"dpi":96}]}}
> {"id":5,"cmd":"window.get","window":"w2"}
< {"id":5,"result":{"id":"w2","title":"Owned Window","state":"normal","shown":true,"clientSize":{"width":440,"height":170},"location":{"x":0,"y":0},"minimumClientSize":{"width":300,"height":130},"maximumClientSize":null,"resizable":true,"topMost":false,"hasMenuBar":false,"ownsWindows":false,"ownerId":"w1","scaleFactor":1,"dpi":96,"chrome":"system","captionButtons":"none","chromeCapabilities":{"borderless":false,"captionButtons":false,"windowColors":false},"hostClientSize":{"width":440,"height":170},"focused":null,"hovered":null,"overlayCount":0,"menu":null}}
> {"id":6,"cmd":"window.subwindows","window":"w1"}
< {"id":6,"result":{"window":"w1","overlays":[],"ownedWindows":[{"id":"w2","title":"Owned Window","shown":true,"overlayCount":0,"children":[]}],"menuBarPresentation":"kolvir","menuBarOwner":"window"}}
> {"id":7,"cmd":"window.menu","window":"w1"}
< {"id":7,"result":{"window":"w1","menuBar":{"presentation":"kolvir","owner":"window","menus":[{"path":"0","text":"&View","displayText":"View","mnemonic":"V","items":[{"path":"0.0","text":"&Theme","displayText":"Theme","enabled":true,"checked":false,"default":false,"separator":false,"submenu":true,"control":false,"shortcut":null,"items":[{"path":"0.0.0","text":"&Appearance","displayText":"Appearance","enabled":true,"checked":false,"default":false,"separator":false,"submenu":true,"control":false,"shortcut":null,"items":[{"path":"0.0.0.0","text":"&Dark Mode","displayText":"Dark Mode","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":"Ctrl+D","items":[]},{"path":"0.0.0.1","text":"&Light Mode","displayText":"Light Mode","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":"Ctrl+L","items":[]}]},{"path":"0.0.1","text":"","displayText":"","enabled":true,"checked":false,"default":false,"separator":true,"submenu":false,"control":false,"shortcut":null,"items":[]},{"path":"0.0.2","text":"&Reset colours","displayText":"Reset colours","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":null,"items":[]}]}]},{"path":"1","text":"&Window","displayText":"Window","mnemonic":"W","items":[{"path":"1.0","text":"&Topmost","displayText":"Topmost","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":"Ctrl+T","items":[]},{"path":"1.1","text":"&Owned Window","displayText":"Owned Window","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":"Ctrl+N","items":[]},{"path":"1.2","text":"","displayText":"","enabled":true,"checked":false,"default":false,"separator":true,"submenu":false,"control":false,"shortcut":null,"items":[]},{"path":"1.3","text":"&State","displayText":"State","enabled":true,"checked":false,"default":false,"separator":false,"submenu":true,"control":false,"shortcut":null,"items":[{"path":"1.3.0","text":"&Normal","displayText":"Normal","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":null,"items":[]},{"path":"1.3.1","text":"&Maximized","displayText":"Maximized","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":null,"items":[]},{"path":"1.3.2","text":"&Minimized","displayText":"Minimized","enabled":true,"checked":false,"default":false,"separator":false,"submenu":false,"control":false,"shortcut":null,"items":[]}]}]}]}}}
> {"id":8,"cmd":"window.action","window":"w2","action":"set_title","title":"Renamed by a script"}
< {"id":8,"result":{"window":"w2","action":"set_title","closed":false,"state":"normal","shown":true,"title":"Renamed by a script","clientSize":{"width":440,"height":170},"location":{"x":0,"y":0}}}
> {"id":9,"cmd":"sync","timeoutMs":10000}
< {"id":9,"result":{"frame":5}}
> {"id":10,"cmd":"window.action","window":"w2","action":"move","x":120,"y":64}
< {"id":10,"result":{"window":"w2","action":"move","closed":false,"state":"normal","shown":true,"title":"Renamed by a script","clientSize":{"width":440,"height":170},"location":{"x":120,"y":64}}}
> {"id":11,"cmd":"window.action","window":"w2","action":"minimize"}
< {"id":11,"result":{"window":"w2","action":"minimize","closed":false,"state":"minimized","shown":true,"title":"Renamed by a script","clientSize":{"width":440,"height":170},"location":{"x":120,"y":64}}}
> {"id":12,"cmd":"sync","timeoutMs":10000,"force":true}
< {"id":12,"result":{"frame":8,"painted":true,"forced":true}}
> {"id":13,"cmd":"window.action","window":"w2","action":"restore"}
< {"id":13,"result":{"window":"w2","action":"restore","closed":false,"state":"normal","shown":true,"title":"Renamed by a script","clientSize":{"width":440,"height":170},"location":{"x":120,"y":64}}}
> {"id":14,"cmd":"window.action","window":"w2","action":"minimize","mode":"native"}
< {"id":14,"error":{"code":"mode_not_supported","message":"`window.action` performs \"minimize\" in virtual mode only. Native window actions arrive in layer 4, and answering a virtual one here would give the script a different meaning than the one it asked for. Send \"mode\":\"virtual\" to accept the model-level action."}}
> {"id":15,"cmd":"window.action","window":"w2","action":"deactivate"}
< {"id":15,"error":{"code":"unsupported_action","message":"No public API deactivates a window: focus is moved by activating the window that should have it, so `activate` on that window is the action that expresses this. The gap is recorded rather than worked around, because a command that reached past the window's own surface into a backend would not be the virtual mode it claims to be."}}
> {"id":16,"cmd":"window.get","window":"w9"}
< {"id":16,"error":{"code":"unknown_window","message":"No open window has the id \"w9\". An id is issued by `window.list` and stops working when that window closes."}}
> {"id":17,"cmd":"window.action","window":"w2","action":"close"}
< {"id":17,"result":{"window":"w2","action":"close","closed":true}}
> {"id":18,"cmd":"window.get","window":"w2"}
< {"id":18,"error":{"code":"unknown_window","message":"No open window has the id \"w2\". An id is issued by `window.list` and stops working when that window closes."}}
> {"id":19,"cmd":"ping"}
< {"id":19,"result":{"pong":true}}
```

```
automation: listening on 127.0.0.1:49472 (default mode virtual, authentication off)
automation: client connected 127.0.0.1:49473
automation: client disconnected 127.0.0.1:49473
```

Worth reading twice. `capabilities` is the dispatch table, so the window commands are there because
they are registered rather than because this document says so. `window.list` names two windows, one
owned by the other, both `shown` - a message loop really ran. `window.get` on the owned one reports
`ownerId: "w1"` and no menu of its own, and `window.subwindows` on `w1` reports that same window
nested under it, one level down, beside the bar's presentation and who draws it. `window.menu` is
the sample's whole bar as a tree - text, mnemonic, display text, shortcut, separator, nesting -
because a script that wants to reach "Dark Mode" needs the path to it, not a description of it.

`sync` settles on frame 3, and on frame 5 after `set_title`, so the change and the frame that shows
it are two separate facts a script can wait between. `minimize` answers with `state: "minimized"` at
once - an action does not wait for a frame a minimised window is never going to paint - and the
`sync` after it answers `{"frame":8,"painted":true,"forced":true}`: the forced settle of section 5.4,
ticked and then rendered, which is why the sequence a script is told to write costs it no timeout.
`minimize` asked for `native` is refused rather than performed, `deactivate` is refused because the
public API has no such call, `w9` is an id this connection never issued, and the id of the window
the script closed stops resolving straight away. The connection answers `ping` at the end: a refused
request is an answer, never a disconnection.

`--automation-headless` is the sample's scriptable mode with no display: the same window tree, the
same menu bar and the same pages, on `Kolvir.Backend.Headless`, with a loop that pumps instead of
returning on its first frame. The pixels go nowhere, so the same run works on a CI runner with no
desktop at all - which is what section 12's headless end-to-end test uses.

## 12. Running the tests

```
dotnet test tests/features/Kolvir.Feature.Automation.Tests/Kolvir.Feature.Automation.Tests.csproj
```

The suite drives the wire format twice: the line framer and the protocol session directly, as bytes
and JSON, which is where the awkward framing cases live; and a real loopback socket, which is where
several clients, a split request and a stop with a connection open live. Both need no display.

Two tests go end to end against the real sample, and they exist because a suite that only drives its
own objects proves nothing about an application:

- **`HeadlessDemoAutomationTests`** spawns `KolvirDemoApp --automation-headless PORT --owned`, waits
  for the socket and drives every window command this layer has against the sample's own windows. It
  carries no `Platform` category, so it runs on Linux, macOS and Windows alike: the sample is on
  `Kolvir.Backend.Headless`, which needs no display.
- **`DemoAutomationSessionTests`** spawns the sample as a windowed application - `--automation PORT`
  - and round-trips `hello` → `app` → `sync` against a real window. It is Windows-only and carries
  `Platform.Win32`, because it opens a real window; the CI matrix filters that category out, which is
  deliberate. It is the check to run on a desktop after touching the Win32 backend, not the check CI
  relies on.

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
