# Image memory management - design note

Status: **implemented (stages 1-4 and the stage 5 residency policy package).** Provider decode-at-size hints (the second half of stage 5) are still open; see "Implementation status" at the end of this note.

This note covers two related memory problems in `Image`:

1. Decoded image pixels stay resident for as long as the `ImageData` object exists, even while
   the control has not been visible for a long time and even when the pixels could be decoded or
   fetched again.
2. A control showing an image at thumbnail size keeps, and samples from, the full-resolution
   bitmap.

What is wanted is a residency model: an image can drop its decoded pixels while keeping enough
information to get them back, and a control can hold a display-resolution copy while the
full-resolution data is still available on demand.

## 1. What holds memory today

- `Image.Source` is an `ImageData?` the control borrows (`src/core/Kolvir/Controls/Image.cs`). The
  control draws it and never disposes it - a deliberate ownership rule, because one picture is often
  shown in several places. `ImageData` is owned by whoever created it.
- `ImageData` (`src/core/Kolvir/Imaging/ImageData.cs`) wraps an `IImageDataSource`. The source owns
  the `SKPicture` frames and keeps them alive until the source is disposed.
- `ImageDataFactory` decodes eagerly and discards the encoded bytes
  (`src/core/Kolvir/Imaging/ImageDataFactory.cs`). For raster images, `RasterPicture.Decode`
  (`src/core/Kolvir/Imaging/RasterPicture.cs`) decodes the whole bitmap and records a picture that
  holds it; the picture keeps the pixels alive once the bitmap wrapper is gone.
- Animated GIF and WebP decode and composite every frame up front
  (`src/features/Kolvir.Feature.AnimatedGif/common/GifFrameSource.cs` and the Webp equivalent).
- `Image.OnPaint` replays the full-resolution picture into the control's destination rectangle with
  `canvas.Scale(...)`. A 64x64 thumbnail therefore samples from - and keeps - a 4000x3000 bitmap.
- Asset loading (`src/features/Kolvir.Feature.AssetLoading/common/ImageSourceLoadingState.cs`)
  owns the loaded `ImageData`. It releases it when the URI changes or the control is disposed, but a
  loaded image is kept indefinitely: leaving the tree only cancels an in-flight load and leaves an
  already-loaded image in place (`OnRemovedFromTree`), and nothing trims an image that scrolls out
  of view.
- Nothing in the pipeline records whether an image can be obtained again. `ImageData` produced from
  a stream or a byte array is effectively one-shot, while a `SourceUri` image is re-fetchable - and
  the two look identical to the control.

## 2. The model: separate the logical image from its pixels

Three things are currently conflated in `ImageData`:

| Thing | Lives today | Needs to outlive pixel data |
| --- | --- | --- |
| **Logical image** - natural size, timeline, loop, playback position | `ImageData` | Yes, always |
| **Materialisation** - decoded frames at some resolution | `IImageDataSource` + pictures | No, reclaimable |
| **Recipe** - how to obtain the image again | does not exist | Yes, when reloadable |

`NaturalSize`, `Duration`, `Loop` and `Position` are cheap metadata and must survive any trim, so
layout and animation accounting never need pixels. Decoded pixels are a *materialisation* that can
be built, shared, pinned, and dropped.

### Residency levels

An `ImageData` is in one of three residency states:

| State | Resident | Can paint | Re-obtainable via |
| --- | --- | --- | --- |
| `Decoded` | decoded full-resolution frames | yes | already here |
| `Encoded` | the original compressed bytes, no decoded frames | no | local decode on a pool thread |
| `Detached` | nothing but metadata and a retriever | no | path read / URI fetch / caller recipe |

A **one-shot** image (no retriever) is never auto-trimmed: it stays `Decoded` until its owner
disposes it. That is the answer to "the image was a one-shot": `CanReload` is false and every trim
request is refused.

Independently of the logical image's residency, a control can hold a **display materialisation** -
decoded frames at the resolution it actually draws at. That is discussed in section 4.

## 3. Core API sketch

### Retrieval

```csharp
namespace Kolvir;

/// <summary>What is resident for an ImageData right now.</summary>
public enum ImageResidency
{
    Decoded,   // decoded full-resolution frames resident
    Encoded,   // original compressed bytes resident; pixels dropped
    Detached,  // nothing resident; recipe only
}

/// <summary>How to obtain an ImageData('s pixels) again.</summary>
public interface IImageDataRetriever
{
    /// <summary>False when this recipe can no longer produce the image.</summary>
    bool CanRetrieve { get; }

    ValueTask<ImageData> RetrieveAsync(ImageRetrievalContext context, CancellationToken cancellationToken);
}

public sealed class ImageRetrievalContext
{
    /// <summary>True while the requesting control is on screen; hints fetch priority.</summary>
    public bool IsVisible { get; init; }

    /// <summary>
    /// The largest pixel size the caller needs, or null for full resolution. A retriever that can
    /// decode at size should decode at size instead of materialising the full image.
    /// </summary>
    public SKSize? DesiredSize { get; init; }

    public ImageRetrievalReason Reason { get; init; }   // Display, FullResolution, Prefetch
}
```

The retriever contract: it must reproduce the same `NaturalSize`, timeline and loop declaration as
the original. A recipe that produces something else (a file replaced on disk with different
dimensions) fails the retrieve rather than smuggling a different image into fixed layout metadata.

### `ImageData`

`Image.Source` stays `ImageData?`, so existing code and the asset-loading feature keep working.
`ImageData` gains the residency and materialisation surface:

```csharp
public sealed class ImageData : IDisposable
{
    // Existing members stay: NaturalSize, Duration, Loop, Position, Play, Pause, Seek,
    // TimeUntilNextFrame, GetCurrentFrame, Changed.

    public ImageResidency Residency { get; }
    public bool CanReload { get; }

    /// <summary>Approximate resident bytes, for budgeting (w * h * 4 * frames).</summary>
    public long DecodedByteSize { get; }

    /// <summary>Approximate resident compressed bytes.</summary>
    public long EncodedByteSize { get; }

    /// <summary>Drops the decoded frames. Refused while a full-resolution lease is held or when
    /// !CanReload. Returns true when pixels were dropped.</summary>
    public bool ReleaseDecodedPixels();

    /// <summary>Drops the retained encoded bytes too (Decoded -> Encoded -> Detached).</summary>
    public bool ReleaseEncodedData();

    /// <summary>Materialises full-resolution frames and pins them while the lease lives.</summary>
    public Task<ImageResolutionLease> AcquireFullResolutionAsync(CancellationToken ct = default);

    /// <summary>
    /// Materialises frames no larger than <paramref name="maximumPixelSize"/> for display. If the
    /// source is already smaller, the full-resolution materialisation is returned. Otherwise a
    /// display proxy is produced - decoding from encoded bytes at the requested size when the
    /// format allows, or downscaling once from the full materialisation.
    /// </summary>
    public Task<ImageResolutionLease> AcquireDisplayAsync(
        SKSize maximumPixelSize, bool isVisible, CancellationToken ct = default);

    /// <summary>Residency or ready state changed (including after a rehydrate).</summary>
    public IDisposable AddResidencyChangedHandler(Action<object> handler);
    public void RemoveResidencyChangedHandler(Action<object> handler);
}
```

A lease is the unit of pinning and of drawing:

```csharp
public sealed class ImageResolutionLease : IDisposable
{
    /// <summary>The resolution these frames were decoded at, in pixels.</summary>
    public SKSize PixelSize { get; }
    public bool IsFullResolution { get; }

    /// <summary>The frame at a logical position, or null when this materialisation is gone.</summary>
    public SKPicture? FrameAt(TimeSpan position, RenderImageFrameArgs args = default);
    public TimeSpan? TimeUntilNextFrame(TimeSpan position);

    /// <summary>Releases this consumer's pin; the materialisation becomes reclaimable.</summary>
    public void Dispose();
}
```

Rules:

- `ImageData` remains the timeline; leases supply frames. Two controls can hold leases on the same
  logical image at different resolutions.
- Concurrent acquires of the same size share one materialisation; it is built once and reference
  counted. `DecodedByteSize` counts a materialisation once, not once per lease.
- A full-resolution lease pins the full-resolution materialisation: `ReleaseDecodedPixels` returns
  false, or waits, while it is held. That is what makes "Copy Image" safe.
- When the last lease on a materialisation is disposed, the pixels become reclaimable immediately;
  the next trim (or budget pressure) drops them.
- Rehydrate is committed on the UI thread. A concurrent acquire is deduplicated; a request that
  goes stale (source replaced, control disposed) is discarded, using the generation/request-token
  pattern `ImageSourceLoadingState` already uses.
- `GetCurrentFrame` keeps its meaning for a resident `Decoded` image; while `Encoded` or `Detached`
  it returns null, the same way it does after disposal. The control paints from its lease, not from
  `GetCurrentFrame`.

### Decoding at size

`ImageRetrievalContext.DesiredSize` flows into `IImageDataFactory`/`IImageFormatProvider` so
providers can decode at size rather than decode full and resample:

- Skia's `SKCodec` supports scaled decode for some formats (JPEG, WebP) and can decode a subset.
- A GIF/WebP frame source can composite directly into the target size.
- A provider that cannot decode at size falls back to decoding full and downscaling once, on a
  pool thread.

This is the difference between a thumbnail momentarily allocating a full-res bitmap and a
thumbnail never allocating one at all.

**Current state:** the display build already passes `DesiredSize` to retrievers and builds its
proxy on a pool thread, so full-resolution pixels are not *retained* for a thumbnail. The built-in
path, retained-bytes and asset-loading retrievers still decode full and then downscale once; the
Skia `SKCodec` scaled decode and GIF/WebP in-place compositing are the remaining stage 5
optimisation.

## 4. Display-size rendering on the `Image` control

### The property

```csharp
public enum ImageRenderResolution
{
    /// <summary>Draw the source at its own resolution. Today's behaviour, and the default.</summary>
    Full,

    /// <summary>
    /// Keep a display materialisation sized to the space the control draws into, and draw that.
    /// The source's full-resolution pixels may be released while the proxy is held.
    /// </summary>
    DisplaySize,
}

public class Image : Control
{
    public ImageRenderResolution RenderResolution { get; set; } = ImageRenderResolution.Full;

    /// <summary>
    /// Optional cap for DisplaySize, in device-independent pixels - for an image that is drawn in a
    /// large scrolling surface but only ever needs to be this sharp (a marker on a map, a backdrop
    /// behind another control). Null means track the control's own destination size.
    /// </summary>
    public SKSize? MaximumRenderSize { get; set; }

    /// <summary>How long the control may stay not displayed before it releases reloadable
    /// pixels. Infinite disables. Default on; only applies to CanReload sources.</summary>
    public TimeSpan IdleReleaseTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Convenience for the context-menu case: full-resolution materialisation, pinned
    /// for as long as the caller holds the lease.</summary>
    public Task<ImageResolutionLease> AcquireFullResolutionAsync(CancellationToken ct = default);
}
```

Why a property on the control: only the application knows whether the control may be resized
later, whether pixel-exact rendering matters, and whether a brief re-materialisation on resize is
acceptable. Defaulting to `Full` keeps every existing application byte-for-byte identical in
behaviour and memory.

### What the control does in `DisplaySize`

1. On paint/layout it computes the destination rectangle it would draw into (DIPs), multiplies by
   `EffectiveScaleMultiplier` (now including any zoom panels) and the host's `Window.ScaleFactor`
   (DPI), giving a desired pixel size.
2. The desired size is quantised upward into buckets (for example, powers of two or 25% steps) and
   clamped to `NaturalSize` and `MaximumRenderSize`. The proxy is rebuilt only when the desired size
   is materially larger than the current proxy (for example, more than 2x) or the current proxy is
   more than 2x larger than needed. A drag-resize does not rebuild on every pixel, and a proxy that
   is too small for a newly enlarged control is replaced instead of being left blurry.
3. It acquires a display lease: `Source.AcquireDisplayAsync(desiredSize, isVisible)`. If the source
   is larger than the requested size and reloadable, the acquisition may itself rehydrate from
   encoded bytes or a retriever at the requested size - so the full-resolution pixels need never be
   materialised at all.
4. The returned lease's frames are cached in the control and drawn instead of `Source.GetCurrentFrame`.
   The control owns the lease and disposes it when `Source` changes, when the size tier changes, or
   when the control is disposed. The proxy is a derived view and is never exposed as `Source`.
5. While the proxy lease is held and the source is `CanReload`, `ReleaseDecodedPixels()` is asked
   of the source, so full-resolution pixels are not retained alongside it.

The old proxy stays on screen while a new one is built off the UI thread, so resizing does not
flash a placeholder. When the control is showing the full image with `Full`, the lease is simply
the full materialisation and painting is unchanged.

### Reaching full resolution

`Image.Source`, `Source.GetCurrentFrame` and the new leases mean the full-size image is never
"unreachable". A right-click "Copy Image" handler does:

```csharp
using var lease = await image.AcquireFullResolutionAsync();   // rehydrates if needed
var frame = lease.FrameAt(image.Source!.Position);            // full-resolution frame
// draw/copy frame, then the lease is disposed at the end of the block
```

While the lease is alive, the full-resolution pixels are pinned and trimming cannot drop them.
Disposing the lease drops the pin; if the control is still showing a small proxy, the next trim may
release the full pixels again immediately. A one-shot source that is already decoded simply hands
out a lease over its existing pixels - no copy.

For an animation, a display proxy holds all frames at the smaller size; the frames and their timing
are unaffected, and `Position`, `Play`, `Pause`, `Seek`, `Loop` still live on the logical
`ImageData`.

## 5. Releasing pixels when not visible

### Per-control idle release (core)

`Image` already knows `IsDisplayed` and already owns a timer discipline (the frame timer, armed only
while displayed and while an `Application` exists). The same rules apply here:

- When `IsDisplayed` becomes false, and the current source is `CanReload`, start a one-shot timer
  for `IdleReleaseTimeout`.
- On expiry, if still not displayed, call `ReleaseDecodedPixels()`. With a `DisplaySize` control the
  small proxy may remain (it is tiny, and it means scrolling back costs nothing until the proxy
  itself is reclaimed). Without a proxy, the image is now `Encoded` or `Detached`.
- When `IsDisplayed` becomes true again, cancel the timer and re-acquire the lease (display or
  full). If the source dropped to `Encoded` or `Detached`, the acquire rehydrates: decode or fetch
  happens off the UI thread, and the control repaints when the lease is ready. Until then it paints
  its placeholder colour (or the previous proxy, if one was kept).
- A source that is not `CanReload` is never touched. This preserves the ownership rule: the control
  still does not dispose or mutate application-owned data; it only *asks* a source that explicitly
  advertised it is safe to release to release. A one-shot is the default, so nothing changes until
  an application (or the asset loader) creates reloadable data.

Two-level policy: `Image` can be given a two-stage setting (or the feature below does it): first
release decoded pixels (`Decoded -> Encoded` if encoded bytes are retained, otherwise `Detached`),
and only later release encoded bytes under memory pressure. `ReleaseDecodedPixels()` is safe to
call even when already at `Encoded`.

### `Kolvir.Feature.ImageResidency` (optional policy package)

`IsDisplayed` knows about hidden controls and windows, but not about scrolling, clipping or
occlusion. That is `Kolvir.Feature.EffectiveInView`'s job, and asset loading already uses it for
load priority.

Rather than making core `Image` depend on the InView feature, a small optional feature package -
in the same rung-3 shape as EffectiveInView and AssetLoading - layers the richer policy on top of
the core API:

- Subscribes every `Image` control to `EffectiveInView`; an image that scrolls out of a scrolling
  panel or is covered by an opaque control is treated as invisible even though `IsDisplayed` is
  true. Idle timers run from that answer.
- Enforces process-wide budgets (`MaxDecodedBytes`, `MaxEncodedBytes`) across all residency-managed
  images: when over budget, release `Decoded` pixels of the least-recently-visible images first,
  then `Encoded` data of the least-recently-used. This is an LRU policy over *materialisations*,
  with per-image accounting from `DecodedByteSize`/`EncodedByteSize`.
- Rehydration priority follows visibility: `Visible` on screen, `Background` otherwise - the same
  values asset loading uses, so a re-fetch caused by scrolling back does not queue behind a
  background prefetch.
- Optionally subscribes to platform memory-pressure notifications in the host/native layer.

An application that does not reference the package keeps the core per-control timer and can still
drive the API by hand. An application that does gets the effective-in-view answer and budgets
without writing code.

## 6. Where re-obtainability comes from

The crucial cooperation with the asset loader is that *only the code that knows where an image came
from* can say whether it can be fetched again. The factories and the control cannot know; the load
site can.

| Producer | Default | Reloadable form |
| --- | --- | --- |
| `ImageDataFactory.LoadFromPath` | decoded, not retained | A path retriever by default: re-read + re-decode on demand; the recipe is just the path. Re-retrieve fails if the file is missing or its natural size/timeline changed. |
| `ImageDataFactory.LoadFromBytes` / `LoadFromStream` | one-shot, today's contract | Opt-in `RetainEncodedData` (copies the encoded bytes into the `Encoded` level) or a caller-supplied `IImageDataRetriever`. Streams are not held open. |
| `ImageData.FromPicture` | one-shot; caller owns the picture | Overload taking a retriever; caller-supplied retriever decides. |
| SVG (`Kolvir.Feature.Svg`) | one-shot recording | With retained SVG bytes, re-parse/re-record. Note `SvgCache` shares recordings between loads: releasing must drop this load's reference/lease, never dispose a shared cached recording underneath another consumer. |
| Animated GIF / WebP | all frames decoded up front, one-shot | Timeline metadata (starts, duration, loop, natural size) is captured cheaply; with retained encoded bytes, re-decode all frames on rehydrate. |
| Asset loading (`SourceUri`) | owned by `ImageSourceLoadingState`, currently not trim-able | **Attach a URI retriever when the load settles.** The state already has the URI, the `IAssetLoaderProvider` and the `IAssetLoadManager`, so re-retrieval is a fresh submission through the same path - `Visible` while on screen, `Background` otherwise. With the HTTP disk cache (`ASSET-CACHE-PLAN.md`) this is usually a disk read and a decode, not a network request. |
| Custom loader / decoder | one-shot | The loader can attach a retriever to the `ImageData` it produces, or pass it through the load options. No `IAssetDecoder` signature change is needed to start; a later revision can add "this content is re-fetchable at URI X" to the seam so decoders that stream (audio-like) can advertise it. |

Asset-loading specifics:

- `SourceLoadState` stays `Loaded` while pixels are trimmed: the control is still following the
  URI and still has the logical image. Residency is read separately (`image.Source?.Residency`),
  which keeps the existing state machine's meaning intact and avoids a new state for every degree
  of memory residency.
- A failed rehydrate surfaces through the existing failure path: `SourceLoadState` becomes
  `Failed`, `SourceLoadError` holds the exception, the placeholder goes back on screen, and retrying
  is the existing act of reassigning `SourceUri` (null then the URI). A success restores
  `Loaded`.
- If the control has a `DisplaySize` proxy it may keep showing that while rehydrating; only an
  image with no proxy shows a placeholder during the rehydrate.

## 7. Threading, ownership and lifecycle

- **UI thread owns residency state.** Leases, trimming, `Source` assignment and handlers are UI
  thread work, exactly like the control tree and `ImageSourceLoadingState`. Decode, resample and
  fetch run on pool threads; only the finished immutable `SKImage`/`SKPicture` is handed back to
  the UI thread to commit.
- **No trimming inside paint.** `OnPaint` reads its live lease; trim runs between frames, and a
  held full-resolution lease makes `ReleaseDecodedPixels` refuse. The paint path never waits on a
  fetch or a decode.
- **Stale results are dropped.** Each acquire carries a request identity and the source's
  generation; a completion whose control moved on, or whose source changed, is discarded without
  touching state (the pattern already in `ImageSourceLoadingState.CompleteAsync`/`Load`).
- **Disposal order.** `Image.Dispose` disposes its leases and proxy and stops its timers; it still
  never disposes `Source`. `ImageData.Dispose` disposes the source and retriever and invalidates
  outstanding leases (their `FrameAt` returns null, matching today's `GetCurrentFrame` after
  disposal). A lease disposed after its image is a no-op.
- **Handler pairs, tokens, re-entrancy.** Residency notifications follow the library's
  `Add*Handler`/`Remove*Handler` pair convention with `Action<object>` handlers. A handler may
  acquire, release, or replace `Source`; the operations check their generation after each
  callback.
- **Account once.** `DecodedByteSize` counts a materialisation once regardless of how many leases
  share it; proxy and full materialisations of the same image are separate materialisations if both
  are resident (which the control avoids in `DisplaySize` once the proxy exists).
- **The retriever is the only authority on re-obtainability.** If a retriever throws or
  `CanRetrieve` is false, the image is reported as not reloadable at that moment and is not
  trimmed further.

## 8. What WiroGen gets

For the test application, the two requirements map directly:

- Thumbnail grid tiles set `RenderResolution = DisplaySize` (optionally `MaximumRenderSize`); every
  tile decodes at thumbnail size directly from the encoded bytes and never holds the full bitmap.
  Setting the property is all the app has to do.
- Off-screen tiles (whether hidden, scrolled away, or in a long-lived control list) release their
  decoded pixels after `IdleReleaseTimeout` through the EffectiveInView feature; the encoded bytes
  live in the HTTP disk cache, so scrolling back is a local decode rather than a re-download.
- A right-click "Copy Image" or a full-size viewer calls `AcquireFullResolutionAsync`, which
  rehydrates full resolution just for the operation and releases it afterwards.
- One-shot images created from a stream or a picture look no different to the control and are never
  auto-trimmed, because they report `CanReload == false`.

## 9. Rejected alternatives

| Alternative | Why not |
| --- | --- |
| A decoded-image cache in `ImageDataFactory` | Eviction cannot free memory the application still holds a reference to; the control and its source are where the lifetime is known. |
| Let `Image` dispose `Source` when hidden | Breaks the documented ownership contract and shared images between controls; the control cannot tell an app-owned one-shot from a reloadable one. |
| Re-encode a downscaled bitmap as the "compressed level" | Encoding cost, quality loss and still not the original; the original encoded bytes (or a disk/HTTP cache) are the better compressed representation. |
| Decode frames lazily during paint | Paint must be synchronous; a synchronous network fetch or decode on the UI thread is the stall this design avoids. Leases and prefetch on the acquire path are the synchronous alternative. |
| Make the control own a new "image source" type and deprecate `ImageData` | Larger breaking change for no gain; `ImageData` already is the timeline and ownership object, and it can carry residency without changing `Image.Source`'s type. |
| Global static memory pool configured once | Needs a per-image recipe to recover, which only the image knows; budgets belong to an opt-in policy package. |
| Solve it only in the WiroGen application | Every application repeats it, and the two facts needed - rendered size (control) and retrievability (load site) - already exist in Kolvir. |

## 10. Stages

| # | Stage | What proves it |
| --- | --- | --- |
| 1 | **Logical/materialisation split, retriever, path/bytes retention, full-resolution lease.** | A `Detached`/`Encoded` image re-acquires to the same pixels; a one-shot refuses trim; a full lease blocks trim; path retriever re-reads; retained bytes survive stream disposal. |
| 2 | **`Image.RenderResolution = DisplaySize` proxy with hysteresis and decoding at size.** | A 64x64 control over a large image never has full-resolution pixels resident; resizing rebuilds the proxy only past the threshold; full lease still returns full resolution; `Full` mode is unchanged. |
| 3 | **Idle release in `Image` (`IsDisplayed`, test clock) and rehydrate on redisplay.** | Hidden image drops pixels after the timeout; showing it re-acquires and repaints; animations resume at the clock's position; one-shots stay resident. |
| 4 | **URI retriever in asset loading and rehydrate state handling.** | A loaded `SourceUri` image drops pixels when off screen and re-fetches through the manager on return; a failed rehydrate sets `Failed` and `SourceLoadError`; HTTP cache hits make the re-fetch local. |
| 5a | **`Kolvir.Feature.ImageResidency` (EffectiveInView, budgets, LRU).** Implemented. | Scrolled-out/occluded controls trim; budget forces LRU trim in stage order. |
| 5b | **Provider decode-at-size hints (Skia scaled decode, GIF/WebP compositing at size).** Open. | JPEG/GIF decode directly at proxy size; GIF frames composite at size. |

Each stage leaves the library behaving as today for applications that do not opt in.

## 11. Risks and open questions

1. **Animated images at display size.** A proxy holds every frame at the small size, so its memory
   is frames x proxy; budgets must count frames, not just one bitmap. Lazy per-frame decode remains
   a later optimisation behind the same lease.
2. **Proxy churn during live resize.** Needs the bucket/hysteresis above and keeping the previous
   proxy until the new one is ready; otherwise dragging a window edge re-decodes continuously.
3. **Sampling quality.** The proxy must use the same sampling family as the provider (raster linear,
   GIF nearest), and decode-at-size must not change appearance compared with draw-time scaling.
   Pixel-exact consumers can stay on `Full`.
4. **Failure while nothing is on screen.** If rehydration fails and no proxy exists, the control
   shows its placeholder (asset loading: `Failed` + `SourceLoadError`). Whether a previously
   displayed proxy should linger until a retry succeeds is an open UX choice.
5. **Retained encoded bytes can themselves be large.** They are opt-in, accounted separately, and
   are the second to be dropped under pressure; a path/URI recipe costs nothing in memory.
6. **Path retriever staleness.** A replaced or deleted file is a failed retrieve, not a silent new
   image; the recipe compares natural size and timeline before committing.
7. **SVG shared recordings.** `SvgCache` shares parsed recordings; residency must be reference
   counted at the recording, or SVG release must drop only this load's own recording. Do not
   dispose a shared cached picture under another consumer.
8. **When is `Image` allowed to trim?** Recommended default: `IdleReleaseTimeout` on for
   `CanReload` sources, so an image populated by `SourceUri` or a reloadable load benefits without
   any extra property; an application that wants manual control sets `TimeSpan.Infinite` or keeps
   its data one-shot. This is the one place where an existing control begins to do something to a
   source it does not own, and it is safe because the source advertises `CanReload`; worth a
   deliberate sign-off before implementation.
9. **Thread-affinity of Skia objects.** `SKImage` and `SKPicture` are immutable and safe to draw on
   the UI thread after building on a pool thread, but every commit to `ImageData`/the control must
   still happen on the UI thread; no Skia surface or canvas is shared between threads.

## 12. Implementation status

Stages 1-4 and stage 5a are implemented:

- **Core (`src/core/Kolvir/Imaging`, `Controls/Image.cs`):**
  - `ImageResidency` (`Decoded`/`Encoded`/`Detached`), `IImageDataRetriever`,
    `ImageRetrievalContext`/`ImageRetrievalReason`, `ImageLoadOptions`, `IImageDataSourceMemory`;
    GIF/WebP frame sources report `DecodedByteSize`.
  - `ImageData.Residency`, `CanReload`, `DecodedByteSize`, `EncodedByteSize`,
    `AttachRetriever`, `ReleaseDecodedPixels`, `ReleaseEncodedData`,
    `AcquireFullResolutionAsync` (with a `bool isVisible` priority overload),
    `AcquireDisplayAsync`, and residency-change handlers. Logical metadata (`NaturalSize`,
    `Duration`, `SourceLoops`) is cached so it survives trimming.
  - `PathImageDataRetriever` is attached by default for path loads; `RetainEncodedData` keeps
    compressed bytes with an `EncodedBytesImageDataRetriever`. The factory exposes
    `ImageLoadOptions` overloads.
  - `Image.RenderResolution` (`Full`/`DisplaySize`), `MaximumRenderSize` (1.25x headroom, rebuild
    when shrinking below the drawn size or growing past 2x), `IdleReleaseTimeout` (default 30 s,
    `Timeout.InfiniteTimeSpan` disables), shared animation/idle timer, `ReleaseResidency()`, and
    placeholder painting while no frame is resident.
  - Display proxies (`ProxyImageDataSource`) are built on a pool thread, preserve cull-rect
    coordinates/timing, and are reference counted through `ImageResolutionLease`; leases pin
    either the full source or the shared display materialisation.
- **Asset loading (`src/features/Kolvir.Feature.AssetLoading`):** `ImageSourceLoadingState`
  attaches `ImageUriRetriever` and handles failed rehydration (`Failed` + `SourceLoadError` +
  placeholder), while ignoring cancelled or stale retrievals.
- **Policy package (`src/features/Kolvir.Feature.ImageResidency`):**
  `services.AddImageResidency(options)` registers `ImageResidencyManager`, which discovers `Image`
  controls on layout completion, tracks `EffectiveInView`, arms per-control idle timers, trims
  off-screen controls, and enforces `MaxDecodedBytes` (default 128 MiB) and `MaxEncodedBytes`
  (default 64 MiB) in order: off-screen first, least-recently-visible first, decoded before encoded.

**Still open:** stage 5b, provider decode-at-size hints. Display copies are currently produced by
decoding at full size once and downscaling into the proxy; the full-resolution allocation is
transient and never becomes resident, but it is still a peak-memory cost for very large
thumbnails. `SKCodec` scaled decode and GIF/WebP compositing directly at target size remain to be
added. Also open from the risks list: SvgCache reference-counted release, and the UX choice for a
proxy that lingers after a failed rehydrate.
