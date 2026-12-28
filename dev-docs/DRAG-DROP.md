# Drag and drop

Status: implementation in progress. The core content model, lazy platform sources, rich drop
handling on Windows/macOS/GTK4, effect tracking, raw custom formats, the public `DragDropRoute`
seam, and explicit outbound drags (`DoDragDropAsync`, section 8) with Windows, macOS, and GTK4
source adapters are implemented. Outbound file promises/virtual files, macOS/GTK drop-side file
promises, and registered format codecs (section 7) remain to be built. Windows, macOS, and GTK4
outbound drag/drop, live-object transfer, result effects, and Escape cancellation are verified
by a real-pointer harness on all three platforms (Windows locally; macOS and headless Wayland
GNOME via remote test hosts), plus a direct Windows COM data-source probe. Cross-application
drags to third-party targets and the remaining GUI matrix remain in the manual verification
matrix. This document records the full design, including the browser-image drop that WiroGen
had to work around itself.

## 1. Baseline before this work

The baseline this design replaced was an opt-in package (`services.AddDragDrop()`) with:

* `AllowDrop` plus four handlers on any control (`DragEnter`, `DragOver`, `DragLeave`, `DragDrop`).
* `DataObject` / `DataFormat` - an eager in-memory dictionary of three formats: `Text`,
  `Html`, `FileDrop` (plus `Custom` for in-process objects).
* `DragDropRouter` (internal, one per window) - hit-tests the control tree, walks up to the
  nearest accepting ancestor, clamps the effect, and runs built-in `TextBox` handling.
* One native adapter per platform:
  * **Windows**: hand-built `IDropTarget` COM object registered with `RegisterDragDrop`.
  * **macOS**: the backend view registers dragged pasteboard types and forwards five
    `NSDraggingDestination` overrides to an `IAppKitDragSink`.
  * **Linux (GTK4)**: two `Gtk.DropTarget`s typed as strings, with preload.

What the native adapters actually read and carry today:

| Capability | Windows | macOS | Linux (GTK4) |
| --- | --- | --- | --- |
| Format discovery | None - two fixed `GetData` probes | None - two fixed registered types | None - two string targets |
| Files | `CF_HDROP` | `public.file-url` | text-form file drag, split by newline |
| Plain text | `CF_UNICODETEXT` | `public.utf8-plain-text` | `GObject.Type.String` |
| HTML | **Not read** - `DEVELOPER-GUIDE.md` says `HTML Format`, the target does not request it | Not registered | Not registered |
| Web URLs | Arrive only as plain text | Web `NSUrl` rejected as non-file; at best plain text | Arrive only as plain text |
| Images | Not read | Not registered | Not registered |
| Virtual files / file promises | Not read | Not read | Not read |
| Custom / arbitrary formats | Not enumerated | Not enumerated | Not enumerated |
| Drag out (source) | Not implemented (now `DoDragDropAsync`) | Not implemented (now `DoDragDropAsync`) | Not implemented (now `DoDragDropAsync`) |
| Effects | Passes the *last returned* effect back as allowed on `DragOver`; sticky/shrinking | Source operation mask ignored; hard-coded Copy/Move | Actions hard-coded Copy/Move; optimistically answers Copy before data arrives |
| Data lifetime | Eager read at `DragEnter` and again at `Drop` | Eager payload struct at enter and drop | Preloaded string, one cached `DataObject` |
| Lazy / bounded reads | No | No | No |

Two consequences worth naming about that baseline:

1. **The documented HTML support on Windows did not exist in code.** `Win32DropTarget`
   called only `ReadFiles` (`CF_HDROP`) and `ReadText` (`CF_UNICODETEXT`). The guide and the
   code disagreed; the redesign reconciles them.
2. **The feature was closed.** `DragDropRouter` and the Windows target are `internal`, the
   payload shape per platform is fixed (`string[]` files + `string` text), and there is no
   codec or format registration point. An application with one extra format cannot extend
   the feature - it has to replace it.

## 2. The WiroGen case study

WiroGen needs to accept images dragged out of Chrome. Chrome dragging a linked image offers
the anchor page URL as plain text and the actual `<img src>` inside the HTML clipboard
format (`HTML Format` / CF_HTML on Windows). Kolvir's target reads neither, so WiroGen
added `src/WiroGen/Services/Win32HtmlDropTarget.cs` (757 lines) containing:

* a full copy of `Win32DropTarget` with the same hand-built COM vtable, plus reads for
  `HTML Format` and registered `text/html`;
* its own `Win32HtmlDropWindowHook`, because registering a second target on the same HWND
  fails and `AddDragDrop()` would install Kolvir's target too;
* a `DropRouterProxy` that reaches the internal `DragDropRouter` by reflection, with
  `DynamicDependency` and trim-warning suppressions to keep NativeAOT publishing intact;
* an `#if WINDOWS` branch in `Program.cs` that uses the custom hook on Windows and
  `AddDragDrop()` everywhere else;
* app-level CF_HTML envelope parsing in `ReferenceDrop`, because the copied target returns
  the raw format.

On macOS and Linux WiroGen still falls back to the old behaviour: macOS refuses a browser
image URL while registering only `public.file-url`/plain text, and GTK4 only sees text.
The workaround is app-specific and platform-specific, and it duplicates the most delicate
COM code in the repository. This is the clearest demonstration of what the feature needs:
**rich formats on every platform, a lazy payload, and an extension point that does not
require replacing the native target or reflecting into internals.**

## 3. Goals

* **One content model for clipboard and drag.** Reuse the canonical format naming and
  normalization rules introduced with the rich clipboard API (`ClipboardFormats`), plus
  its native conversions, so the same bytes mean the same thing wherever they arrive.
* **Rich representations.** Plain text, HTML fragment, RTF, URI list (web URLs), local
  files, images normalized to PNG, virtual files / file promises, and arbitrary
  platform-specific formats as raw data.
* **Lazy and format-first.** A target can ask what formats are on offer without reading
  them. Bytes are fetched only when a handler asks, cached for the drag session, bounded,
  and released with the drag.
* **Correct effects.** Source-allowed effects are captured once per drag; targets narrow
  them under modifier keys; `Copy`/`Move`/`Link`/`None` translate faithfully on all three
  platforms.
* **Drag out as well as drop in.** Starting a drag from a Kolvir control, returning the
  effect the receiver performed, and carrying rich/in-process formats.
* **Composable extensibility.** Applications add format codecs without copying a drop
  target, registering conflicting hooks, or reflecting into `DragDropRouter`.
* **Stay opt-in and cheap.** Everything still lives in `Kolvir.Feature.DragDrop` behind
  `AddDragDrop()`; no new public core surface is needed.

Non-goals for this design: OLE compound documents / embedded objects, shell-namespace
(non-file) items, custom drag cursors beyond an optional drag image, and auto-scrolling
drop zones (can be layered on later with existing input APIs).

## 4. Content model

### 4.1 Canonical formats

Formats are named with the clipboard's canonical identifiers where one exists, so an
application handler is portable:

| `DataFormats` member | Canonical content | Value shape | Windows native | macOS pasteboard | GTK4 |
| --- | --- | --- | --- | --- | --- |
| `Text` (existing) | UTF-8 plain text | `string` | `CF_UNICODETEXT`, `CF_TEXT` | `public.utf8-plain-text`, `NSStringPboardType` | `text/plain` |
| `Html` (existing) | HTML **fragment**, CF_HTML envelope stripped | `string` | `HTML Format`, `text/html` | `public.html`, Apple HTML | `text/html` |
| `Rtf` (new) | RTF bytes/text | `string` or `byte[]` | `Rich Text Format` | `public.rtf` | `text/rtf`, `application/rtf` |
| `ImagePng` (new) | PNG bytes, canonical image | `byte[]` | `PNG`, `CF_DIB`, `CF_DIBV5`, `JFIF` converted | `public.png`, `public.tiff`, `public.jpeg` converted | `image/png` plus jpeg/tiff/bmp/webp/gif converted |
| `FileDrop` (existing) | Absolute local file paths | `string[]` | `CF_HDROP` | `public.file-url` | `Gdk.FileList` / `text/uri-list` |
| `UriList` (new) | RFC 2483 `text/uri-list`; `file:` and `http(s):` entries | `string[]` | `text/uri-list`, `CFSTR_INETURLW`, values extracted from `HTML Format` `SourceURL` where absent | `public.url`, `public.file-url` | `text/uri-list` |
| `Custom(name)` | Raw bytes / stream (or a live object for in-process drags) | `byte[]`/`Stream`/object | registered format (`>= 0xC000`) | arbitrary UTI | arbitrary MIME |

Existing identity is preserved: `DataFormats.Text`, `Html`, and `FileDrop` keep their
current names and accessor behaviour; `DataFormatTests` that pin those names stay valid.
New canonical names are the MIME spellings used by `ClipboardFormats`, and the feature
uses `ClipboardFormats.Normalize` for aliases rather than maintaining a second table.

A native read may populate several canonical views from one format (for example a
`text/uri-list` containing both file and web entries fills `FileDrop` with the local
paths and `UriList` with every URI), just as a Windows drag can carry both an image URL in
HTML and a rendered bitmap in `PNG`.

### 4.2 `DataObject` becomes lazy

The public surface keeps what WiroGen and the demo already use, and adds lazy reads:

```csharp
public sealed class DataObject
{
    // Cheap: reflects what the source advertised, never triggers a native read.
    public IReadOnlyCollection<DataFormat> Formats { get; }
    public bool Contains(DataFormat format);

    // Reads on first use and caches for the drag session.
    public object? GetData(DataFormat format);
    public byte[]? GetBytes(DataFormat format);
    public string? GetText();
    public string? GetHtml();            // always a fragment, envelope removed
    public string? GetRtf();
    public byte[]? GetImagePng();        // normalized to PNG
    public SKBitmap? GetImage();         // decodes via Skia, caller disposes
    public string[] GetFiles();          // existing typed view: local paths only
    public IReadOnlyList<string> GetUris();        // all URI-list entries
    public IReadOnlyList<DroppedFile> GetFilesOrPromises(); // descriptors below

    // Creation (existing style stays eager and in-process)
    public void SetText(string? text);
    public void SetHtml(string? html);
    public void SetFiles(IEnumerable<string>? paths);
    public void SetBytes(DataFormat format, byte[]? bytes);
    public static DataObject FromText(string text);
    public static DataObject FromFiles(IEnumerable<string> paths);

    // New convenience constructors
    public static DataObject FromHtml(string? text, string? html);
    public static DataObject FromImagePng(byte[] png);
    public static DataObject FromUris(IEnumerable<string> uris);
}
```

Internally, `DataObject` is a facade over an `IDataSource`: either the eager dictionary
used today, or a platform-backed reader supplied by the native adapter, or a composite
(in-process formats layered over OS-readable formats). `Formats` and `Contains` come from
metadata captured at drag enter (`EnumFormatEtc` + `QueryGetData` on Windows, the
pasteboard's type list on macOS, `Gdk.Drop.GetFormats()` on GTK4) and never call
`GetData`. `GetData` consults the cache, then asks the adapter for exactly that format.

`DroppedFile` describes one entry from a file list or a virtual-file/promise source:

```csharp
public sealed class DroppedFile
{
    public string Name { get; }
    public long? Length { get; }
    public string? MediaType { get; }
    public string? LocalPath { get; }      // null for virtual files
    public Stream OpenRead();              // platform-backed; virtual sources stream here
}
```

This keeps large files out of `DataObject` memory: real files stay paths, virtual files
stream through `OpenRead()`.

### 4.3 HTML is always a fragment

`Html` means an HTML fragment with no CF_HTML envelope, matching
`ClipboardFormats.Html`. The Windows target parses `HTML Format` with the same parser
the clipboard uses (`Win32Clipboard.ParseHtmlFragment`), so the header offsets, UTF-8 byte
slicing, and envelope stripping exist once. WiroGen's app-side HTML parsing still works
against this (it was written to accept both forms), but apps no longer need it to get
useful HTML. `SourceURL` from the envelope can also contribute to `UriList` when a
source offers HTML without a separate URI format.

### 4.4 Images are canonical PNG on read

Every native image format is converted to PNG at the boundary, exactly as the clipboard
does (`CF_DIB`/`CF_DIBV5`, TIFF, JPEG, BMP, WebP, GIF). Conversions are reused from the
existing clipboard helpers rather than rewritten: `Win32Clipboard.ConvertDibToPng`,
`ConvertPngToDib`, and the AppKit/GTK conversions. The feature gains internal access to
those helpers (an `InternalsVisibleTo` for `Kolvir.Feature.DragDrop`, or a shared internal
helper in core where both clipboard and drag already meet for `ClipboardFileList`).
Decoding to `SKBitmap` is always explicit and wrapped against malformed untrusted bytes.

### 4.5 Raw and custom formats

Because every adapter can enumerate native formats, `DataObject.Formats` includes
formats the library has no typed model for, as `DataFormats.Custom(nativeName)` with
`byte[]`/`Stream` values and bounded size. This is what makes the target genuinely
extensible: an application can read an arbitrary registered clipboard format, UTI, or
MIME type without replacing the native target. For drags that begin and end inside the
same application, custom formats may also hold a live object, which never crosses the OS
boundary.

## 5. Routing and effects

`DragDropRouter` keeps its current behaviour: hit-test, walk up `AllowDrop` ancestors,
treat `None` as "declined, ask my parent", run built-in `TextBox` handling after app
handlers. Two changes:

1. **Source allowed effects are tracked for the whole drag.** Today Windows'
   `DragOver`/`Drop` reinterpret the in/out `effect` argument as the source's allowed
   effects. OLE actually seeds that value with the target's last returned effect, so a
   drag that once answered `Copy` can no longer switch to `Move` when a modifier changes.
   The adapter records the allowed mask at `DragEnter` and passes it unchanged to every
   router call; the router still clamps `Effect` to `AllowedEffects`. macOS reads the
   mask from `INSDraggingInfo.DraggingSourceOperationMask`, GTK4 from
   `Gdk.Drop.GetActions()`.
2. **A common effect resolver** maps `(sourceAllowed, requested, modifiers, platform
   default)` to the effect shown and returned. Windows, macOS, and GTK4 each have slightly
   different default-modifier conventions; the resolver owns that table once.
   `Copy`, `Move`, `Link`, and `None` map to `DROPEFFECT_*`, `NSDragOperation`, and
   `Gdk.DragAction` without silently dropping `Link`.

The handler API stays the same (`DragEventArgs.Data`, `Location`, `Modifiers`,
`AllowedEffects`, `Effect`; `AddDragEnterHandler` etc.), so existing handlers are
unaffected.

## 6. Native adapters

The common feature owns canonical formats, codecs, and `DataObject`; the platform adapters
own native format enumeration, reads, registration, and (later) drag-out. Backends stay
free of any reference to the feature package.

### 6.1 Windows

Keep the hand-built COM target under NativeAOT - it works and must keep its careful
reference-count discipline - and broaden it:

* **Enumerate**: implement `EnumFormatEtc(DATADIR_GET)` on the incoming `IDataObject` and
  `QueryGetData` for offered formats; this is what makes `Formats`/`Contains` cheap and
  makes unknown formats visible.
* **Read on demand**: request one format at a time; support `TYMED_HGLOBAL` and
  `TYMED_ISTREAM` (PNG, HTML, and virtual files are often offered as streams). Release
  every `STGMEDIUM` correctly; hold one owned reference per drag session rather than
  `AddRef`/`Release` around every parse, and never release the shell's borrowed pointer.
* **Formats**: `CF_HDROP`, `CF_UNICODETEXT`/`CF_TEXT`, `HTML Format` (parsed to fragment),
  `text/html`, `text/uri-list`, `CFSTR_INETURLW`, `CFSTR_FILEDESCRIPTORW` +
  `CFSTR_FILECONTENTS` (virtual files, including "FileGroupDescriptorW"/"FileContents"
  naming variants), `PNG`, `CF_DIB`/`CF_DIBV5`, `JFIF`, `Rich Text Format`, plus anything
  discovered by enumeration.
* **Effects**: record source effects at `DragEnter`; honor `CFSTR_PREFERREDDROPEFFECT`
  on the source side later.
* **Drag out**: a hand-built `IDataObject` + `IDropSource` passed to `Ole.DoDragDrop` at
  the message-loop dispatch boundary, supporting delayed rendering and preferred drop
  effect (section 8). Drag image feedback via `IDragSourceHelper`/layered window is optional
  polish.
* Keep `OleInitialize` per thread, `RevokeDragDrop` before HWND destruction, and re-registration
  on `WindowPhase.NativeWindowRecreated` as today.

### 6.2 macOS

The backend currently hands the sink a fixed `AppKitDragPayload` struct (`Files`,
`Text`). Replace it with a **lazy pasteboard reader**:

* `IAppKitDragSink` gains the list of pasteboard types the feature wants registered;
  the view calls `RegisterForDraggedTypes` with those (default: file URL, plain text,
  HTML, RTF, URL, PNG, TIFF, JPEG, HEIC, web image types; additional types from
  registered codecs are appended).
* The payload becomes a reference type with `IReadOnlyList<string> Types`,
  `ReadBytes(uti)`, `ReadString(uti)`, `ReadFileUrls()`, `AllowedEffects`, and
  `Modifiers`, created once per drag and reused across enter/over/drop rather than rebuilt
  from `INSDraggingInfo` each time.
* Use `DraggingSourceOperationMask` for allowed effects and honor modifiers; keep
  `NSDraggingDestination` overrides in the view (they cannot move to another object) but
  keep them thin.
* File reads stay restricted to `NSUrl.IsFileUrl`; web URLs surface through `GetUris()`.
  Support promised files where AppKit offers them (`NSFilePromiseReceiver` /
  promised-file types) by exposing streams through `DroppedFile.OpenRead()`.
* Drag out uses `NSDraggingSource` + `BeginDraggingSessionWithItems:event:source:` started
  at the tail of the view's mouse-event override (after Kolvir application code returns,
  using the current `NSEvent`), `NSDraggingItem` for the drag image, and
  `DraggingSessionEnded` for the result (section 8).

### 6.3 Linux (GTK4)

The text-only target pair is the largest gap. GTK4 exposes both content formats and
asynchronous reads, so:

"Bounded async reads" here means GDK has no synchronous "give me the dropped bytes" call:
`gdk_drop_read_async` and the GIO stream read complete later on the main-loop context via
callbacks, while GTK's drag signal handlers are synchronous and must return an action
immediately. Because Kolvir's handlers are synchronous too, the adapter has to bridge the
two: it starts the native async read, drives the default main context until that read
completes, and refuses to wait forever or buffer without limit. The bounds mirror the ones
already in `Gtk4Clipboard`: a 2-second deadline for the wait, a 64 KiB chunk size, and a
64 MiB cap on a fully materialized value. On timeout or over-cap the format reads as
unavailable rather than hanging the UI; small common formats can instead be preloaded when
the drag is accepted so the synchronous path finds them already in hand. A future async
read API on `DataObject` would remove the pump, but the current synchronous handler shape
makes the bounded bridge the compatible option.

* Use `Gdk.Drop.GetFormats()` to discover every offered MIME type at accept/enter, rather
  than inferring kind from one string target.
* Register targets for the GTypes the feature understands (`GObject.Type.String` for
  text/HTML/URI-list handling, `Gdk.FileList` for files, `Gdk.Texture` for images) and
  read any other MIME through `gdk_drop_read_async` with the bounded pump described above,
  mirroring `Gtk4Clipboard`'s deadline-based pattern. A spike should confirm the
  cleanest GirCore binding for arbitrary-MIME reads and custom content GTypes.
* Handle `Gdk.FileList` directly where possible instead of only parsing newline text;
  keep the text fallback, and handle `application/vnd.portal.filetransfer` as an
  asynchronous portal transfer with timeout rather than refusing it.
* Read `text/html` to a fragment (strip any HTML envelope if present), `text/uri-list`
  into `FileDrop`/`UriList`, images to PNG, and `text/plain` last.
* Use `Gdk.Drop.GetActions()` for allowed effects, and keep the "optimistic Copy until
  preload completes" rule only as a fallback when a drag's formats are not yet readable.
* Drag out starts explicitly with `Gdk.Drag.Begin` at the tail of the GTK input callback
  (because `Gtk.DragSource` only starts from its own gesture), using a
  `Gdk.ContentProvider` union (bytes/string/file list/texture) and connecting
  `Gdk.Drag.OnDndFinished`/`OnCancel` to act on the selected action (section 8). Drag icon
  support is a spike; default native feedback is the fallback.

## 7. Extensibility

The WiroGen workaround is the acceptance test for the extension story: an application
should never need to copy a native target or reflect into `DragDropRouter`.

* **Built-ins cover the browser-image case on all platforms** (HTML, URI list, images,
  files), so WiroGen deletes `Win32HtmlDropTarget.cs`, the custom hook, and the
  `#if WINDOWS` branch in `Program.cs`, leaving `services.AddDragDrop()` everywhere.
* **Format codecs are extensible.** `AddDragDrop()` accepts options or services that
  register an `IDragDropFormatCodec`: a canonical `DataFormat`, the platform aliases
  (Windows format name/ID, macOS UTI, GTK MIME), and encode/decode. Unknown formats are
  still visible as raw `Custom` entries, so many extensions need no codec at all.
* **A supported low-level route seam** is published for the rare third-party platform
  adapter that must feed events itself: a minimal public `DragDropRoute.For(window)` with
  `DragEnter`/`DragOver`/`DragLeave`/`DragDrop` (a thin wrapper over the internal
  router), instead of reflection. Normal applications never touch it. The feature-cost
  budget is unchanged because it lives in the opt-in feature assembly.
* **No replacement hook.** `AddDragDrop()` registers the one native target per window.
  Extra formats are added before it registers; two targets on one HWND (the reason
  WiroGen had to skip `AddDragDrop()` on Windows) is no longer a supported pattern.

## 8. Drag out (source)

Drop support is the first milestone; drag out completes the feature. The source API is
explicit-only: the application decides when a drag starts and supplies the payload. There is
no implicit drag threshold, `AllowDrag` gesture recognizer, or automatic content inference.
The shape follows WinForms `Control.DoDragDrop`, but returns a task instead of blocking on a
synchronous internal loop.

### 8.1 Public API

```csharp
public static class DragDropControlExtensions
{
    extension(Control control)
    {
        public Task<DragDropEffects> DoDragDropAsync(
            DataObject data,
            DragDropEffects allowedEffects,
            DragDropSourceOptions? options = null);
    }
}

public sealed class DragDropSourceOptions
{
    public SKBitmap? DragImage { get; set; }
    public SKPoint DragImageHotspot { get; set; }
    public Func<DragDropQueryContinueEventArgs, DragDropAction>? QueryContinueDrag { get; set; }
    public Action<DragDropFeedbackEventArgs>? GiveFeedback { get; set; }
    public Action<DragDropEndedEventArgs>? DragEnded { get; set; }
}

public enum DragDropAction { Continue, Drop, Cancel }
```

`DragDropQueryContinueEventArgs` carries the current modifiers, `EscapePressed`, and allowed
effects. `DragDropFeedbackEventArgs` carries the effect currently proposed by the target,
pointer location, and modifiers. `DragDropEndedEventArgs` carries the final effect, whether
the drag was canceled, and any terminal error.

Calling `DoDragDropAsync` returns immediately with a pending task. The call must be made on
the control's UI thread while a pointer gesture is active (mouse button down, usually from a
mouse-move/dragged handler). Null arguments, an empty `DataObject`, and `allowedEffects ==
None` fail synchronously; detached/disposed controls, no active gesture, and a second pending
or active drag on the same UI thread complete the returned task as faulted with
`InvalidOperationException`. The task uses `RunContinuationsAsynchronously`, so application
continuations cannot re-enter a native drag callback.

### 8.2 Start handoff: no application code beneath the drag

The initiating application handler must finish before the native drag session starts, and no
other native input event may be processed in between. On all platforms we therefore use a
**pending request serviced at the native dispatch boundary**, rather than a posted message,
a zero-delay timer, or a run-loop callback:

* **Windows** — `DoDragDropAsync` records a pending request scoped to the current message
  dispatch. `Win32ApplicationBackend` checks the thread's pending request after
  `DispatchMessageW` returns and before fetching the next message, in both `Pump()` and
  `RunNestedLoop(...)` (and the menu loop / idle path where a handler can run). The pending
  request remembers the loop/dispatch scope that created it, so an unrelated nested loop
  cannot consume it. At that boundary it revalidates the window, control, button state, and
  pending state, hands pointer capture over, then calls `Ole.DoDragDrop` with the native
  `IDataObject`/`IDropSource`. OLE may run its own nested loop until the drag ends.
* **macOS** — `NSApplication` owns the run loop, so our boundary is the tail of
  `AppKitSkiaView`'s mouse overrides (`MouseDown`, `MouseDragged`, right/other mouse variants).
  The view dispatches into `_host` (all Kolvir application handlers), then, after the host
  returns and before returning to AppKit, checks its pending request and calls
  `BeginDraggingSessionWithItems:event:source:` with the current `NSEvent`. Do **not** retain
  the event and start from a later run-loop block or timer: the event/button context may be
  stale. `NSDraggingSession` is asynchronous; the task completes from
  `DraggingSessionEnded`. If the handler opened a modal dialog after calling
  `DoDragDropAsync`, the view override is blocked until it closes, so the boundary validation
  must cancel a now-stale request (button up, modal session, window gone).
* **GTK4** — `Gtk.DragSource` only starts from its built-in gesture and exposes no public
  begin method, so explicit drag-out uses `Gdk.Drag.Begin(surface, pointerDevice,
  contentProvider, actions, dx, dy)` directly. The backend services a pending request at the
  tail of the GTK input callback that dispatched into `_host`, while the pointer device,
  surface, and coordinates are still current; it validates the gesture/window and returns a
  `Gdk.Drag`. Completion uses `Gdk.Drag.OnDndFinished`/`OnCancel` and `SelectedAction`.

The pointer-gesture requirement is uniform: callers should not start a drag from a timer,
idle callback, keyboard handler, or after the pointer button was released. Windows validates
this at the boundary; macOS and GTK4 also require a live event context there. A window that
closes/disposes while a request is pending cancels it. An active native drag is allowed to
finish; cleanup and completion still run when the platform reports the end. At most one
pending/active outbound drag is supported per UI thread; concurrent calls are rejected.

### 8.3 Native source adapters and content mapping

The common feature converts a `DataObject` into the canonical platform views; adapters own
native format registration and plumbing. Backends remain free of feature references and
expose narrow source seams (pending-start service hooks, drag source callbacks, event
context, and pointer-capture handoff).

| Canonical view | Windows | macOS | GTK4 |
|---|---|---|---|
| Text | `CF_UNICODETEXT` (+ `CF_TEXT` fallback) | `public.utf8-plain-text` | `text/plain;charset=utf-8` / `UTF8_STRING` |
| HTML | `HTML Format` (CF_HTML envelope) + `text/html` | `public.html` | `text/html` |
| RTF | `Rich Text Format` | `public.rtf` | `text/rtf` / `application/rtf` |
| PNG image | `PNG` (plus DIB conversion if needed) | `public.png` | `image/png` |
| File list | `CF_HDROP` | `public.file-url` items | `Gdk.FileList` (and `text/uri-list`) |
| URI list | `text/uri-list` + `CFSTR_INETURLW` | `public.url` / `public.file-url` | `text/uri-list` |
| File promises | `FileGroupDescriptorW` + `FileContents` streams | `NSFilePromiseProvider` | portal transfer / temporary files |
| Custom raw format | registered clipboard format by name | pasteboard type by name | valid MIME bytes |
| In-process token | registered `Kolvir.DragSourceToken.v1` | `com.kolvir.drag-source-token.v1` | `application/x-kolvir-drag-source-token-v1` |

Windows uses hand-built `IDataObject` + `IDropSource` for NativeAOT/CFG safety. The data
object supports delayed rendering, `EnumFormatEtc`, `QueryGetData` (without triggering reads),
`TYMED_HGLOBAL` and `TYMED_ISTREAM`, `CFSTR_PREFERREDDROPEFFECT`, virtual file descriptors and
contents, and custom formats. The drop source implements `QueryContinueDrag`/`GiveFeedback`
and returns the final effect. macOS uses one or more `NSDraggingItem`s with pasteboard
items/data providers, converts `DragImage` to an `NSImage` dragging frame/hotspot, and
implements `NSDraggingSource` (`DraggingSessionEnded`, `DraggingSessionMoved`, operation mask).
GTK4 builds a `Gdk.ContentProvider` union (using `gdk_content_provider_new_union` if GirCore
does not expose it), maps actions to `Gdk.DragAction`, and uses the pointer device/surface at
the dispatch tail.

Rendering is lazy or bounded per platform: Windows delayed rendering, AppKit pasteboard data
providers where available (otherwise a bounded snapshot of each offered view), and GTK4
providers built from the canonical views at start (with a spike for a lazy custom
`Gdk.ContentProvider` if needed). Only offered views are read, reads use the existing
`DataObject` caching/bounds, and a failed read makes that format unavailable rather than
breaking the drag. Drag images are best-effort: native/Windows layered-window feedback is
polish, macOS supports `NSDraggingItem` frames, and GTK4 may fall back to the platform
default until a drag-surface/icon path is implemented. File promises/virtual-file outbound
streams are a later parity phase; real file paths, text, HTML, RTF, PNG, URI lists, and
custom raw formats are the first milestone.

### 8.4 In-process rich objects

A private, random per-session token is registered while the request is pending/active. The
native source offers the token format alongside the OS-visible formats. Each platform's drop
adapter checks for the token first; when it resolves to an active session in this process it
routes the live `DataObject` directly through the existing router/handlers (so custom live
objects need no serialization), and otherwise falls back to wrapping the native dropped data
as today. External applications simply ignore the unknown custom format. A missing, expired,
or spoofed token falls back to normal native decoding; the token grants no cross-process
trust. A custom format whose value is not bytes/text is therefore usable only in-process
through the token; platform source adapters offer raw custom bytes/text to external targets
and skip non-serializable object values.

### 8.5 Callbacks, effects, and completion

`DragEnded` is invoked once on the UI thread for every path (normal drop, cancel, error,
window close, failed start) before the task completes; a failing callback is reported through
the application unhandled-exception boundary and never skips cleanup. The task result is the
final native effect intersected with `allowedEffects`, or `None` when canceled/refused;
`DragEnded` carries the canceled flag and error. `QueryContinueDrag` is fully controllable on
Windows (OLE callback: Escape cancels, button release drops, callback can cancel/drop/continue).
macOS and GTK4 lack an equivalent veto/query hook; there the callback is a best-effort
notification (move/escape/cancel where observable) and the return action is honored only to
the extent the platform source API allows. `GiveFeedback` observes effect/location changes;
custom cursor feedback is native on Windows and limited on macOS/GTK4, whose native drag
cursors remain authoritative. No callback may throw into a native frame; exceptions are
routed through `Application.HandleNativeBoundary`.

`DataObject` remains caller-owned for the duration of the session (the session keeps it
referenced and unregisters the token at completion). The feature does not call the internal
`DataObject.Release()` on an application-supplied object; a platform-backed `DataObject`
received from a drop is only valid during that drop and should not be retained for a later
drag. `DragDropSourceOptions` values are snapshotted when the pending request is created
(including the drag image and callback delegates), so later mutation of the options object
does not change an in-flight drag.

### 8.6 Application usage examples

These examples show the intended application shape. The key rule in
all of them is that `DoDragDropAsync` is called from inside the pointer event/gesture dispatch
(before any `await` on that path); the framework defers the native start until the dispatch
boundary described in section 8.2.

#### Drag text and HTML from a custom control

The application decides when the press-and-move gesture becomes a drag; it does not use a
built-in gesture recognizer.

```csharp
using SkiaSharp;
using Kolvir;
using Kolvir.Feature.DragDrop;

public sealed class DraggableHtmlLabel : Control
{
    private bool _pressed;
    private bool _dragging;
    private SKPoint _pressPoint;

    public string PlainText { get; set; } = "";
    public string Html { get; set; } = "";

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _pressed = true;
            _dragging = false;
            _pressPoint = e.Location;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_pressed || _dragging)
        {
            return;
        }

        var dx = e.Location.X - _pressPoint.X;
        var dy = e.Location.Y - _pressPoint.Y;
        if (dx * dx + dy * dy < 16 * 16)
        {
            return;
        }

        _dragging = true;
        _ = DragAsync(); // DoDragDropAsync is called synchronously before the first await
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            _pressed = false;
            _dragging = false;
        }
    }

    private async Task DragAsync()
    {
        var data = DataObject.FromHtml(PlainText, Html);

        var effect = await this.DoDragDropAsync(
            data,
            DragDropEffects.Copy | DragDropEffects.Move);

        if (effect == DragDropEffects.Move)
        {
            DeleteOriginal();
        }
    }

    private void DeleteOriginal()
    {
        // Delete or clear the source content after the receiver accepted a move.
    }
}
```

#### Drag files with a thumbnail, custom bytes, and callbacks

```csharp
private async Task DragFilesAsync(
    Control dragSource,
    IReadOnlyList<string> paths,
    SKBitmap thumbnail,
    byte[] metadataJson)
{
    var data = DataObject.FromFiles(paths);
    data.SetImagePng(EncodePng(thumbnail)); // optional rich representation
    data.SetText(string.Join(Environment.NewLine, paths));
    data.SetData(DataFormats.Custom("application/x-my-app-json"), metadataJson);

    var options = new DragDropSourceOptions
    {
        DragImage = thumbnail,
        DragImageHotspot = new SKPoint(16, 16),
        QueryContinueDrag = e =>
            e.EscapePressed ? DragDropAction.Cancel : DragDropAction.Continue,
        GiveFeedback = e => UpdateEffectIndicator(e.Effect),
        DragEnded = e =>
        {
            if (e.Error is not null)
            {
                LogError(e.Error);
            }
            else if (e.Canceled)
            {
                ShowStatus("Drag canceled");
            }
        },
    };

    var effect = await dragSource.DoDragDropAsync(
        data,
        DragDropEffects.Copy | DragDropEffects.Move,
        options);

    if (effect == DragDropEffects.Move)
    {
        DeleteOriginals(paths);
    }
}
```

`QueryContinueDrag` is fully honored on Windows and best-effort on macOS/GTK4 (section 8.5).
The task result tells the source what the receiver actually performed; `DragEnded` runs even
when the drag is canceled or fails, so cleanup does not depend on the task executing a
continuation.

#### Drag and drop a live in-process object

A custom value that is not bytes/text stays inside the process through the token, while the
same `DataObject` also offers standard text (and optionally serialized JSON) to external
applications.

```csharp
public sealed record CardDragItem(Guid Id, string Title);

var cardFormat = DataFormats.Custom("application/x-my-app-card");

private async Task DragCardAsync(Control card, CardDragItem item, byte[] metadataJson)
{
    var data = new DataObject();
    data.SetText(item.Title);
    data.SetData(cardFormat, item); // live object; resolved by the in-process token
    data.SetData(DataFormats.Custom("application/x-my-app-json"), metadataJson);

    await card.DoDragDropAsync(
        data,
        DragDropEffects.Copy | DragDropEffects.Move);
}

// On a drop target in the same application:
dropZone.AllowDrop = true;
dropZone.AddDragDropHandler((_, e) =>
{
    if (e.Data.GetData(cardFormat) is CardDragItem item)
    {
        ImportCard(item);
        e.Effect = DragDropEffects.Copy;
        return;
    }

    if (e.Data.GetFiles() is { Length: > 0 } files)
    {
        ImportFiles(files);
        e.Effect = DragDropEffects.Copy;
        return;
    }

    if (e.Data.GetBytes(DataFormats.Custom("application/x-my-app-json")) is { } json)
    {
        ImportJson(json);
        e.Effect = DragDropEffects.Copy;
        return;
    }

    e.Effect = DragDropEffects.None;
});
```

#### Starting timing

```csharp
// Good: call while the pointer event is still being dispatched.
label.AddMouseMoveHandler((_, e) =>
{
    if (ShouldStartDrag(e))
    {
        _ = label.DoDragDropAsync(data, DragDropEffects.Copy);
    }
});

// Avoid: a timer or a continuation can run after the gesture event has finished;
// there is no valid native event context to start the drag from.
_ = Task.Run(async () =>
{
    await Task.Delay(100);
    await label.DoDragDropAsync(data, DragDropEffects.Copy); // no active pointer gesture
});
```

An application may await the task inside a UI event handler, but the call itself must happen
during the dispatch (an `async` handler that reaches `DoDragDropAsync` before its first
`await` is fine). On the task result, use `DragDropEffects.Move` only to decide whether to
remove the original; the native result is already intersected with `allowedEffects`.

## 9. Lifecycle, safety, and bounds

* A drag session owns one `DataObject`/reader, one allowed-effects mask, and one cache;
  everything is released on drop, leave, window close, or native teardown, through the
  existing teardown leases.
* No native content reads happen on `DragEnter`/`DragOver` unless a handler asks for a
  format. Unknown/expensive formats never stall cursor movement.
* Reads are bounded (configurable caps for text/HTML and images; streams are chunked;
  virtual files are never buffered whole) and failure-tolerant: a refused or broken source
  reads as absent, never an exception into a native frame.
* Data is untrusted: image decoding is guarded, HTML is only a string (never rendered or
  fetched by the library), and URI parsing is lenient.
* `Application.HandleNativeBoundary` remains the guard at every native entry point.
* Platform notes to document rather than hide: Windows UIPI prevents a non-elevated drag
  source from dropping into an elevated window; macOS sandboxed apps may need
  security-scoped access to dragged file URLs; Wayland file transfers may route through
  the xdg portal with an async timeout.

## 10. Implementation plan

1. **Content model and shared codecs (common).**
   Add canonical formats (`Rtf`, `ImagePng`, `UriList`), lazy `IDataSource`-backed
   `DataObject`, `DroppedFile`, and a format registry. Share CF_HTML parse/build and
   file-list parsing with the clipboard layer. Fix allowed-effect tracking in the router
   and add the common effect resolver. Unit tests for all codecs (including malformed
   CF_HTML, URI lists, image conversions) and lazy-read semantics.
2. **Windows rich target.**
   Enumeration, on-demand reads, HTML/URI/image/virtual-file/Raw formats, stream media,
   owned COM reference per drag. Update the demo drop target to display all formats.
   Verify WiroGen can remove its custom target and non-Windows `#if`.
3. **macOS and GTK4 parity.**
   Lazy pasteboard reader and dynamic type registration on AppKit; GTK4 format discovery
   and async bounded reads; images, HTML, URI lists, file lists, promises/portal files.
4. **Virtual files and promises.**
   `CFSTR_FILEDESCRIPTORW`/`CFSTR_FILECONTENTS` streaming, AppKit promised files, GTK
   portal file transfer, surfaced through `DroppedFile`.
5. **Drag source (all platforms) and in-process rich objects.**
   Explicit `DoDragDropAsync`, dispatch-boundary start handoff, native sources on
   Windows/macOS/GTK4, in-process token carrier, callbacks/effects, and drag images.
   Detailed phased plan in section 13.
6. **Extensibility polish and docs.**
   Format codec registration, public `DragDropRoute` seam, updated developer guide,
   platform matrix, and a drag-and-drop guide (currently planned in `docs/nav.yml`).
   Correct the guide's Windows "HTML Format" claim and record the real per-platform table.

## 11. Testing

* **Portable unit tests** (run everywhere): format normalization/aliases, CF_HTML
  parse/build round trips, URI-list parsing, image normalization, `DataObject` lazy
  reads (no read on `Formats`/`Contains`, one read per format per session, cache, size
  cap, failed read), router effect tracking across `DragEnter` -> `DragOver` -> `Drop`,
  and the WiroGen browser-drop fixtures (linked `<img>`, relative/protocol-relative
  sources, CF_HTML envelope, page URL in text) against the feature's decoded `Html`.
* **Fake native readers**: an `IDataSource` test double covers all common code without a
  platform; a Win32 in-process fake `IDataObject` covers COM format enumeration and
  stream media; a headless demo page exercises the router and event sequence.
* **Platform checks**: the demo's drop surface prints every advertised format and its
  decoded views; manual matrix covers dragging from Explorer/Finder/file managers, Chrome
  linked images and raw images, text/HTML/RTF selections, Outlook/browser virtual files,
  and drag-out to each platform's file manager.
* **Integration proof**: WiroGen's `ReferenceDropTests` plus a test that the feature
  decodes CF_HTML on every platform; NativeAOT publish and the feature-cost measurement
  from `FEATURE-COST-POLICY.md` section 8 rerun once the feature is functional.

## 12. Open questions

* **Public naming.** Keep the existing `DataFormats.Text`/`Html`/`FileDrop` names and
  alias them to canonical MIME ids, or migrate to MIME ids in one go? The proposal keeps
  the existing names as the public constants (source compatibility) and shares
  `ClipboardFormats` normalization internally; this is an API-shape decision to confirm.
* **GTK4 outbound laziness.** Confirm whether GirCore/GTK4 can host a lazy custom
  `Gdk.ContentProvider` cleanly; if not, outbound GTK4 snapshots canonical views at drag
  start within existing bounds and documents that difference.
* **Outbound drag images on GTK4.** Confirm the drag-surface/icon path with `Gdk.Drag.Begin`;
  if it requires Gtk.DragSource's gesture-owned icon, ship default platform feedback first.
* **GTK4 reads.** Confirm the cleanest GirCore/GDK path for arbitrary-MIME synchronous
  delivery to the existing synchronous handler API (preload small formats; bounded pump
  for on-demand reads), and whether a future async read API is preferable.
* **Image memory.** Is "PNG bytes + explicit `GetImage()` decode" enough, or should very
  large dropped images also be offered as streams with a size threshold?
* **HTML provenance.** Keep `XML/HTML` fragment only, or expose envelope `SourceURL` and
  raw `HTML Format` as well (through `Custom`)? The proposal strips the envelope from
  `Html` and feeds `SourceURL` into `UriList` when no URI format is offered.

## 13. Outbound drag implementation plan

This plan builds on the current rich drop-side work. It is ordered so the portable session
and data plumbing can be tested without a desktop while each native source lands behind the
same contract. Each phase should leave the tree building and its tests green.

### Phase 0 - Baseline and sequencing

1. Run the existing drag/drop test suite (`Kolvir.Feature.DragDrop.Tests`) and the Windows
   clipboard/backend tests; confirm the current 70 drag/drop tests and demo build are clean.
2. Land the drop-side redesign before starting outbound work as a separate change. It is the
   prerequisite for the source adapters (canonical views, lazy `DataObject`, token format
   plumbing, and platform seams are all shared).

### Phase 1 - Common source API and session orchestration

Files/components:

* `common/DragDropSourceOptions.cs`, `DragDropSourceEventArgs.cs`, and `DragDropAction`:
  options snapshot, `QueryContinueDrag`/`GiveFeedback`/`DragEnded` callbacks, drag image and
  hotspot, and callback exception policy.
* `common/DragDropControlExtensions.cs`: add
  `DoDragDropAsync(this Control, DataObject, DragDropEffects, DragDropSourceOptions?)`.
  Validate arguments/control/UI-thread state synchronously where appropriate; return a
  task for pending/runtime outcomes.
* `common/DragDropSourceSession.cs` and `common/DragDropSourceManager.cs`: per-UI-thread
  session state machine (`Pending -> Servicing -> Active -> Completed`), at most one pending
  or active request, pending scope token, validation/cancel paths, task completion source
  with `RunContinuationsAsynchronously`, exactly-once `DragEnded`, cleanup in `finally`.
* `common/DragDropSourceRegistry.cs`: random per-session token and local lookup for live
  `DataObject` in-process drops; no token leaks after completion.
* An internal `IDragDropSourcePlatform` seam implemented per platform (or per-platform
  adapter injected by the service registration). The common coordinator must be testable
  with a fake platform that reports `CanStart`, `Start`, cancellation, and completion.
* Shared encoding helpers in `common/DragDataConversions.cs` or a new
  `common/DragSourceEncoders.cs`: CF_HDROP/DROPFILES layout, CF_HTML build from fragment,
  UTF-16/UTF-8 text, URI-list serialization, preferred-effect conversion, and bounds checks.
  Platform adapters consume these instead of duplicating conversion logic.

Tests:

* Fake-platform unit tests: explicit start only; a pending request is not active until the
  backend boundary services it; no-gesture/detached/disposed/window-closing/second-call
  failures; boundary validation cancels stale requests; `DragEnded` fires once on success,
  cancel, error, and shutdown; callback exceptions do not skip cleanup; continuations do not
  run synchronously inside the completion callback; options are snapshotted.
* Token tests: resolve active token, reject/fallback unknown/expired/spoofed token, remove on
  every completion path.
* Encoder tests: CF_HDROP with multiple Unicode paths and double-NUL termination, URI-list,
  CF_HTML envelope from fragment, UTF encodings, size/empty behavior, and no read of
  unoffered formats.

Acceptance: portable tests pass on `net10.0` and `net10.0-windows`; adding the extension API
does not force native work when no drag is started.

### Phase 2 - In-process token plumbing on drop targets

* Add token constants/helpers per platform:
  Windows `Kolvir.DragSourceToken.v1` registered format; macOS
  `com.kolvir.drag-source-token.v1`; GTK4
  `application/x-kolvir-drag-source-token-v1`.
* Update the three drop-side adapters to check for the token before wrapping native data:
  * `windows/Win32DropTarget.cs` / `Win32DragData.cs` (read token once per native drag,
    resolve live `DataObject`, never release the live object on leave/drop).
  * `macos/AppKitDragDropWindowHook.cs` / `AppKitDragData.cs`.
  * `linux/Gtk4DropTargets.cs` / `Gtk4DragData.cs`.
* Keep the normal native fallback intact for external drags and stale/invalid tokens; only
  use the token when it resolves to an active local session.
* Tests: adapter-level token parse/resolve/fallback with fake native payloads; confirm live
  custom formats survive an in-process route with no serialization; confirm external/native
  data path is unchanged.

### Phase 3 - Windows source and loop-boundary start

Backend seam and dispatch:

* Add a Win32 thread-scoped drag-start scheduler/host reachable from the window backend.
  Associate each pending request with the active dispatch scope/loop that was running when
  `DoDragDropAsync` was called.
* In `Win32ApplicationBackend.cs`, service the scheduler after `DispatchMessageW` returns
  and before the next message in `Pump()` and `RunNestedLoop(...)`, plus the menu loop and
  idle path. Do not service a parent scope's pending request from an unrelated nested loop.
* Add pointer-capture handoff/restore and native boundary guards; ensure services registered
  with `RegisterNativeTeardown` clean up pending requests when the window is destroyed.

Feature/native objects:

* `windows/Win32DragDataSource.cs`: hand-built COM `IDataObject` (NativeAOT/CFG-safe vtables)
  over `DataObject`: `EnumFormatEtc`, `QueryGetData` without reads, delayed `GetData`,
  `TYMED_HGLOBAL`/`TYMED_ISTREAM`, `CF_UNICODETEXT`/`CF_TEXT`, `HTML Format`/`text/html`,
  `Rich Text Format`, `PNG` (and DIB conversion if required), `CF_HDROP`, `text/uri-list`,
  `CFSTR_INETURLW`, `CFSTR_PREFERREDDROPEFFECT`, custom registered formats, and the
  in-process token. Virtual-file `FileGroupDescriptorW`/`FileContents` can start in Phase 6.
* `windows/Win32DragDropSource.cs`: hand-built `IDropSource`; `QueryContinueDrag` maps
  Escape/button release/callback actions; `GiveFeedback` maps effect changes and callback;
  final effect is intersected with allowed effects.
* `windows/Win32DragSource.cs` (feature adapter): builds the source/native data object,
  schedules through the Win32 host, calls `Ole.DoDragDrop` at the dispatch boundary, releases
  COM resources, completes the common session, and unregisters the token.
* Optional Windows drag image via `IDragSourceHelper`/layered window behind an
  option; default OLE feedback until that polish is verified.
* Update `Win32DragDropWindowHook` / service registration to install source support and
  ensure `OleInitialize`/STA assumptions are honored.

Tests and verification:

* Verified locally on Windows with the real-pointer harness: a drag starts at the
  post-dispatch boundary, reaches the app's own drop surface with a `Copy` result and the
  same live custom object, and Escape cancels with `None`/`canceled=True`; the COM
  data-source probe also renders every offered format through the hand-built vtable.
* Unit-test `Win32DragDataSource` by invoking its COM vtable/interface directly: format
  enumeration and names, `QueryGetData` does not call `DataObject` reads, delayed renders
  for each format, stream/HGLOBAL paths, custom formats, preferred effect, token, malformed
  or failed reads.
* Unit-test `IDropSource`: Escape, button release, callback override, give-feedback mapping,
  effect masking.
* Backend tests for `Win32DragStartScheduler`: pending fires only at the owning dispatch
  boundary; nested loop does not steal it; invalid window/button/pending cancels; exceptions
  clean up; no pending work is a no-op.
* Demo/manual: drag text/HTML/image/files/custom to Explorer, Chrome, Notepad/Word, and the
  demo's own drop surface; verify result effects and `DragEnded`, cancel/escape, drop outside,
  window close while pending/active, and modal-dialog-after-call invalidation.
* Run NativeAOT publish and the feature-cost check from `FEATURE-COST-POLICY.md` once the
  Windows source is functional.

### Phase 4 - macOS source and event-tail start

Backend seam and view timing:

* Extend `AppKitWindowBackend`/`AppKitSkiaView` with a source sink seam (parallel to
  `IAppKitDragSink`) and a pending-start slot.
* Wrap the view's mouse overrides (`MouseDown`, `MouseDragged`, `RightMouseDown`,
  `RightMouseDragged`, `OtherMouseDown`, `OtherMouseDragged` as applicable) so the active
  `NSEvent` is captured, `_host` dispatch runs to completion, and then the pending drag is
  serviced before returning to AppKit. No timer/run-loop-block deferral.
* Boundary validation: valid mouse event, pointer button still down (`NSEvent`),
  window/key state, no modal session, view/window alive; cancel a stale pending request after
  a handler-opened modal dialog or window close.
* Add the drag source implementation (`NSDraggingSource` protocol methods):
  `DraggingSourceOperationMaskForLocal`, `DraggingSessionWillBegin`,
  `DraggingSessionMoved`, `DraggingSessionEnded`; map `NSDragOperation` to
  `DragDropEffects`; expose move/end callbacks to the feature sink.
* Build `NSDraggingItem` pasteboard items/data providers; convert `DragImage`/hotspot to an
  `NSImage`/dragging frame; use one item per real file URL and rich representations on the
  primary item (or as appropriate for multiple items); include the in-process token type.

Feature adapter:

* `macos/AppKitDragSource.cs`: map `DataObject` views to UTIs/types: `public.utf8-plain-text`,
  `public.html`, `public.rtf`, `public.png`, `public.file-url`, `public.url`, custom pasteboard
  types, and token. Recent macOS rejects the legacy `Apple HTML pasteboard type` as an invalid
  UTI, so the source must not set it (the drop side still reads it if present). Use lazy
  `NSPasteboardItemDataProvider` callbacks where the binding permits; otherwise snapshot each
  offered view within bounds and document it.
* Hook source registration/cleanup into `AppKitDragDropWindowHook` or a companion hook;
  preserve existing destination behavior. File promises (`NSFilePromiseProvider`) remain
  Phase 6.

Verification (macOS workload required):

* Verified on macOS 27 arm64: feature and demo build cleanly; a real-pointer harness drags
  text/HTML/custom data into the app's own drop surface and receives the same live custom
  object with `Copy` completion, and Escape cancels with `None`/`canceled=True`. The harness
  also confirmed that setting the legacy Apple HTML type logs an invalid-UTI warning, which
  the source no longer emits.
* Manual: drag to Finder/TextEdit/Chrome/Safari; verify delayed start after the handler
  returns, current `NSEvent` handoff, modal-dialog cancellation, no duplicate app mouse
  events, cancel/drop outside, and task completion from `DraggingSessionEnded`.

### Phase 5 - GTK4 source and explicit `Gdk.Drag.Begin`

Backend seam and input timing:

* Wrap the GTK input callbacks in `Gtk4SkiaView` (press/motion/release paths that call
  `Host.ProcessMouse*`, including `OnPressed`, `OnReleased`, and the motion handler around
  `Host.ProcessMouseMove`) to service a pending source request at the tail of the callback
  after host code returns. Capture the current pointer device (`Gdk.Seat.GetPointer`),
  surface, coordinates, and validation state; do not use a timer or GLib idle callback.
* Validate pointer gesture/button state, view/window alive, and no stale release; expose a
  source seam on `Gtk4WindowBackend` parallel to the drop targets.
* Start with `Gdk.Drag.Begin(surface, device, provider, actions, dx, dy)`; connect
  `OnDndFinished`, `OnCancel`, and `OnDropPerformed` as appropriate, read `SelectedAction`
  for the final effect, and dispose the `Gdk.Drag`/providers on every path.
* Build `Gdk.ContentProvider` union support: use the proper provider per canonical view
  (bytes/string/file list/texture), and P/Invoke `gdk_content_provider_new_union` if GirCore
  does not expose union construction. Spike whether a lazy custom `Gdk.ContentProvider` is
  practical; otherwise materialize offered views at start within existing bounds.
* Drag icon support via drag surface/`Gtk.DragIcon` is a spike; fall back to native default
  feedback if `Gdk.Drag.Begin` does not expose a clean icon path.

Feature adapter:

* `linux/Gtk4DragSource.cs`: map `DataObject` to `text/plain;charset=utf-8`/`UTF8_STRING`,
  `text/html`, `text/rtf`/`application/rtf`, `image/png`, `Gdk.FileList`/`text/uri-list`,
  custom MIME bytes, and `application/x-kolvir-drag-source-token-v1`; map `DragDropEffects`
  to `Gdk.DragAction`; connect completion/cancel to common session cleanup and callbacks.
* Integrate source setup with `Gtk4DragDropWindowHook` / service registration and native
  teardown.

Verification:

* Verified on Linux (`net10.0` build, 88 feature tests): a real-pointer harness under a
  headless Wayland GNOME compositor drags text/HTML/custom data into the app's own drop
  surface with the same live custom object and `Copy` completion, and Escape cancels with
  `None`/`canceled=True`. Native GDK symbols must be resolved through the GTK backend's
  `DllImport` resolver because the resolver is per-assembly.
* Manual: drag text/HTML/RTF/PNG/files/custom to file manager, text editor, browser; verify
  explicit `Gdk.Drag.Begin` timing, effects, callbacks, and file-list/portal behavior under
  X11 and Wayland.

### Phase 6 - File promises, virtual files, and platform polish

* Windows: `FileGroupDescriptorW` + `FileContents` streams for `DroppedFile`/promise payloads;
  stream out without buffering whole files; clean up temp resources.
* macOS: `NSFilePromiseProvider` + promise writing from streams/temp files; cancellation
  cleanup; verify Finder/other promise receivers.
* GTK4: portal file transfer/temporary-file path for virtual promised files; temp-file
  cleanup on every end/cancel path.
* Finalize per-platform drag images and `QueryContinueDrag`/`GiveFeedback` best-effort
  behavior; document the capability matrix and ensure unsupported hooks are harmless.
* Add callback/feedback tests for the platform-honored paths and manual matrix entries for
  promised/virtual files.

### Phase 7 - Demo, docs, and hardening

* Extend `KolvirDemoApp` with an explicit drag-source surface and a drop surface that prints
  every advertised/decoded format and shows live in-process custom-object identity; update
  `dev-docs/DEVELOPER-GUIDE.md` with `DoDragDropAsync`, callbacks, result/cancel semantics,
  the pointer-gesture rule, and platform capability notes.
* Run the full portable/platform test suites, zero-warning builds, NativeAOT publish, and the
  feature-cost measurement. Re-run WiroGen's drop integration proof to ensure no regression.
* Audit lifecycle/security: token secrecy and cleanup, COM/GObject/NSObject disposal on all
  paths, main-thread callback guarantees, modal/nested-loop invalidation, window close during
  pending/active drag, failed reads, drag-image ownership, and temp-file cleanup.

### Deliverable / acceptance for the outbound feature

* `Control.DoDragDropAsync` works explicitly on all three platforms, returns immediately with
  a task, starts only after initiating Kolvir application code has returned at the native
  dispatch boundary, and never leaves application code on the stack beneath the drag.
* In-process drags resolve the live `DataObject` through the private token while external
  targets receive the native formats; external drags into the app continue through the rich
  drop adapters.
* All completion paths invoke `DragEnded` exactly once and complete the task with the
  effective result; cancellation, invalidation, exceptions, and shutdown clean up native and
  managed state.
* Core formats (text, HTML, RTF, PNG, file list, URI list, custom raw) work cross-platform;
  promised/virtual files and full drag-image/feedback polish are tracked in Phase 6.
