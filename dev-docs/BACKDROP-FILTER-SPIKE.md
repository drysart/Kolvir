# Backdrop filter spike

Status: spike result. No product code, nothing merged. Branch `spike-backdrop-filter-edges`.

Measured on SkiaSharp 4.154.0, raster (`SKSurface.Create`), Windows x64, .NET 10.
The harness is a throwaway `net10.0` console project kept outside the repo (a project inside the
tree would inherit the package metadata and CS1591 rules in `Directory.Build.props`); section 1 and
section 8 describe it closely enough to rebuild, and the construction under test is 12 lines.

Two questions were asked:

1. Can a CSS `backdrop-filter` equivalent render **pixel-clean** in Kolvir, up to and including the
   outermost pixel of the card, and if so which construction gets there?
2. What repaint region does such a control need, and does an incremental repaint match a full one?

---

## Short version

- **The edge is clean, and it needs no help.** One `SaveLayer` with `Backdrop = blur`, inside the
  control's ordinary clip, is pixel-identical to an independently computed ground truth: **max
  error 0/255 everywhere, including at distance 0 from the card's edge**, at sigma 4, 7 and 16.
  There is no band to work around and no padding to hand it. The backdrop in that test is
  **continuous under and around the card**; a backdrop that *ends* at the card's edge is also
  reproduced exactly, and the transition it contains is the backdrop's own, ~2.3 sigma deep
  (section 2).
- **The 13-16 px band was a measurement artifact.** Eight structurally different constructions,
  including a clean re-implementation of capture-and-blur, all reproduce the ground truth exactly.
  The backdrop filter's **input is the whole device**; only its **output** is confined by the clip.
  A clip equal to the card's bounds starves nothing.
- **The margin rule costs nothing in the sampling direction.** A frosted control needs **0 px of
  padding** and nothing has to be painted outside its bounds. What it needs is the reverse: an
  incoming **reach of `ceil(3 * sigma)`** for the damage test, and a **repaint granularity of the
  whole control**.
- **Partial repaint is the real defect.** Repainting only the damage leaves 23-37/255 errors inside
  a frosted card (55/255 with a more transparent card) every time something moves under it or
  beside it - and damage that never touches the card at all, only its reach, is stale too (9/255 at
  6 px outside). The cause is not a starved clip: it is that the filter samples the framebuffer, which
  still holds the card's *own previous* pixels outside the repainted region. Painting
  `damage + the whole bounds of every frosted control the damage reaches`, iterated, is exact (0/255).
- **Hard constraint found on the way:** a frosted control drawn inside an ancestor's `saveLayer`
  (which `Control.Render` builds for `Opacity < 255` and for any `Filter`) **silently loses its
  blur**.

---

## 1. Method

Everything is drawn in one padded coordinate space. The surface is 128 px larger than the visible
canvas on every side and the backdrop pattern is a function of absolute position, so there is no
cropping and no translated blit anywhere in the harness.

**Ground truth** is the same scene painted on that padded surface, blurred there with a whole-surface
layer filter, and read back at identical coordinates. The card sits 300 px inside the visible area,
which is 4.7 sigma at sigma 64, so no convolution support ever reaches a surface boundary.

**Error metric**: per-pixel maximum absolute channel difference (0-255, alpha included) between a
candidate render and the ground truth, over the card rect, stratified by distance from the card's
edge (`d=0` is the outermost row/column).

Two controls prove the metric has teeth: the ground truth against itself scores `max 0`, and an
unblurred backdrop behind the same card scores `max 82` (sigma 7). A metric that reported 0 for a
clearly wrong render would be useless; this one does not.

What this proves, precisely: the backdrop-filtered render is **exactly** the same pixels as an
unrestricted blur of the same backdrop. It does not prove that Skia's blur matches an ideal Gaussian
- Skia's blur is a three-pass box approximation by design, so a hand-rolled Gaussian would be a
*wrong* reference here. The property that mattered - no edge defect, no starvation, no difference
between sampling inside and outside the control - is the one that is measured.

---

## 2. The edge

`max` is over 120,000 pixels of card interior, `edge` is the worst pixel within 2 px of the border.

| construction | sigma 4 | sigma 7 | sigma 16 |
|---|---|---|---|
| A0 `SaveLayer(Backdrop=blur)`, no card content | 0 | 0 | 0 |
| A1 the same, 43% white card + rim + text | **0** | **0** | **0** |
| A2 the same, opaque card (opaque ground truth) | 0 | 0 | 0 |
| A3 Backdrop = alpha-forced-to-1 `.` blur | 0 | 0 | 0 |
| A4 Clamp tiling instead of Decal | 0 | 0 | 0 |
| B1 capture backdrop, blur offscreen, draw back clipped | 0 | 0 | 0 |
| C1 Backdrop = blur `.` CreateShader(image, clamp) | 0 | 0 | 0 |
| D1 expanded `SKPicture` replayed under `clip = card` | 0 | 0 | 0 |

`edge` is 0 in every row as well. The `struct` column of A1 matches the ground truth's own structure
exactly (24.82 / 23.19 / 0.83 ... walking inward), and that structure is the card's antialiased rim,
not backdrop detail.

### The discriminating measurement

No ground truth is involved in this one:

| comparison over the card rect | max | mean |
|---|---|---|
| A0 with `clip = card` vs `clip = whole surface` | 0 | 0.00 |
| A1 with `clip = card` vs `clip = whole surface` | 0 | 0.00 |
| A1 vs capture-and-blur (different code path) | 0 | 0.00 |
| A1 vs complete-input `CreateShader` form | 0 | 0.00 |
| A1 vs my ground truth | 0 | 0.00 |
| A0 (no card) vs my ground truth | 0 | 0.00 |

If the clip confined the filter's **input**, a card-sized clip could not equal a surface-sized one.
It does, byte for byte. The clip confines the **output** only, which is exactly why the previous
finding "it is confined by the canvas clip, not by `Bounds`" was true and yet led to the wrong
conclusion: those are two different things, and only the output is confined.

### Hypothesis verdicts

- **H1 clip starvation — refuted.** See above. There is no starved band to explain.
- **H2 transparency passthrough — refuted.** Forcing the backdrop's alpha to 1 changes nothing
  (A3 is byte-identical to A1), because the blur of an opaque backdrop is already opaque everywhere
  except at the device border, 300 px away. An opaque card also matches its own ground truth exactly,
  so neither half of H2 explains anything.
- **H3 "the capture code was buggy" — half right.** The capture idea is sound: re-implemented
  cleanly it is byte-identical to the backdrop form. The *claim* that it reproduced the band was
  wrong; it reproduces the correct image, so the band was never in the pixels. Separately, the
  in-repo note in `Win32MenuWindow.BlurBackdrop` that "Skia ignores an image filter on the paint
  handed to `DrawImage`" is **stale**: `DrawImage(image, x, y, sampling, paintWithImageFilter)`
  produces a result identical to the `saveLayer` form (max channel diff 0 over 1,125,376 px, and 179
  away from the unblurred source, so the filter really was applied).
- **H4 picture replay — works, but is unnecessary.** The expanded picture replayed under a
  card-sized clip is correct, which is consistent with "filters resolve at playback". It buys
  nothing, because the plain layer was already correct.
- **H5 mask the band — n/a.** There is no band.

### What "clean" means, precisely

"Pixel-clean" here means: **the card's pixels are exactly what the same blur of the whole backdrop
produces when it is computed with no boundary anywhere near the card** - no more, and no less. It
does not mean "no visible transition at the edge", because a backdrop that ends at the edge has a
real transition in it, and a correct blur keeps it.

Both cases were measured, with the card clipped to its real bounds (`ClipRect`, and the layer clipped
by it), so the filter's output is confined by a genuine clip rather than by the rect of a fill:

| backdrop under and around the card | error vs a correct blur of that same backdrop | max at distance 0 |
|---|---|---|
| continuous (pattern continues past the card) | 0 at every depth | **0** |
| ends exactly at the card's edge, page colour outside | 0 at every depth | **0** |

And the cost of the hard edge itself, i.e. how far a degenerate backdrop differs from a continuous
one, by depth inward from the card's left edge (mean per-pixel max-channel difference, 43% card):

```
d=0:15  d=1:34  d=2:30  d=3:26  d=4:22  d=8:10  d=12:4  d=16:1  d=20..36:1
```

Worst at d=1, down to 1/255 by d=16 - which is 2.3 sigma, the reach measured in section 4. So the
transition is real, its depth is the reach, and the filter reproduces it rather than adding to it.

### Why the band was probably believed

The brief already names the likely culprit: a single-column adjacent-pixel difference pulses at any
hard boundary, so it cannot tell an artifact from a real edge. Two further observations point the
same way: the earlier harness's own "raw blur, no card" panel reported a clean interior, which is
inconsistent with the blur carrying sharp pixels; and its panels A and B quoted identical profiles
to two decimal places, which is what *correct* looks like when both constructions are right.

An earlier version of my own harness did produce such a disagreement, and it turned out to be a **sign
error in its ground truth, not in the construction under test**. It padded a render by drawing the
pattern with `DrawBackdrop(canvas, +pad, ...)` where growing a surface around existing content needs
`-pad`; the padded render therefore showed a region `2 * pad` away from the canvas region, and every
reference it produced was shifted by that amount. That reproduces all of its numbers:
`2 * 64 = 128`, which is `2 (mod 6)`, flips the checkerboard's parity (mean error 87), while
`2 * 192 = 384`, which is `0 (mod 6)`, leaves only hairlines, bars and text mismatched (mean 33), and
`pad = 0` is exact. With the sign corrected the cropped path is **max 0, mean 0.00** against a direct
render at `pad = 8, 64 and 192` - and reading the padded pixels back without any blit at all gives the
same numbers, so the blit is not implicated either (`DrawImage` translates correctly in all five forms
tested, including under a `SaveLayer`). The final harness pads nothing - one surface, the pattern drawn
once, the blur applied in place - so it has no direction to get wrong.

---

## 3. The construction that wins

The plainest one. Inside `Control.Render`, immediately after the control's clip and *before* the
shared `Opacity`/`Filter` layer:

```csharp
using var blur = SKImageFilter.CreateBlur(sigma, sigma);   // Decal is fine

canvas.Save();
canvas.ClipRect(local);                                   // the control's own bounds
canvas.SaveLayer(new SKCanvasSaveLayerRec
{
    Bounds = local,                                       // allocation hint only
    Backdrop = blur,                                      // the backdrop filter
});

// the subtree paints exactly as it does today, optionally inside its Opacity/Filter layer

canvas.Restore();
canvas.Restore();
```

Notes that matter for wiring it in:

- The `Opacity`/`Filter` layer stays a **separate** layer above this one: this one holds the blurred
  backdrop, that one holds the subtree. Both are card-sized, so a frosted control that also fades
  pays for two offscreens, not one - the sharing `Control.Render` does today does not extend to the
  backdrop.
- `Bounds` is an allocation hint. Verified again: clip equal to the card and clip equal to the
  surface give byte-identical pixels.
- Frosted glass is `Backdrop = Compose(colorFilter, blur)`; composing changes nothing about the edge.
- **A frosted control must not be inside an ancestor that paints into its own layer.** Measured: a
  card inside an enclosing `SaveLayer` renders *exactly* as if the backdrop filter were not there
  (max error 82, the same profile as a plain translucent card), because the filter then samples the
  ancestor's offscreen instead of the window. `Control.Render` builds such a layer for
  `Opacity < 255` and for any `Filter`, so this must be enforced or documented. This is the one
  argument in favour of the capture-based form, which can sample the window from anywhere and costs
  4x as much (section 6).
- The whole result rests on "the input is the whole device". That is Skia behaviour, not a promise
  in the API. A regression test that asserts `clip = card` and `clip = surface` agree pixel for pixel
  is what stops this turning back into a 13-16 px band on a future SkiaSharp bump.

---

## 4. The margin rule

Two margins point in opposite directions, and only one of them costs anything.

**Sampling margin: 0 px.** The filter draws from the whole device, so it never needs pixels beyond
the control's bounds. Nothing has to be rendered outside the control to make the control correct.

**Reach, on the way in: `ceil(3 * sigma)`.** This is how far outside its bounds a change moves the
control's own pixels - measured, not assumed. A 4x4 patch placed `d` px outside the card's left edge,
and the largest change it produces anywhere inside the card:

| sigma | effect >= 1/255 out to | zero from | `ceil(3 sigma)` |
|---|---|---|---|
| 4 | 9 px (2.25 sigma) | 10 px | 12 px |
| 7 | 16 px (2.3 sigma) | 17 px | 21 px |
| 16 | 41 px (2.6 sigma) | 42 px | 48 px |

So `ControlFilter.Margin`'s existing constant - Skia clips the blur kernel at three sigma - is a safe
bound in this direction too, and the *visible* reach is a little narrower than it in every case
(2.25, 2.3 and 2.6 sigma): the kernel is truncated at 3 sigma, so nothing beyond `ceil(3 sigma)` can
matter even in principle, and the 8-bit measurement runs out of signal 3-7 px earlier. Section 5
confirms that a trigger radius of `ceil(3 sigma)` covers every case where outside damage actually
changes the card's pixels, at gap 6 and at gap 30.

A radius slightly too wide costs only an unnecessary repaint of one control; a radius too narrow
leaves stale frames. Err wide. An unbounded reach needs no special case in the rule - `D ∩ (B ⊕ ∞)`
is always true, so the control is in the repaint region whenever there is any damage at all - and
section 5 shows that this is expensive but not wrong.

**Repaint granularity: the whole control.** See section 5; no amount of dilating the damage
substitutes for it.

---

## 5. Partial damage

### Mechanism

A backdrop filter is evaluated against the destination framebuffer. In a full repaint that framebuffer
holds the backdrop and nothing else where the card is about to be painted. In an incremental repaint
it holds the **previous frame**, including the card's own previous pixels wherever the clip does not
cover them. So a repaint region smaller than the card paints fresh blur on top of stale card pixels,
and the fresh pixels near the edge of the repainted area are wrong.

This is why dilating the damage makes things *worse* rather than better: each extra ring of
dilation is another band of pixels that gets painted, and that band is itself contaminated, so the
error is pushed outward instead of removed.

### The rule

Let `D` be the dirty region, and `C` the visible controls wearing a backdrop filter, with bounds
`B_c` and reach `R_c = ceil(3 * sigma)` (or `∞`).

```
paint = D
repeat until fixpoint:
    for each c in C:
        if paint ∩ (B_c ⊕ R_c) ≠ ∅:      # the region now touches this control's halo
            paint = paint ∪ B_c           # repaint the whole control
```

- The condition tests the region **as it grows**, not just `D`. Repainting `B_c` is itself damage for
  any frosted control within `R` of it, above or below in z-order, so the loop is what makes the
  result correct - see the stacked-controls measurements below, where repainting A alone leaves
  26/255 in A itself and `D ∪ A ∪ B` is 0.
- It terminates in at most `|C|` passes (each pass adds at least one bound or stops) and cannot
  oscillate, because the region only grows. Walking by z-order does not shorten it: the propagation
  runs in both directions.
- `B_c` (not `B_c ⊕ R_c`): the control's own output never leaves its bounds.
- No `_dirtyAll` is needed. The result is an `SKRegion`, which `UiHost.ClipToPaintArea` already
  accepts, and the re-walk inside that clip repaints the backdrop under the card and the card itself
  without any new machinery.
- A non-finite reach means the test is always true; do not actually inflate a rect by infinity.

### The differential test

Frame N is a full repaint; frame N+1 repaints only the computed region under `ClipRect`, exactly as
`UiHost` does (clear the clip, re-walk). Reference is a full repaint of frame N+1. Sigma 7, an 80x80
block straddling the card's bottom edge and moving 26 px right:

| repaint region | max err | where | in-damage | ring `D⊕R \ D` | rest of card |
|---|---|---|---|---|---|
| `D` (what `UiHost` does today) | 33 | at the damage outline, inside the card | 26 | 33 | 0 |
| `D ⊕ R` | 23 | at the outer edge of the ring | 0 | 23 | 0 |
| `D ⊕ 2R` | 26 | one ring further out | 0 | 0 | 26 |
| `D ∪ card bounds` | **0** | - | 0 | 0 | 0 |
| whole surface | **0** | - | 0 | 0 | 0 |

Same shape at sigma 4 and sigma 16 (max 35-37 and 27 with today's rule, 0 with the rule). Other cases:

| case | today | with the rule |
|---|---|---|
| block entirely outside the card, 10 px away, moving 20 px | max 31, at the card's border | 0 |
| block entirely inside the card, 120 px from any border | max 33, at the damage outline | 0 |
| ...same, card 15% white instead of 43% | max 49 | 0 |
| card moves by (30,20), damage = old ∪ new bounds | **0** | 0 |
| card hidden, damage = its bounds | **0** | 0 |

Four conclusions from that table:

- **`D` alone is not enough** and the visible defect lands in two places: a seam around the damage
  outline *inside* the card, and a ring beyond it. This is the defect that matters in practice: it
  appears every time something animates under or beside frosted glass.
- **`D ⊕ R` is not exact either**, even though it is the geometrically correct set of *changed*
  output. Its interior is perfect (`in-damage 0`) but its outer edge is wrong, because the pixels
  there sample stale card content. This was the hypothesis that partial repaint could be made cheap
  by careful geometry; it cannot.
- **`D ⊕ 2R` is worse**, not better: it just paints a wrong band one reach further out. Of the three
  candidate rules this is the worst.
- **Whole-surface is unnecessary.** The card's bounds are enough, because the stale pixels are
  confined to the card.

The card moving, being hidden or being shown are all exact with today's rule already, because their
damage already covers the card's whole bounds. The rule only bites for damage that is *smaller* than
a frosted control within its reach.

### Stacked frosted controls: the rule must be transitive, in both directions

Two frosted cards, B overlapping A's bottom-right, a block animating under A only, sigma 7:

| repaint region | max in A | max in B |
|---|---|---|
| `D` | 26 | 0 |
| `D ∪ A` | 26 | 26 |
| `D ∪ A ∪ B` | **0** | **0** |

Note the middle row, which corrects an expectation I had earlier: repainting A whole does **not**
make A correct. A's own filter samples the device, and B - painted above A, overlapping it - is still
there as the previous frame's pixels within A's reach, so A's freshly painted edge inherits B's stale
output. The propagation is therefore bidirectional; z-order does not let the loop stop early.

Three frosted 200x180 cards 10 px apart (reach is 21 px), block under A only:

| repaint region | max in A | max in B | max in C |
|---|---|---|---|
| `D` | 31 | 0 | 0 |
| `D ∪ A` | 2 | 0 | 0 |
| `D ∪ A ∪ B` | 0 | 3 | 0 |
| `D ∪ A ∪ B ∪ C` | **0** | **0** | **0** |

So **one extra iteration is not enough in general**: each pass fixes the card it just added and
uncovers the next one down the chain. The loop is bounded by the number of controls (each pass adds
at least one bound or stops, so at most `|C|` passes), and it cannot oscillate, because the rule only
ever *adds* bounds - it is a monotone closure over a finite set of controls. In practice it settles in
one pass for any two frosted controls more than `2 * ceil(3 sigma)` apart, since only controls within
reach of one another can chain at all.

### The trigger: damage entirely outside the control

Everything above had the damage under the card. The trigger is the other half of the rule - damage
that never touches `B` but lands inside `B ⊕ reach`. A 60x60 block entirely left of the card, moving
20 px down, `gap` = distance from the block's right edge to the card's left edge. "Effect" is how much
the card's pixels actually change between the two frames, i.e. the error of not repainting it:

| sigma | reach | gap | trigger fires | effect in card | repaint `D` only | repaint `D ∪ B` |
|---|---|---|---|---|---|---|
| 7 | 21 | 6 | yes | 9 | 9 | **0** |
| 7 | 21 | 30 | no | 0 | 0 | 0 |
| 7 | 21 | 60, 300 | no | 0 | 0 | 0 |
| 16 | 48 | 6 | yes | 10 | 10 | **0** |
| 16 | 48 | 30 | yes | 1 | 1 | **0** |
| 16 | 48 | 60, 300 | no | 0 | 0 | 0 |

- Outside-only damage **is** stale today and the error is not the ring error of section 5 but the
  whole difference: with nothing invalidating the card it keeps its old pixels (9/255 at gap 6,
  sigma 7), and repainting `D ∪ B` is exactly 0.
- At gap 30 (sigma 7) the effect is **0**, and at gap 30 with sigma 16 it is 1 - which is the
  discriminating pair: 30 px is outside a 21 px reach and inside a 48 px one. So the trigger radius
  is the reach, and 30 px is far enough to be a no-op only for the smaller sigma.
- The trigger radius `ceil(3 sigma)` exceeds the visible reach by 3, 5 and 7 px at sigma 4, 7, 16.
  That margin is free - the test is one intersection - and it is the direction that fails safe.

### Unbounded reach

With a reach of `float.PositiveInfinity` the trigger fires for damage anywhere, so the card is
repainted on every frame that has any damage at all. Measured at a gap of 300 px (sigma 7, far beyond
any blur): repainting `D ∪ B` is still **0**, and it is what a correct frame needs - repainting a
control's whole bounds is always a superset of the pixels that changed. So an unbounded reach is
**expensive, not wrong**: the card pays its ~2.5 ms on every damaged frame (against 0.67 ms for
damage-only at 1080p, section 6), and the rest of the surface is untouched - `_dirtyAll` is still not
required by it. The only implementation hazard is arithmetic: `rect.Inflate(∞)` overflows, so the
test has to treat a non-finite reach as "always true" rather than actually inflating.

I could not construct a genuinely unbounded *backdrop* filter on this Skia version - a blur's reach
is always `3 sigma` - so "unbounded" here is the rule being exercised with an infinite radius, which
is what `ControlFilter` would hand it for an unbounded custom filter.

### What it means for `UiHost`

`_dirty` / `_dirtyAll` (around lines 899-960) currently assumes damage is confined to what was
invalidated. It needs one step before `var whole = ...; var area = ...;`: expand the region as
above. Then:

- a frosted control that the damage reaches is repainted whole, which mirrors the existing
  "a control wearing a margin filter repaints whole" rule - same idea, opposite direction - and the
  expansion iterates over frosted controls because a repaint is damage for its neighbours;
- nothing needs `_dirtyAll`, and `whole` can stay false;
- `area` (the region's bounds) grows to take in the card, which is what invalidates the extra pixels
  for the backend;
- the cost is bounded by the card's area, not the window's (section 6).

`ControlFilter` should probably grow a `BackdropFilter` sibling with the same `Margin` notion, since
the number is literally the same `ceil(3 * sigma)` - and a `Reach` that may be `float.PositiveInfinity`
already models "always repaint this control" with no special case.

---

## 6. Cost

Raster, 1920x1080 surface, one 400x300 card, 40 frames, median. A cheap backdrop under the card so
the numbers are about the filter and not the scene.

| sigma | no filter | `SaveLayer(Backdrop)` | capture-and-blur |
|---|---|---|---|
| 4 | 0.52 ms | 1.26 ms (+0.74) | 3.53 ms (+3.0) |
| 8 | 0.52 ms | 1.34 ms (+0.82) | 3.78 ms (+3.3) |
| 16 | 0.51 ms | 1.41 ms (+0.90) | 3.91 ms (+3.4) |
| 64 | 0.51 ms | 1.98 ms (+1.47) | 8.07 ms (+7.6) |

- **The filter costs ~0.8 ms per frame per 400x300 card at sigma <= 16, and it does not scale with
  sigma²** - sigma 4 to 16 is flat within noise, because Skia's blur is a three-pass box
  approximation with a per-pixel constant. A large, soft blur is nearly free; only the region it has
  to cover grows. At sigma 64 the cost rises because the filter's input region is 2.7x the area at
  sigma 16.
- **Capture-and-blur is 4-5x the cost** (a full-surface snapshot has to be copied on the next draw,
  plus an offscreen).
- Marginal cost against surface size (sigma 8): 0.79 ms at 1280x720, 0.80 ms at 1920x1080, 1.12 ms at
  3840x2160. Mostly proportional to the card's filter region; there is a small surface-dependent
  component I could not separate from cache effects.
- **Allocation** (geometric, from the construction): the layer Skia allocates for the `saveLayer` is
  the clip area, 468 KiB; the blur's intermediate is the filter region, 548 KiB at sigma 4, 621 KiB
  at sigma 8, 781 KiB at sigma 16. The capture path adds the offscreen plus a 1920x1080 snapshot copy
  (8.3 MiB). I could not measure Skia's native allocations directly - see section 7.
- **Cost of the damage rule in the common case** (static frosted card, 60x60 block animating under
  it, 1920x1080 window): full repaint 11.3 ms (heavy backdrop), `damage ∪ card` 2.49 ms, damage only
  0.67 ms. The rule repaints 6.4% of the surface for 0.21% damage - a 4.5x saving over a full frame,
  and the extra 6.2% of pixels is exactly what correctness costs.

---

## 7. What I could not determine

- **Any GPU backend.** Everything here is raster. Whether a Vulkan/D3D12/GL/Metal backdrop filter
  can read back the render target it is drawing into, whether that forces a flush or a tile resolve,
  and whether the "input is the whole device" behaviour survives is unmeasured. If it does not hold
  on GPU, the construction needs the capture form, and the damage rule still holds (the capture form
  is pixel-identical to the backdrop form on raster).
- **Skia's native allocation.** Process-level peak private bytes per construction came out at
  28-51 MiB, which is not a credible figure for a 468 KiB layer plus a 781 KiB filter region and is
  almost certainly allocator/cache growth I could not attribute. The allocation numbers above are
  derived from the geometry, not measured. The timings are measured.
- **Fractional positions, rotation and rounded clips.** All tests are integer-aligned axis-aligned
  rectangles. The mechanism has no reason to change, but a card at `x = 100.5` with an antialiased
  rounded clip was not measured, and the seam may differ at its antialiased edge.
- **Ancestor clips (scrolling, popups).** Argued but untested: an ancestor clip removes the card's
  pixels from the device entirely in the clipped-out area, so it should not reintroduce stale input.
  The *ancestor layer* case in section 3 is measured and is a real failure.
- **Seam magnitude is scene-dependent.** 23-55/255 here, with a mid-contrast checkerboard and a 43%
  (or 15%) white card. A high-contrast backdrop behind a near-transparent card can be worse; I did
  not put a bound on it.
- **More than a handful of frosted controls at once.** Cost is ~0.8 ms per card at sigma <= 16 on
  raster, which extrapolates badly for a window full of them, but I measured one card and two
  stacked cards only.

---

## 8. Reproducing

The harness is a single-file `net10.0` console project referencing SkiaSharp 4.154.0. In outline:

- a 1256x896 `Rgba8888/Premul` surface, visible canvas at `+128`;
- a backdrop of 6 px checkerboard cells, 1 px white hairlines, 3 px dark bars and 26 px text, drawn
  through an integer translate so the pattern is a function of absolute position;
- a 400x300 card at `(428, 348)` with a 43% white fill, a 1.5 px antialiased rim and one line of text;
- the ground truth from section 1, `BandReport` for the per-band max/mean, `Diff` for the pairwise
  identity checks, `ReachCurve` for the section 4 table, and `Experiment*` for the section 5 frames
  (each builds a live surface, repaints only the chosen region under `ClipRect`, and compares against
  a fresh full render);
- sigma is a command-line argument (4, 7, 16 were used), and every candidate is also written to PNG.

The damage experiments use `ClipRect(region)` + `Clear(pageColor)` + a re-walk, which is what
`UiHost` does (`ClipToPaintArea`, `DrawPaint` with `Src`, then `_root.Render`).
