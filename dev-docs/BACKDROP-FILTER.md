# Backdrop filter - design note

Status: **nothing here is built.** This note was written after the spike that measured the behaviour it
rests on, and it records decisions taken from those measurements. The measurements, their method and
their error bars are in `dev-docs/BACKDROP-FILTER-SPIKE.md` on `spike-backdrop-filter-edges`, which is the
source for every number used here; nothing is restated from it except the numbers an implementation has
to meet.

File and line references describe `src/core/Kolvir` at `2879e5e`. Where a section is an argument rather
than a decision it says so. Section 6 is what is deferred and why; section 7 is what is genuinely open.

The whole design is one `SaveLayer` and two invalidation rules:

| | decision |
|---|---|
| construction | `SaveLayer(Backdrop = filter)`, created inside the control's existing clip |
| padding | none - no capture, no readback, no picture, no shader |
| outward margin | 0. The frost never paints outside the control's bounds |
| inward reach | `ceil(3 sigma)` |
| local invalidation | a frosted control repaints its whole client rect, mirroring `HasMargin` |
| global invalidation | damage intersecting `bounds (+) ceil(3 sigma)` repaints `damage union bounds`, iterated to a fixed point |
| cost | ~0.8 ms per 400x300 card per frame, flat in sigma, raster |

## 1. What this is, and what it is not

A backdrop filter blurs what is **behind** a control, clipped to the control's own bounds. The control's
own content - its text, its children, its border - is painted afterwards, over the frost, and is not
blurred.

That makes it a different thing from `ControlFilter`. `ControlFilter` filters the **subtree**: it puts
the control and everything inside it into a layer and hands that layer's rendering to an image filter, so
`Filter = ControlFilter.Blur(4)` blurs the control's own content, children included. A backdrop filter
never looks at the subtree at all. Both can be set on one control at once; section 3 says what the layer
order is and why it is forced.

It is also not `Win32MenuWindow.BlurBackdrop`
(`src/backends/Kolvir.Backend.Win32/Win32MenuWindow.cs:738`), which captures the window, blurs the capture
and draws it back. That is a window-level effect done outside the control tree; it cannot be scoped to a
control and it pays a full-surface snapshot. Nothing in this note needs it.

"Clean" means one specific and checkable thing: **max per-pixel channel error <= 2/255 against a correct
blur of whatever is behind the card, including the outermost row and column.** The reference is built
independently - the same scene on a surface padded far enough that no convolution support reaches a
boundary, then compared at identical coordinates. Both plausible backdrops are covered: a pattern that
continues under and past the card, and a backdrop that ends exactly at the card's edge. Both are 0.

The second case is the limit of the claim and worth stating plainly: the correct blur of a hard backdrop
edge is itself a soft transition, so "clean" means "the card shows exactly what a correct blur of what is
behind it would show", not "the card shows a constant colour".

## 2. API

`Control.BackdropFilter`, of type `ControlFilter?`, next to `Control.Filter` (`Core/Control.cs:2111`). It
reuses `ControlFilter` rather than introducing a second description language, because a backdrop filter is
the same object in a different place: `Blur`, `Tint`, `DropShadow`, `FromColorFilter`, `Custom`, `Then`
and `Merge` all produce an `SKImageFilter`, and an `SKImageFilter` is exactly what
`SKCanvasSaveLayerRec.Backdrop` takes. The spike measured composed filters as byte-identical to a plain
one, so frosted glass is `Blur(8).Then(Tint(...))` and needs nothing new. No new filter types.

Ownership matches `Filter`: the control does not own the filter, and disposing one while it is assigned
leaves a control that cannot paint.

What does not transfer is the meaning of the margin.

`ControlFilter.Margin` is documented as how far the filter's **output** reaches past the pixel it is given
- outward, away from the control. It exists to answer "must this control repaint whole", and for a blur
it is `ceil(3 sigma)`.

A backdrop filter needs the mirror image: how far **outside** the control damage can reach **inward** and
change the control's pixels. For a blur it is the same number, because a kernel that spreads output
outward by r also pulls input inward by r. For `Tint` it is 0, also the same. It is nevertheless a
different concept, with a different consumer and a different failure mode: `Margin` is read by
`Control.Invalidate` to decide how much to repaint, `Reach` is read by `UiHost` to decide whether to
repaint this control *at all*; a `Margin` that is too small leaves a seam, a `Reach` that is too small
leaves a stale frame that never corrects itself.

**Decision: a separate property, `ControlFilter.Reach`,** initialised from the same value as `Margin` for
every filter that ships today, with the inverted direction stated in both doc comments. Reusing `Margin`
would put one field on both sides of one inequality in two files, and the next reader would invert it -
which produces a stale frame, the one failure in this design that nothing else detects. A separate
property costs one `float` and one `=>`, and makes each call site's sentence true.

Equality for today's filters is a property of those filters, not of the abstraction. A one-sided filter -
an offset shadow, a motion blur - pulls input in on one side only, and `Reach` is then the larger side,
which is the correct conservative answer: over-wide costs one unnecessary repaint, too narrow is wrong.
`Custom(imageFilter, margin)` is unchanged; a non-finite margin means the reach is unbounded (4.4).

## 3. Render seam

There is one seam. `Control.Render(SKCanvas)` (`Core/Control.cs:2888`) already clips to the control's
client rect (`:2917`), then builds the shared layer for `Opacity` and `Filter` (`:2924`), then paints
background, selection, content, children and border, then restores. The frost layer goes **between the
clip and the shared layer**:

```csharp
        // A backdrop filter samples the surface this control is drawn onto, so it goes on before
        // anything the control paints. It is confined by the clip above, not by Bounds: Bounds is
        // an allocation hint and setting it alone blurs the whole canvas.
        var frost = _backdropFilter?.ImageFilter;

        if (frost is not null)
        {
            canvas.SaveLayer(new SKCanvasSaveLayerRec { Bounds = local, Backdrop = frost });
        }

        // ...the existing layer, background, selection, content, children, border...

        if (frost is not null)
        {
            canvas.Restore();
        }
```

About a dozen lines including the comment. Note the two things the spike settled: `Bounds` is only an
allocation hint, and the filter's *input* is the whole device while its *output* is confined by the clip
- `clip = card` renders byte-identically to `clip = whole surface`. So the existing clip above it is the
entire scoping, and it is already correct.

**Why the frost layer is outside the shared layer and is not merged into it.** The backdrop filter samples
the surface the control is being painted onto, and that surface is the real device only if nothing has put
a layer above the frost. `Opacity` and `Filter` need a layer *around the subtree*, so the order is forced:
frost outermost, subtree layer inside it. The two cannot share a layer at all, which is why the `layer`
paint at `:2924` is left exactly as it is and the frost gets its own.

### 3.1 The frost cannot be inside any other layer - the backdrop root

If a frosted control is painted inside an ancestor's layer - any ancestor with `Opacity < 1` or a non-null
`Filter`, since both create the same layer at `:2934` - it renders **as if it had no backdrop filter at
all**: max error 82/255, which is precisely the profile of a plain translucent card. Inside a layer, "the
surface" is the ancestor's offscreen, and the ancestor's offscreen contains the subtree rather than the
backdrop, so the card samples nothing and paints what is under it in the layer, which is nothing.

This is not a Skia bug and not something to work around. CSS has the same rule and states it explicitly
under the name **backdrop root**: an element with `opacity < 1`, a filter, a mask or a transform creates
a backdrop root, and a `backdrop-filter` inside it filters that root rather than the page. We differ only
in that where CSS renders the ancestor's root as everything painted into it, we render it as empty - which
is strictly worse, and is why this has to be loud.

**Proposed: a check that throws in `DEBUG`.** At the frost layer in `Render`, in debug builds only, walk
`Parent` upward looking for `OpacityAlpha(opacity) < 255` or a non-null `Filter`, and on a hit throw
`InvalidOperationException` naming the frosted control and the ancestor responsible. Every other failure
in this design is a band or a seam that a test can catch; this one is a card that merely looks unfrosted,
which reads as a style choice rather than a bug. The walk is depth-bounded, runs only for controls that
have a frost, and is debug-only. It cannot be a validation in the `Opacity` or `Filter` setter, because
those are set before the frosted child exists or is reparented in; only the paint pass sees the whole
chain at once. In release builds it paints what it can and says nothing - a library that throws mid-frame
is worse than one that looks unfrosted.

## 4. Invalidation

A frosted control's pixels are a **function of the device**, not a cache of its own state. Two
consequences, and both of them break an assumption the repaint code is built on:

- Damage under the control changes its pixels out to a reach of `ceil(3 sigma)` **inward**, and a partial
  repaint cannot express that, because the blur inside the repainted area samples pixels just outside it
  that still hold the old backdrop. Sampling needs more room than painting.
- Damage **outside** the control, within that reach, changes its pixels as well, even though nothing in
  the control's state changed and no damage region contains any part of the control.

The spike measures both: painting only the damage, which is what `UiHost` does today, leaves 33/255 at
sigma 7 - a seam around the damage outline *inside* the card plus a ring beyond it - and damage entirely
outside the card 6 px away leaves 9/255 with nothing invalidating the card at all. Repainting the whole
card is 0 in both cases.

One mechanism explains the ring, the chained cases and the local rule: **a frosted control's own output
is inside its bounds, and its sampling footprint is its bounds expanded by the reach, so a frosted control
samples its own previous frame - and any neighbouring frosted control's previous frame - wherever they
overlap or adjoin.**

### 4.1 Local: a frosted control cannot be repainted in pieces

`Control.Invalidate(SKRegion, bool)` (`Core/Control.cs:3050`) already has the clause for this, for an
unrelated but identical reason, at `:3072`:

```csharp
        if (_filter is { HasMargin: true })
        {
            area.Op(ToRectI(ClientRect), SKRegionOperation.Replace);
            invalidateChildren = true;
        }
```

**A frosted control needs the same clause.** `HasMargin` says "my layer cannot be built from a partial
paint"; a backdrop filter says the same thing for a different reason, and the remedy is identical - paint
the whole card. So: if `_backdropFilter` is non-null (and `Reach > 0`), replace the area with
`ClientRect` and set `invalidateChildren = true`.

This covers damage that arrives at the control itself - its own content and its own children. It does not
cover damage elsewhere in the window, and cannot: `Control.Invalidate` clips the area to `ClientRect` and
hands it to `Parent.ChildInvalidate` (`:3102`-`:3111`), so an area that does not touch this control never
passes through this control. That half is 4.2.

### 4.2 Global: the rule, and its closure

In `UiHost`, at frame start. `Control.Invalidate` cannot do this and no other control can see it, so the
rule lives in `PaintCore`, immediately after `FlushArrangements()` and the theme-font layout block and
before `_dirty` becomes `area` (`UiHost.cs:891`-`:905`). Frame start rather than invalidation time, for
two reasons: layout may have moved the controls since the last frame, and the dirty region is complete
there and may still be growing anywhere else. The pass being amended - what `_dirty` holds and what it
costs - is `dev-docs/PARTIAL-DAMAGE-AND-FILL-COST.md`.

The rule, as one condition, over every visible control `B` with a non-null `BackdropFilter` and reach `R`:

```
if D intersects (B (+) R)  then  D := D union B
```

with `R = ceil(3 * sigma)` and `D` the dirty region. Then close it: a repainted frosted control is damage
for every other frosted control within `2R`, in either z-order, so the test runs again over the grown
region until a full pass adds nothing.

Measured, sigma 7: `D` alone leaves 26 in A and 0 in B; `D union A` leaves 26 in A **as well as** in B,
because A's filter samples B's last-frame output inside A's reach; `D union A union B` is 0. With three
chained 200x180 cards 10 px apart, `D union A union B` still leaves 3 in C and only
`D union A union B union C` is 0. So one extra pass is not enough in general.

The loop is a **monotone closure over a finite set of controls**: each pass either adds at least one
whole control's bounds to the region or changes nothing, so it terminates in at most `|C|` passes and
cannot oscillate. In practice it settles in one pass for any two frosted controls more than `2R` apart,
because only controls within reach of one another can chain at all.

The three candidate rules, and why only one of them is exact:

| repaint region | max error (sigma 7) | verdict |
|---|---|---|
| `D` (today) | 33 | seam inside the card and a ring beyond it |
| `D (+) R` | 23 | interior perfect, outer edge wrong - pixels there sample stale card content |
| `D (+) 2R` | 26 | strictly worse: paints a wrong band one reach further out |
| `D union B` | **0** | exact |
| whole surface | 0 | exact but unnecessary; the stale pixels are confined to the card |

### 4.3 The trigger radius is deliberately wider than the visible reach

Measured reach - the distance beyond which outside damage stops changing the card's pixels in 8-bit output
- is 9/16/41 px at sigma 4/7/16, and `ceil(3 sigma)` is 12/21/48, wider by 3, 5 and 7 px. The trigger uses
`ceil(3 sigma)`.

The discriminating measurement is a block 30 px from the card: its effect on the card is 0 at sigma 7
(reach 21) and 1/255 at sigma 16 (reach 48). The same 30 px is outside one reach and inside the other, so
the trigger has to scale with the filter and cannot be a constant.

Why not exactly the visible reach: 41 px is where the tail stops rounding up to a visible 1/255, not where
the dependence stops. Below that the card still depends on the backdrop, by less than half a code value,
and anything that changes the card's tint, the output precision, or how the filter is composed can lift it
back above one. The 7 px of margin is free - the test is one intersection - and it is the direction that
fails safe: too wide costs one unnecessary repaint, too narrow is a stale frame.

### 4.4 Unbounded reach

`ControlFilter.Custom(filter, float.PositiveInfinity)` means the trigger always fires: any damage
anywhere repaints the card. Measured at a gap of 300 px, repainting `D union B` is still exactly 0 - it is
what a correct frame needs, because a control's whole bounds is always a superset of the pixels that
changed. So an unbounded reach is **expensive, not wrong**, and it does not require `_dirtyAll`: the rest
of the surface is untouched.

The only hazard is arithmetic. `SKRectI.Inflate(float.PositiveInfinity)` overflows to garbage, so a
non-finite reach must short-circuit to "always true" before any rect is inflated rather than being fed to
`Inflate`.

### 4.5 Practical notes

- **Gate the walk.** Keep a counter of visible controls with a backdrop filter, maintained where
  `BackdropFilter` and `Visible` are set, and skip the whole pass when it is zero. The no-filter case then
  costs an integer compare per frame, which matters because `PaintCore` is the hottest path there is.
- **Cache the collected list.** Walk the tree once and keep the list (it changes rarely), invalidating the
  cache on structural change - add, remove, show, hide - rather than walking a large tree every frame. The
  cache also has to be invalidated when a control's bounds change, or the stored surface rects go stale.
- **Collect from all three render roots.** `_menuBar`, `_root` and every overlay (`UiHost.cs:965`-`:968`)
  all paint into the same surface, so a frosted control in any of them is affected by damage anywhere and
  can affect any other. A pass that only walks `_root` is wrong.
- **Bounds must be in surface space.** `Control.Bounds` is in the parent's client-rect coordinates, so the
  surface rect is a fold up the chain. `Control.TranslateToParent(SKRegion)` (`:3139`) already does the
  region form; the rule wants a rect form of the same fold.
- **Over-damage inside a clipping ancestor is safe.** The rule can add a frosted control's bounds that a
  scrolling parent has clipped away; `ClipToPaintArea` clips it back out, and `Panel` already narrows the
  area on the way up, so nothing extra is painted and nothing extra is lost.
- **`Opaque` needs no change.** `Control.Opaque` (`:2126`) already reports a filtered control as not opaque
  because a filter can leave a pixel translucent, and it is an observation about *coverage* - whether
  anything behind the control can show through. A backdrop filter changes what the control paints, not
  whether it covers, so a frosted control with an opaque fill is still opaque and the parent may still skip
  the background under it.

## 5. Cost

Raster only - `SKSurface` on `Rgba8888/Premul`, Win32 natives, no GPU backend. One 400x300 card on a
1920x1080 surface, median of 40 frames:

| sigma | no filter | `SaveLayer(Backdrop)` | capture-and-blur |
|---|---|---|---|
| 4 | 0.52 ms | 1.26 ms | 3.53 ms |
| 8 | 0.52 ms | 1.34 ms | 3.78 ms |
| 16 | 0.51 ms | 1.41 ms | 3.91 ms |
| 64 | 0.51 ms | 1.98 ms | 8.07 ms |

- **Marginal cost is ~0.8 ms per 400x300 card and it is flat in sigma** up to 16, because Skia's blur is a
  three-pass box approximation with a per-pixel constant. A large, soft blur is nearly free; only the
  region it covers grows. At sigma 64 the cost rises because the filter's input region is 2.7x the area at
  sigma 16.
- **Marginal cost is nearly flat in surface size** (0.79 ms at 1280x720, 0.80 ms at 1920x1080, 1.12 ms at
  3840x2160 at sigma 8), so it is the card's size that matters, not the window's.
- **Allocation**, geometric from the construction and not measured at the Skia level: the `saveLayer`'s
  clip area is 468 KiB; the blur's intermediate is the filter region, 548/621/781 KiB at sigma 4/8/16.
  Capture-and-blur would add an 8.3 MiB full-surface snapshot copy on top.
- **The damage rule in the common case** - a static frosted card with a 60x60 block animating under it:
  full repaint 11.3 ms, `damage union card` 2.49 ms, damage only 0.67 ms. The rule repaints 6.4% of the
  surface for 0.21% damage, so it keeps a 4.5x saving over a full frame; the extra 6.2% is exactly what
  correctness costs.

## 6. Deferred, with reasons

- **Every GPU backend.** All of the above is raster. Whether a Vulkan/D3D12/GL/Metal backdrop filter can
  read back the target it is drawing into, whether that forces a flush or a tile resolve, and whether the
  "input is the whole device" behaviour survives is unmeasured. If it does not hold, the construction
  needs the capture form, which is pixel-identical on raster at 4-5x the cost - and the damage rule is
  unchanged either way, because it is about which pixels are stale, not about how they are produced.
- **Fractional positions, rotation and rounded clips.** Every test was an integer-aligned axis-aligned
  rect. Nothing in the mechanism should change, but a card at `x = 100.5` with an antialiased rounded clip
  was not measured, and the quiet risk is that the outer half-covered column samples differently.
- **Clipping ancestors** (scrolling panels, popups). Argued safe and untested: an ancestor clip removes the
  card's pixels from the device entirely, so it cannot reintroduce stale input. The *layer* case is
  measured and is a real failure; the clip case is not the same thing.
- **The capture path, and the only case that would justify it.** Capture-and-blur is byte-identical to the
  `SaveLayer` form on raster and costs 4-5x, so nothing in this note needs it. The case one would reach for
  it is frost inside a translucent ancestor (3.1) - and it would not help there either, because a capture
  of the device inside a layer captures the layer's offscreen, which is the same surface the backdrop
  filter already sees. That is argued from what a layer is, not measured. The one remaining legitimate use
  of capture is a window-level blur, which is what `Win32MenuWindow` already does. While in that code: the
  two comments claiming Skia ignores an image filter on the paint handed to `DrawImage`
  (`Win32MenuWindow.cs:31` and `:736`) are **stale** -
  `DrawImage(image, x, y, sampling, paintWithImageFilter)` does apply the filter on 4.154, and all five
  overload forms translate correctly, including under a `SaveLayer`.
- **More than a handful of frosted controls at once.** ~0.8 ms each on raster; many of them, or one very
  large one, is a real budget question rather than a correctness one.
- **`Opacity` or `Filter` on the same control as a backdrop filter.** The order in section 3 puts the
  frost outside the shared layer, so the frost is resolved against the device and only the subtree is
  faded or filtered - which is what the order is chosen for. That stacking (a frost layer with another
  `saveLayer` inside it) is not one of the constructions the spike measured, and the resulting appearance
  is unmeasured.
- **Skia's native allocation.** Process-level peak came out at 28-51 MiB, which is not credible for a
  468 KiB layer plus a 781 KiB filter region and is almost certainly allocator growth I could not
  attribute. The allocation figures above are derived from the geometry; the timings are measured.

## 7. Open questions

1. **Does "input is the whole device" survive on GPU backends?** Everything in section 3 rests on it. If it
   does not, the fallback is capture-and-blur at 4-5x cost, and the question becomes whether that cost is
   acceptable for a UI primitive at all.
2. **Should the local clause in 4.1 widen to the whole client rect, or is there a cheaper correct set?**
   Measured: nothing smaller than the card is exact on raster. Untested: whether that is because of the
   filter's input or because of the card's own content, and therefore whether a capture-based
   implementation could do better for very large cards.
3. **Is `ceil(3 sigma)` the right trigger radius, or should it track the measured visible reach?** The
   wider radius is safe and free here, but it is 7 px wider than needed at sigma 16 (48 against a measured
   reach of 41), and at 60 fps with many frosted controls that margin is paid in repainted pixels.
4. **What does `Opacity` on the same control as a backdrop filter look like when the two are composed?**
   The order is decided; the appearance is unmeasured (section 6).
5. **Do the numbers hold for text-heavy frost?** Every test backdrop was a flat pattern plus one moving
   block. A frosted toolbar over a scrolling list of text was not measured, and text is the hardest
   backdrop to judge by eye - the visible reach of a blur is exactly what a blur is expected to remove.
