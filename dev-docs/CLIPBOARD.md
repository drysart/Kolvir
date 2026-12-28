# Clipboard

Kolvir's clipboard API is a single content model over three different native clipboard protocols.
Text-only callers keep the original `GetText`/`SetText` and `GetHtml`/`SetHtml` calls; richer callers
read and write a `ClipboardContent` carrying several formats at once.

## Content model

`ClipboardContent` is an immutable snapshot - or a request to publish one - keyed by canonical
format identifiers from `ClipboardFormats`:

| Canonical name | Payload | Windows | macOS | Linux (GTK4) |
| --- | --- | --- | --- | --- |
| `text/plain` | UTF-8 text | `CF_UNICODETEXT` (fallback `CF_TEXT`) | `public.utf8-plain-text` / `public.plain-text` / `NSStringPboardType` | `text/plain;charset=utf-8` / `text/plain` |
| `text/html` | UTF-8 HTML fragment, no envelope | `HTML Format` (CF_HTML header built and parsed) | `public.html` / `Apple HTML pasteboard type` | `text/html` |
| `text/rtf` | RTF bytes | `Rich Text Format` | `public.rtf` | `text/rtf` / `application/rtf` |
| `image/png` | PNG bytes | `PNG` plus a converted `CF_DIB` on write; `CF_DIBV5` / `CF_DIB` converted to PNG on read | `public.png` plus a converted `public.tiff` on write; TIFF/JPEG/HEIC/GIF/BMP/WebP converted to PNG on read | `image/png` plus `image/jpeg`, `image/tiff`, `image/bmp`, `image/webp` and `image/gif` converted to PNG on read |
| `text/uri-list` | RFC 2483 `file:` URI list; typed accessor `GetFiles()` returns paths | `CF_HDROP` (`DROPFILES` wide paths) | `public.file-url` items | `text/uri-list` plus `x-special/gnome-copied-files` on write |
| anything else | Raw bytes | Registered format of the same name | Pasteboard type of the same name | MIME type of the same name |

The typed accessors (`GetText`, `GetHtml`, `GetRtf`, `GetImage`/`GetImagePng`, `GetFiles`) are views
over the same format dictionary. `GetData`/`GetString`/`WithData` reach application-specific data,
and `Formats`/`Contains` answer what a snapshot carries. `ClipboardFormats.Normalize` maps native
aliases (`public.html`, `public.file-url`, `PNG`, `text/plain;charset=utf-8`, ...) onto the canonical
names, so callers use one spelling on every platform.

A written content publishes every format it holds in one operation. The platform adapters add the
lossy/legacy twins where they help interoperability without changing the canonical copy: Windows
writes both `PNG` and `CF_DIB`, macOS writes both `public.png` and `public.tiff`, and GTK4 writes
both URI-list flavours for files.

## API surface

* `IClipboard` keeps `GetText`/`SetText` and `GetHtml`/`SetHtml` and adds `Read`, `Write`, `Clear`,
  `GetFormats`, `Contains`, `AddChangedHandler` and `RemoveChangedHandler`. Every newer member has a
  default implementation in terms of the legacy text members, so a text-only adapter still works
  and reports its text/HTML content through the rich API.
* `Clipboard` exposes the same operations as static forwards to `Current`, plus convenience calls
  (`GetData`, `GetString`, `GetRtf`, `GetImage`, `GetImagePng`, `SetImage`, `SetImagePng`, `GetFiles`,
  `SetFiles`) and the `AddChangedHandler`/`RemoveChangedHandler` pair.
* `Clipboard.AddChangedHandler` follows whichever implementation is installed in `Clipboard.Current`.
  The static subscription attaches to the backing adapter and re-attaches when `Current` changes;
  the process-wide in-memory fallback raises it for local changes too. Handlers receive the
  implementation as their argument, or null from the static `Clipboard` (matching `Theme`).

## Semantics

* `Read` takes one snapshot while holding the platform clipboard once, so formats from the same
  copy stay together. Unavailable platforms or a clipboard another application keeps locked return
  `ClipboardContent.Empty`, never an exception.
* `Write` replaces the entire clipboard atomically (`EmptyClipboard`, `ClearContents`, or one
  `gdk_clipboard_set_content`). Writing empty content clears it, as does `Clear`.
* Legacy `SetText(null|empty)` and `SetHtml(null, null)` clear every format, matching the previous
  behaviour; `SetHtml(text, html)` keeps the HTML flavour only when non-empty.
* Image conversion happens on the platform boundary: callers always see PNG in `image/png`, and
  writing a bitmap charges Skia once to encode it. Invalid or untrusted image bytes decode to null
  rather than throwing.
* File paths in `GetFiles`/`WithFiles` are absolute; `WithFiles` serializes them as `file:` URIs and
  `GetFiles` parses both URI-list and GNOME copied-files headers, ignoring comments and headers.
* Each backend reads and writes on the UI thread. On GTK4 a read pumps the default main context with
  a deadline (2 s) so a stuck selection owner cannot hang the application; the read itself runs as
  two asynchronous GDK/GIO steps (clipboard read, then stream read bytes) rather than blocking on a
  synchronous stream read.

## Change notifications

* **Windows**: `Win32Clipboard.AddChangedHandler` registers `AddClipboardFormatListener` on the
  backend's existing message-only window on the first subscriber and removes it when the last
  leaves; `WM_CLIPBOARDUPDATE` dispatches the handlers from that window's message procedure.
* **macOS**: `AppKitClipboard.AddChangedHandler` compares `NSPasteboard.GeneralPasteboard.ChangeCount`
  on a 250 ms `NSTimer` scheduled on the main run loop, created and invalidated with the subscriber
  count.
* **Linux (GTK4)**: `Gtk4Clipboard.AddChangedHandler` subscribes to `Gdk.Clipboard.OnChanged` on the
  default display's clipboard on the first subscriber and detaches when the last leaves.

`AddChangedHandler` returns a `HandlerToken<Action<object>>` that removes the handler when disposed;
`RemoveChangedHandler` removes it directly. Handlers are called on the UI thread and may report a
change made by this application as well as by another one, which matches the native clipboard
notifications.

## Backend implementation notes

### Win32 (`src/backends/Kolvir.Backend.Win32/Win32Clipboard.cs`)

`OpenClipboard` is retried briefly because the clipboard is singly owned. One open covers a whole
`Read`: standard formats are fetched directly, DIBs are converted to PNG (24/32-bit `BI_RGB` paths
are decoded in place, other layouts go through a synthesized BMP), `CF_HDROP` is parsed into wide or
ANSI paths, and every other registered format (`>= 0xC000`) is copied as raw bytes. `CF_HTML`
offsets are UTF-8 byte offsets, so the parser slices the payload bytes before decoding the fragment.
Custom formats are registered by their canonical name and written as `HGLOBAL` blocks.

### macOS (`src/backends/Kolvir.Backend.AppKit/AppKitClipboard.cs`)

AppKit reads synchronously. Standard text/HTML/RTF types are read through `NSPasteboard`, images
are normalized to PNG with `NSBitmapImageRep`, and `public.file-url` items are read with
`ReadObjectsForClasses` (only file URLs, not web URLs). Writes build `NSPasteboardItem`s so a copy
can carry rich formats on the first item and additional file URLs on following items for a
multi-file copy. Non-standard pasteboard types are preserved as raw bytes; private `com.apple.*` and
`org.nspasteboard.*` metadata types are omitted from automatic custom-format reads.

### GTK4 (`src/backends/Kolvir.Backend.Gtk4/Gtk4Clipboard.cs`)

The GirCore binding only exposes text reads as tasks, so the clipboard layer calls the GDK/GIO
functions directly through a small DllImport resolver (`libgtk-4`, `libgio-2.0`, `libglib-2.0`,
`libgobject-2.0`, with the usual Linux/macOS/Windows file names). Writes build a
`GdkContentProvider` per format and combine them with `gdk_content_provider_new_union`; reads request
each canonical format with its MIME aliases, then enumerate remaining MIME types as custom formats.
`gdk_clipboard_read_async` and `g_input_stream_read_bytes_async` complete through two callbacks
driven by the same main-context pump the application backend's poll timer keeps awake.
