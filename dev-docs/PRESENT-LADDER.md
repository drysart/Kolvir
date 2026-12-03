# The present ladder

Stage 1 asked the display what it can do. Stage 2 made every render surface able to hold light above
white — the container that ships is half-float RGBA keeping the **SDR encoding**, sRGB-precise for
everything inside the range and extended above it. Neither could *show* it: the chain was still
`B8G8R8A8_UNORM` tagged gamma 2.2, so everything above white was clamped at the swap chain. This layer
negotiates the chain itself, per output, and records what the output actually agreed to.

**What this layer is responsible for, in one paragraph.** Choosing the chain — format *and* colour space
together — from what the output answered; converting the working surface into that chain, which on an
encoded container means the 8-bit rung needs no conversion at all, scRGB needs only Skia's decode plus a
tone map and a scale, and PQ needs the whole of it in a shader including the primaries matrix; advertising
HDR10 metadata from figures the display reported and never from figures it did not; re-running the ladder
when the output changes and re-fitting the tone map with it; waiting on the settle window rather than on
the `HRESULT`; and giving the user a command that prints what their own hardware answered, because that is
the only thing that can turn any of this from an assumption into a measurement.

## 0. The rule this layer serves: frames are never delayed by capability negotiation

This is a design principle for the toolkit, not a property of this feature, and it is what every
decision below is measured against:

> Rendering must **not** wait on any scan. It is far more preferable for the UI to continue to display
> in SDR mode, even if it is for several seconds, than to cause **any** hitch in delivering frames.

What that means in practice, and what the code now does:

- **The present path waits on nothing.** Not a probe, not a rung decision, not a `ResizeBuffers`, not a
  retained-surface rebuild, not the settle window. A frame goes out on the chain that is ready, or on
  the previous one. It never goes out late.
- **SDR is a fully valid steady state, indefinitely.** The HDR rung is an upgrade the application earns
  when the machinery is already ready, never a mode it must reach before drawing. Nothing is gated on
  having reached it — not startup, not the first frame, not a resize.
- **The switch happens between frames.** Deciding happens off the render path (a posted timer, §10);
  adopting happens after the frame that was already being presented. The frames in between are the old
  rung's, and the log says how many: *"rung 3 -> rung 1, adopted 7 frame(s) after it was asked for,
  presenting rung 3 in between"*.
- **An unverified rung is never presented through.** A frame in the wrong colour space is worse than an
  older frame, because the user sees wrong colours instead of a slightly stale picture. A rung whose
  path has not answered is not presented, and a chain that will not build keeps the one that works.
- **The 4 s settle bound is a bound on the upgrade attempt, not on a frame.** If the path has not
  settled, the current rung keeps presenting and nothing is delayed by the waiting.

`AnUpgradeThatCannotBeAdoptedNeverStopsTheFrames` pins it: with the ladder pointed at a rung this
machine cannot build a chain in, twelve frames go out on the chain that works, between every pair of
which a renegotiation is attempted, and none of them is late.

**And the rule beside it: the message pump is never blocked by the renderer.** Frames may be dropped,
stretched or presented late; input, window moves and repaints are always serviced. That is stronger
than "do not block the UI thread for long", and it is what a *symptom* distinguishes: a slow renderer
looks choppy, while a blocked pump stops the window being moved, stops hover states and stops clicks —
which is exactly what was reported from the reader's machine while resizing. Every wait in the present
and resize paths is therefore bounded:

| Where | Bound | Why |
|---|---|---|
| `WaitForPresentBuffers` before a reallocation | **2 ms** | DXGI answers authoritatively in `ResizeBuffers`; a late frame is cheaper than a frozen window |
| the frame-latency wait in `Present` | **2 ms**, and the frame goes out whether or not it signalled | pacing is a nicety, a free message pump is not |
| `Submit(synchronous: true)` and `PurgeResources` | once per **reallocation**, which is what a size change is | the drain is required before `ResizeBuffers`, not per message |
| `ResizeBuffers` + the retained rebuild | **on the size message itself** | see the third rule below |

**And the third rule: a resize never changes what the chain is, only how big it is.** It does not decide a
rung, sample an output, or change the colour space, the format, the flags, the buffer count, the waitable
or the frame latency. Those are decided when the chain is created and when the *output* changes -
creation, a monitor move, a display change, a DPI change - and a size message is none of those. The
ladder is therefore unreachable from `OnSize` and from everything below it, and a reallocation replays
the creation-time configuration through the one function both paths call
(`Win32ChainConfig.Apply`), which is also where the frame-latency waitable is re-acquired. There is no
per-resize state to be left set, because none is stored.

**And the fourth: a rebuilt surface is cleared and fully repainted.** A retained buffer Skia allocates
holds whatever was in that memory - Skia does not zero it and does not clear it for you - so the one that
replaces the previous frame is cleared as it is created and the next frame is a full frame whatever the
damage tracking says. "The frame is what the UI would draw" and "the frame contains only what the UI
drew" are two halves of one guarantee: a surface whose first contents are memory is a surface that shows
whatever happened to be there, which reads as a background that changes by itself after a switch and as
a chart of solid patches turning into blocks of saturated colour.

**And the fifth: the window is never left unpresentable.** Not during a negotiation, not on failure, not
across a working-surface change. A chain reallocation releases the window's retained surface before the
driver will let the chain's buffers go, so **a reallocation that drops the surface owes the window a
surface on every outcome** - including the outcome where the chain refused the new format, which keeps the
chain it had and gets its surface back in the space it already used. This is not a nicety: `Present`
returns `RetryDirect` when there is no surface, so a reallocation that ends without one is not a slow
window but a window that never paints again. The reader's matrix is the evidence - dragging *down* to an
SDR display worked and dragging *up* onto an HDR one went black, because the upgrade is the case that has
to change the chain's format. `EnsureRetained` is that promise on the failure path and
`SettleWorkingSurface` is the same promise on the success path, and both are reachable from every
renegotiation.

**And the sixth: the rung follows the output; the working surface follows the resolved preference for that
output.** These are one decision, taken in one place, and creation, a preference change and a monitor move
all take it there — a size change takes it nowhere. A monitor move *can* change the working surface,
because a monitor move is an output change and `Auto` means "use HDR where it is available"; the display
the window arrived on is exactly what decides that. On the shipped `SdrOnly` default it still changes
nothing at all, on any display, which is what keeps dragging free for an application that never opted in.
Everything else follows from the pair: an automatic window that moves onto a panel with an HDR path gains
the rung and the half-float surface together, and gives the memory back when it leaves.

**And the seventh, which is a contract rather than a technique: a colour an application can paint today
must not move.** Inside the SDR range and gamut the whole chain is a round trip — sRGB into the working
surface, the tone map, the scRGB scale, the chain, and the display reading it back — and that round trip
must be **the identity, to within one 8-bit code per channel, in every present mode**. Above 1× there is
no SDR reference, so headroom is the only place HDR is allowed to differ. `EveryColourInsideTheSdrGamut`
holds it: the six primaries, the six secondaries, a pure blue, the blue-greys and cool and warm greys the
chrome actually uses, and neutrals at 0, 0.25, 0.5, 0.75 and 1, each at alpha 1, 0.5 and 0.25, driven
through the same working-surface, tone-map and scale code the tier runs. Two things this test settles by
measurement rather than by argument: a colour that is not neutral is the case a doubled primaries
conversion moves and a saturated primary is nearly invariant under, which is why the earlier tests passed
while the chrome was shifting; and a translucent colour is expected to land at a different *luminance*
in linear light, with the channels moving together — no tint, by construction. It runs on Skia's raster
pipeline, though, and the window does not: the palette that actually holds the contract on a device is
`WorkingSurfaceColourTests`, and "Where the light was lost, measured" below is what it took to find out.

**An earlier compositor hypothesis, now dead.** The first reading of the report was that Windows converts
two different present paths differently and is not obliged to agree to the code. That is **withdrawn**: the
tint reproduces at rung 3 on a WARP window with no HDR anywhere, which no compositor conversion explains.
It is kept here only so the reasoning is visible.

### Where the light was lost, measured

SkiaSharp 4.154.0, a WARP device, rung 3, no HDR anywhere: the tint reproduces here, and it is this layer's.

| Surface | Same page, same pixel |
|---|---|
| 8-bit sRGB | `35,40,47` — the reference, and what the headless render produces |
| 16-bit linear Rec.2020 | `38,38,47` — R +3, G −2, the tint, visible on the glass |

`KOLVIR_COLOUR_PROBE=1` prints the value inside the working surface and the value that reaches the chain,
and for that frame they were both `38,38,47`: the colour is already wrong before the present conversion, so
the present conversion and the compositor are both cleared.

**Two readings were wrong before the third was measured, and both are worth recording.**

The first was that Windows converts two different present paths differently and is not obliged to agree to
the code. Withdrawn: the tint reproduces at rung 3 on an SDR WARP window, which no compositor conversion
explains.

The second was that Skia applies a primaries matrix to premultiplied values, so the fix was to stop
converting twice. That reading fits the alpha sweep — error zero at α = 0, zero at α = 255, largest in the
middle — but it does not survive the identity test below, because a surface whose per-draw conversion
carries *no matrix at all* is wrong too.

**The identity test, which is the measurement that settles it.** A translucent fill of a colour over
*itself* must return that colour, whatever arithmetic the pipeline uses. Read raw as half floats, over a
surface cleared to `27,31,36`:

| Surface | `27,31,36` at α = 128 | Correct? |
|---|---|---|
| 8-bit sRGB, GPU — reads back `27,31,36` | `27,31,36` | yes |
| F16 linear **Rec.2020**, GPU | `0.01389,0.01459,0.01639` | **no** |
| F16 linear **Rec.709**, GPU | `0.00938,0.01466,0.01662` | **no** |
| F16 linear Rec.2020, raster | `0.01215,0.01355,0.01718` | yes |
| F16 linear Rec.2020, GPU, **opaque** | `0.01877,0.02190,0.02985` — the exact converted colour | yes |

Rec.709 has no primaries matrix in its per-draw conversion and it fails the identity test as well, so the
matrix is not the mechanism. What does fit is **quantisation**: the implied source of the failed blends
lands on a 256-step grid — `(4,6,8)/255` for a colour whose working-space values are `(0.0188,0.0219,0.0299)`
— and the same surface agrees with the raster path to 0.3 % for a bright colour while differing by 14 % for
a dark one. A solid paint colour reaches the fragment shader **as an eight-bit premultiplied value**; in a
linear space the chrome's light is around `0.012`–`0.030`, where one step of 1/255 is a fifth of the value.
An opaque colour takes a different route and is exact, which is why only *blended* chrome was tinted, and
why a palette of opaque primaries looked right.

**The fix first shipped was a change of vehicle, and it worked — it was then removed, for a better reason.**
The colour was handed over as **one pixel of half-float light in the surface's own space**, sampled as a
shader, so no solid-colour path was entered at all:

| Same 16×16 draw, GPU | α = 128 |
|---|---|
| cleared to `27,31,36` | `0.01215,0.01355,0.01718` |
| the same colour over itself | `0.01215,0.01355,0.01718` — the identity **holds** |
| `35,40,47` over it, GPU | `0.01546,0.01727,0.02240` |
| `35,40,47` over it, raster | `0.01546,0.01727,0.02240` — **identical** |

And on the live window, `KOLVIR_COLOUR_PROBE=1`, rung 3, the two surfaces read the same byte:

| Surface | Same page, same pixel |
|---|---|
| 8-bit sRGB | `35,40,47` |
| 16-bit linear Rec.2020 | `35,40,47` |

**Three things were then tried against it, and each one narrowed the answer.**

*The type is not the problem.* `SKPaint.ColorF` (`SKColorF`), and `SKPaint.SetColor(SKColorF, colourSpace)`,
were measured against `SKColor` through the same GPU surface, with the same colours, at α = 0, 32, 64, 128,
192, 255 and in the identity case. All three routes are **byte-identical in all twenty rows**. The binding is
not rounding on the way in — it calls `sk_paint_set_color4f(handle, &value, IntPtr.Zero)`, four floats
straight through, no `SKColor` round trip — so the loss is inside Skia's solid path, not in the wrapper the
toolkit would have used. A `ColorF` supplied *already in the destination space* does not help either: with a
null colour space Skia decodes it again (`0.03342 → 0.00271`, and `sRGB decode(0.03342) = 0.002613`).

*The operand is eight-bit and premultiplied, and the clearest single piece of evidence is a `Plus` blend at
α = 255.* A blend that still needs the source as a *value* — `Plus`, `Modulate` — does not escape the
quantisation: `Plus` returned **equal channels**, `0.03528,0.03528,0.04706`, where the truth is
`0.03342,0.03656,0.04550`. Nothing but an eight-bit premultiplied operand does that to a non-neutral colour.

*The vehicle costs, and it was measured rather than argued.* The image route was exact and about **5.5×–6.2×**
the cost of a constant colour per fill on WARP (see "Measuring the route" below), and it turns out to change
something else: a paint that carries a shader cannot use Skia's subpixel text path, so glyphs are drawn
differently. It was the right answer to the question asked and the wrong answer to the question that mattered.

**The answer that mattered was the container, and the reader made the decision.** After the tint, the menu
bar and the page list's selection were reported in turn, and the reader drew the conclusion worth acting on:
*"I'm concerned that we're targeting fixes to specific colours and not solving the problem in general."*
Three colours wrong in three rounds is a fix that went where the inspection looked. A catalogue-wide
comparison then found the class: **every translucent pixel of every page composites in a different space than
`SdrOnly` composites it**, because a *linear* working surface blends in light while an eight-bit sRGB surface
blends in codes. No per-colour conversion can change that, and no choke point can enforce it — the difference
is not the colour, it is where the blend happens.

**A colour a quarter of the range off is not acceptable, and that ruled the container.** Measured against the
8-bit sRGB frame over the catalogue, with values stored **sRGB-encoded** and allowed above 1.0:

| Container | Worst channel delta | Pages moving | Pixels above 2 codes |
|---|---|---|---|
| F16, sRGB encoding, **Rec.709** primaries | **2 codes** | 77 of 77, on antialiased edges | **0** |
| F16, sRGB encoding, **Rec.2020** primaries | **37 codes** | 44 of 75 pages above 8 codes | **506,982** |

Widening the triangle is not free even when the encoding is: averaging *encoded* values in a different
triangle is not the same arithmetic as averaging them in sRGB's, because the matrix sits between the two.
`59,59,255` comes back `96,73,255`. So the container stage 2 now ships is **half-float RGBA, sRGB encoding,
sRGB primaries, tagged** — the same space as the 8-bit surface it replaces — and wide gamut is deferred with
that arithmetic rather than assumed.

**With an encoded container the identity stops depending on any conversion code at all.** A colour and the
surface share an encoding, so a solid fill, a blend and an antialiased edge are the arithmetic they always
were, on the GPU as on the raster path, with no choke point to enforce and no control able to bypass it. That
is why this was a container change and not fifty conversions, and it is why the image route, its shader
cache, the per-draw conversion and the separate text pass were **deleted** in this layer rather than
maintained: `Painter` paints with `Color = colour` again, and `TextRenderer.Draw` with it.

**Two lessons from measuring it, so the next reader does not repeat them.** `SKBitmap.GetPixel` on a
half-float bitmap returns colour-managed sRGB bytes, not the values the chain holds — a correct chain read
that way looks wrong (a pure blue came back as 168 instead of 255). Read the raw half floats, or read the
surface back through an sRGB one. And a translucent scrim blended in linear light lands at a *different
luminance* than the same scrim blended in encoded sRGB: that is the decision, not a defect, so no test may
compare a translucent blend across the two surfaces.
`AlphaDoesNotMoveAColourBlendedOverItself` walks α = 0, 32, 64, 128, 192, 255 on a blue-grey and a
saturated red and requires each to come back unchanged, which is the shape of the error rather than its
absence at one alpha; `TheGpuBlendsTheSameAsTheRasterPathOnTheWorkingSurface` compares the two pipelines on
the one surface both are asked to fill, which is the only thing about a translucent blend that can be wrong.

**And the lesson that cost four rounds: a raster colour test proves nothing about the GPU pipeline.** Every
colour test in this layer built its surfaces with `SKSurface.Create(info)`, which is Skia's raster
implementation; the window paints into a `GRContext` surface, where a solid colour takes a route the raster
path does not have. A suite of raster assertions therefore reported an exact round trip, repeatedly, while
the chrome on the reader's screen was tinted — and `EveryColourInsideTheSdrGamut`, which is a raster test,
still reports an exact round trip today. `AColourPaintedOpaqueLandsOnTheSameBytesInTheHdrSurface`,
`AlphaDoesNotMoveAColourBlendedOverItself` and `TheGpuBlendsTheSameAsTheRasterPathOnTheWorkingSurface` drive
a real device and would each have caught this.
### Measuring the route on the hardware that decides it

The one-pixel image is exact, and on this machine it is also expensive. Whether that cost survives onto real
hardware — and whether it lands on the CPU or the GPU — is not a question a software rasteriser can answer,
so it is a command rather than a paragraph:

```
KolvirDemoApp --colour-bench [width] [height] [frames]      (default 3840x2160, 300 frames per cell)
```

It shows nothing, asserts nothing, and writes `%LOCALAPPDATA%\Kolvir\colour-bench.txt`; that file is the
thing to send back. It draws **one scene four ways** — {half-float, 8-bit sRGB} × {constant paint colour,
one-pixel image} — on one device, and it **alternates the four cells every frame** rather than running them
in blocks, so a clock boost, a thermal step or a driver hiccup cannot masquerade as one route being slower
than another. Warmup frames are discarded and the count is printed. The scene is fixed: 600 rects over 40
distinct colours plus two runs of text, the same every frame, so two machines can be compared if anyone ever
wants to.

**Nothing on the painting path uses the image route any more**, so the route columns are the cost of a
technique the toolkit declined — kept because a future reader will reach for it, and because the table is
where the reason it was declined is written down. Two ratios fall out of one run:

- **the route ratio** — the two half-float cells — what it would cost to put a colour into the surface as a
  one-pixel image instead of a constant paint colour;
- **the container ratio** — the two constant cells — what the half-float surface itself costs per frame
  against 8-bit sRGB.

The report splits each frame into **build** (issuing the draws) and **submit** (flush plus a synchronous
submit, the only completion point available without GPU timestamps in this binding). That split is the
interesting part on a real GPU: if the difference is in *build* it is CPU-side and a design would pay it per
draw; if it is in *submit* it is fill-rate or sampling and it is paid per pixel.

**The software baseline, measured here on WARP at 1280×720 with 120 frames a cell — and these figures are
labelled because they are not comparable with anyone's hardware:**

| Cell | median | p95 | max | build | submit |
|---|---|---|---|---|---|
| half-float extended, constant colour | 1.50 ms | 1.86 | 2.05 | 0.28 | 1.21 |
| half-float extended, one-pixel image | 8.00 ms | 9.67 | 11.14 | 0.81 | 7.40 |
| 8-bit sRGB, constant colour | 1.06 ms | 1.24 | 1.64 | 0.28 | 0.79 |
| 8-bit sRGB, one-pixel image | 7.63 ms | 8.88 | 10.62 | 0.80 | 6.83 |

Route cost **5.32×**, container cost **1.42×**, on a CPU pretending to be a GPU. Almost all of the route's
cost is in *submit* here (7.40 of 8.00 ms), which on WARP means software texture sampling rather than a
CPU-side per-draw penalty — and that is exactly the kind of inference a hardware run would be needed to
check, if anyone ever wanted the route back.

#### What the 5090 answered

The same command, on the reader's machine: RTX 5090, adapter key `10de-2b85-53031462`, 3840×2160, 600
rects over 40 colours plus two text runs, 300 measured frames per cell after 8 warmup frames. **Hardware
figures; they are not comparable with the WARP ones above and neither is comparable with another machine's.**

| Cell | median ms | build | submit |
|---|---|---|---|
| half-float extended, constant colour | 0.37 | 0.22 | 0.13 |
| 8-bit sRGB, constant colour | 0.35 | 0.22 | 0.12 |
| half-float extended, one-pixel image | 1.63 | 0.69 | 0.94 |
| 8-bit sRGB, one-pixel image | 1.63 | 0.69 | 0.94 |

**Container cost 1.04×** and **route cost 4.44×**.

Two things in that table are worth more than the ratios:

- **The route cost is identical on both surfaces — 1.63 ms either way, to the printed digit, with the same
  0.69/0.94 build/submit split.** The container was never what the image route cost; the shader was. That
  is the measured reason deleting the route lost no exactness and no performance, and it is a stronger
  statement than the WARP run could make, where the two cells were 8.00 and 7.63 ms apart enough to leave
  the question open.
- **1.04× against the 1.5× threshold**, which is below the spike's own 1.36×/1.40× estimate on the same
  hardware. The container question is answered on the hardware that decides it.

**What this measures, and what it does not.** The bench draws into a surface: no window, no swap chain, no
vsync, no pacing. So **the render target is now verified on hardware at 1.04×**, and that is the whole of
the claim. **The per-frame present conversion — decode, tone map, encode over a full 4K frame — is still
unmeasured on hardware**, and it exists only on an HDR rung. It is a different cost with a different shape
(one full-screen blit through a colour filter), it is paid once per present rather than per fill, and
nothing in the numbers above says anything about it. The command that would measure it is the present path's
own frame timing on `--page measured-rendering` over an scRGB rung, which needs a display the ladder lands
on; that measurement has not been taken.

**The same run also answers what the route buys, and the answer is nothing.** It draws one frame each way at
full alpha and compares them: on WARP, **602 and 592 pixels differ, in the box `(21,668)-(124,699)`, worst
38 codes**; on the 5090, **587 and 526 pixels differ in the box `(21,2108)-(124,2139)`, worst 2 codes**.
Those boxes are the two text runs, and the rectangles agree **bit for bit** on both surfaces. **The counts
do not agree between the two surfaces** — that is the point, not a rounding: a paint that carries a shader
cannot use Skia's subpixel text path, so the glyphs are rasterised differently and the number of pixels that
move depends on the way the edge happens to land. The route changes how text is drawn as well as costing
four to six times the frame, and it does not make a colour any more exact, because on an encoded container a
constant colour already *is* the colour's own encoding. That is the last measurement that had to be made
before the route could be deleted, and it is why the deletion is not a loss.

**Read the two ratios, not the absolutes.** A ratio is meaningful only within one machine and one run; a
software figure and a hardware figure are not comparable, and neither is one machine's absolute milliseconds
against another's. The file says so too, so it cannot be quoted out of that context by accident.

### The catalogue, and the property a palette cannot assert

**A palette asserts the colours someone thought of.** That is the lesson of the next round, and it came from
the reader: after the chrome was fixed they reported two more colours — the menu bar and the page list's
selection — and said the thing worth acting on: *"I'm concerned that we're targeting fixes to specific
colors and not solving the problem in general."* Three colours wrong in three rounds is a fix that went
where the inspection looked.

So the assertion is no longer a palette. `NoPagePaintsAColourDifferentlyOnTheHalfFloatSurface` paints
**every page the sample can draw** into two working surfaces on one device and compares **every pixel**,
reporting the page, the number of pixels that moved, the box they moved in and the worst channel. A failure
names a control rather than a colour. Three of the 77 pages are excluded, visibly, and the report says which:
`animated-gif` and `animated-webp` because their content moves between two captures, and `hdr-present-path`
because its content *is* the answer about the working surface - it draws the present negotiation it is
running on, so it is required to differ.

**The reference has to be the same pipeline.** The first version compared a raster 8-bit frame against a
device frame and reported 43-code differences on a blurred panel: an 8-bit *raster* frame and an 8-bit
*device* frame are already not identical, because Skia's blur and shadow paths differ between them. That is
a pipeline difference and it has nothing to do with colour. Both frames are therefore painted on the device,
which is also the reader's own comparison: `SdrOnly` against `Auto` on one display.

**What it found, and it is not a colour.** Against the **linear** container, all 77 pages differed by 20 to
60 codes, and the arithmetic says exactly what the difference was. A 50% white wash over the accent blue
`58,118,238`:

| Surface | Result | What predicts it |
|---|---|---|
| 8-bit sRGB | `157,187,247` | encoded-domain arithmetic: `(255+58)/2 = 156` |
| 16-bit **linear** Rec.2020 | `191,202,247` | linear-light arithmetic: `0.5 + 0.5·linear(58/255)`, re-encoded `= 191,202,247` |

The linear surface reproduced the linear-light prediction to the code. **Every translucent pixel of every
page was composited in a different space than `SdrOnly` composites it** — the menu bar's hover wash, the list
selection, every scrim, every antialiased glyph edge — and no per-colour conversion could change that, because
the difference was not the colour, it was where the blend happens. Opaque colours were identical in both
surfaces, which is why the earlier palette passed: a palette is mostly opaque.

**Against the container that shipped — half-float, keeping the SDR encoding — the same test reports no page
moving more than two codes, and those differences are not colours.** They are sixteen pixels of the chrome,
on the antialiased edges of the caption-button glyphs, all three channels by one or two, because the 8-bit
path quantises a partial-coverage blend to whole codes and the half-float path keeps the fraction and rounds
once. A solid fill, a scrim and a border all land on **zero**. That is why this test now **asserts** rather
than reports, and why its tolerance is two codes with that reason written down: three codes anywhere is a
colour, and a colour is what it exists to catch.

**The second defect the enumeration turned up is discharged by the same change.** `MenuBarView` and
`MenuRenderer` paint with their own `SKPaint` and their own `SKColor` — never through `Painter` — and roughly
twenty files in the drawing layer do the same. Under the linear container that was a few codes on every one
of them, and an audit would have had to visit all twenty. Under an encoded container it is no difference at
all, which is the argument for fixing the surface rather than auditing the controls — and the catalogue test
is what holds that for every page rather than for the ones somebody remembered.


**This was learned the hard way, and the lesson belongs here.** This layer first deferred the rebuild
through a 60 ms timer and gave `Present` a resize mode. Neither is needed for HDR, both are new
behaviour in the frame path, and the reader's report - "repaints horribly delayed, unrelated to whether
I am dragging" - is what a persistent state set by a size message looks like. A resize applies on the
size message, as it did before this work.
`ASizeBurstNeverBlocksTheMessagePump` drives 120 size changes with a message posted into the same loop
and asserts the longest gap between serviced messages stays under 250 ms: here it is **3.4 ms**, the
worst single size change is **3.4 ms**, and the whole burst takes 108 ms.

## 1. The rungs

Tried top down, each gated on an answer the output actually gave:

| Rung | Chain format | Colour space | `DXGI_COLOR_SPACE_TYPE` | What it presents |
|---|---|---|---|---|
| 1 | `R16G16B16A16_FLOAT` | `RGB_FULL_G10_NONE_P709` (**scRGB**) | **1** | light above white as half floats |
| 2 | `R10G10B10A2_UNORM` | `RGB_FULL_G2084_NONE_P2020` (HDR10 PQ) | 12 | light above white as PQ codes |
| 3 | `B8G8R8A8_UNORM` | `RGB_FULL_G22_NONE_P709` (sRGB) | 0 | nothing above white: today's present |

**The format and the colour space travel together.** A float chain tagged gamma 2.2 renders washed
out and an 8-bit chain tagged scRGB renders clipped, so neither half of a rung is ever chosen without
the other. `PresentRungSpecs` is the one table that pairs them, and the tests pin the pairing by
number (`10`, `24`, `87` for the formats; `1`, `12`, `0` for the colour spaces).

### scRGB is 1, not 10

The spike asked `CheckColorSpaceSupport(10)` and read the `0x0` as "scRGB is unsupported". Ten is
`DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P2020` — a video format that an RGB desktop chain answers
`0x0` to by construction. The real question was never asked.

Stage 1's constant is `1`, the ladder asks about `1`, and **whether a particular panel accepts it is
still unmeasured**. This machine's only adapter is WARP, which answers:

```
colour space  0 -> flags 0x01 (present)
colour space  1 -> flags 0x00 (not presentable)
colour space 12 -> flags 0x01 (present)
```

That is a statement about a software rasteriser, not about anyone's display. The command in section 6
is how the question gets answered on real hardware.

## 2. How a rung is gated

`Win32PresentLadder.Choose` takes the chain's three answers, the display's luminance, the path's SDR
white level, and a delegate that *tries* the rung's chain format:

- **Rung 1** needs `CheckColorSpaceSupport(1)` to say **present**. Nothing else.
- **Rung 2** needs colour space 12 present **and** a reported luminance **and** a reported SDR white
  level, because PQ is an absolute encoding: white has to be placed at its real nits, and the
  metadata block cannot be filled in from a number nobody reported.
- **Rungs 1 and 2 both need the display path to be in an HDR mode.** That is the one gate that is
  about the desktop rather than about the chain, and it was missing first: a path reporting colour
  space 0, 8 bits per colour, a 80-nit peak and a 1.00× white level is an SDR path with no headroom,
  and an F16 scRGB chain presented into it buys nothing and costs double the memory. Worse, the
  output may simply refuse the colour space — one of the panels here answered `SetColorSpace1`
  with success and kept reporting 0 — and a ladder that selected a rung on that answer had nothing
  to fall back to. HDR rungs are now gated on the **path** (`PathNotHdr`), and rung 3 is what an SDR
  path gets, with the reason printed.
- **Rung 1 also needs the path's SDR white level**, for the scale described in §3. It is not the same
  requirement as rung 2's: PQ needs the number to place white in an absolute encoding, scRGB needs it
  to convert working-space units into 80-nit units. Both drop the rung as `SdrWhiteUnknown` rather
  than invent a white point.
- **Rung 3** needs nothing. It is what an untagged `B8G8R8A8_UNORM` chain already is, and it is the
  rung every machine has. It is never gated — gating it would leave a window with no chain at all.

**Unknown is not presentable.** `ColorSpaceSupport` keeps "never asked" apart from "asked and
refused", and *both* drop the rung; a rung taken on an unknown answer is how content ends up
presented in a space the display does not understand, silently. A report says which of the two
happened.

**Each colour space is asked on the chain format its own rung presents in.** A colour space is only
presentable on a chain that can carry it: asked on the default 8-bit chain, colour space 1 answers
"not presentable" whatever the hardware is, and 12 can answer "present" on a format that cannot carry
it. The probe therefore resizes a chain into scRGB's `R16G16B16A16_FLOAT`, PQ's
`R10G10B10A2_UNORM` and sRGB's `B8G8R8A8_UNORM` in turn, asks on each, and assembles the decision from
those answers. The first version of this layer asked all three on whichever chain existed, which is a
question the feature does not ask and an answer that could never reach the float rung.

**And it is asked on a chain of its own, not on the window's.** A rung's support is a property of the
output, so the probe builds a throwaway 64×64 chain on the display's own origin, asks there, and
releases it; the visible chain is not touched until the decision is made and only if the decision
differs from what it already is. The first version probed by resizing the live chain into each rung's
format and then resized it a fourth time to land, which is three release-and-reallocate cycles of
three window-sized buffers to answer a question that has nothing to do with the window's size. That
is §10's defect.

**The format is probed, not assumed.** A flip chain's accepted formats are the driver's answer, not
the header's. A format the chain refuses is a rung whose colour space was therefore never asked, so it
is dropped as `SupportUnknown` with the `ResizeBuffers` `HRESULT` printed beside it — a refusal the
reader can see rather than a summary. `FormatRefused` remains for the measurement switch, which can ask
for a format the ladder did not choose.

Every rung passed over is recorded with a reason (`SupportUnknown`, `SupportRefused`,
`LuminanceUnknown`, `PathNotHdr`, `SdrWhiteUnknown`, `FormatRefused`, `Forced`), and that list is what
the diagnostic prints. The SDR fall-through is a decision with nothing in its reason, not an
exception.

## 3. What each rung's present looks like

| Rung | Back-buffer Skia colour type | Destination colour space | Paint filter |
|---|---|---|---|
| scRGB | `RgbaF16` | scRGB (linear, Rec.709 primaries) | the tone map in working-space multiples, **then** the scale into 80-nit units |
| HDR10 PQ | `Rgba1010102` | the working space itself | decode, the tone map, the 709 → 2020 matrix, **then** the ST 2084 encode |
| sRGB | `Bgra8888` | sRGB (`RGB_FULL_G22_NONE_P709`) | none — and nothing to convert |

The **destination colour space** in that table is not the chain's declared space — that is
`PresentRungSpecs`' and DXGI's business. It is what Skia is told the pixels it is handed into are in,
which decides which conversions Skia performs and which the filter must.

The source is the same on all three rungs, and that is the rule that decides the table: stage 2 made
what is presented a **half-float surface that keeps the SDR encoding** — `RgbaF16` tagged sRGB, values
encoded, above 1.0 allowed — so each rung has to say what its target is in, and either let Skia convert
into it or take the working surface's own codes and convert them itself.

- **sRGB** — the target is tagged with the space the pixels are already in, so Skia converts nothing.
  This is the rung that used to need a conversion and no longer does, and it is why the SDR present is
  bit-for-bit the present it always was.
- **scRGB** — the target is linear Rec.709, which is the working space's primaries with a linear
  transfer, so Skia's conversion is exactly the decode and there is no matrix. The colours that reach the
  filter are therefore **light**, and the filter only tone-maps and scales.
- **HDR10 PQ** — the target is tagged as the working space, which makes Skia's conversion an identity
  and hands the filter the working surface's encoded codes; the filter does the whole of it. Skia cannot
  do the absolute part for us: an `SKColorSpace` has no notion of nits, and left to itself Skia would
  encode against its own 203-nit reference and its own matrix. Tagging it PQ was tried and reverted for
  exactly that reason — the filter was then handed PQ codes it could not tone map.

**Skia applies a colour filter in the *destination's* colour space, after the source-to-destination
conversion.** That is the fact the whole table turns on, it was measured rather than assumed (one pixel
of known light through each rung, read back raw), and it is why the two HDR filters are written in
different units: scRGB's in light, PQ's in the working space's encoded codes.

### scRGB's 1.0 is 80 nits, and the working space's is not

In `RGB_FULL_G10_NONE_P709`, 1.0 means **80 cd/m²**. The working space means 1.0 = SDR white, and this
machine's `DISPLAY1` reports that as **204 nits**. Handing the chain a working-space 1.0 for white
therefore asks for 80 nits and gets 39 % of desktop white: dim, including pure white, which is the
number the user reported.

The scale is `sdrWhiteNits / 80` and it belongs **after** the tone map, never before: the shoulder is
defined in multiples of SDR white, so tone-mapping scaled values would put the knee in the wrong place.
With a 204-nit path the filter is therefore *tone map, then × 2.55*; with an 80-nit path it is
*tone map, then × 1.0*, which is why the display that reports an 80-nit peak is the control case rather
than another instance of the same thing.

PQ needs no such scale because PQ is absolute: its filter multiplies by the white level in nits and
encodes. scRGB is relative to a reference white that is not the desktop's, so it needs one and nobody
had asked. `TheScRgbRungScalesIntoTheChainsEightyNitWhite` pins 204 → 2.55 × and 80 → 1.0 × on a real
F16 target, and pins that the tone map's ceiling scales with it, so headroom above white survives the
conversion instead of being clamped by it.

### The 8-bit target: from this layer's bug to a straight copy

The first version of this table said "sRGB: none (untagged)" and gave the reason that an untagged
`Bgra8888` surface with no filter is what the tier presented with before the ladder existed. That was
true when the source was an sRGB-tagged 8-bit surface. Stage 2 replaced the source with a linear
working space, and the reason silently stopped being true: the reasoning was about the destination's
format and never re-asked what was arriving at it. The demo then rendered far too dark, in the
signature way — white correct, mid-tones collapsed, dark tones near-black — because linear 0.1877 was
stored as code 48 rather than 119 and linear 0.5 as 128 rather than 188.

That was fixed then by tagging the target sRGB and letting Skia do the linear-to-sRGB conversion. It is
fixed **now by there being no conversion at all**: the working surface that stage 2 ships is half-float
sRGB-encoded Rec.709 and `RGB_FULL_G22_NONE_P709` is sRGB Rec.709, so the target is tagged with the
space the pixels are already in and Skia's conversion is an identity. That is the whole of this layer's
"no behaviour change on the SDR rung" guarantee and it is now structural rather than arithmetic:
`TheSdrPresentPassesTheEncodingThroughUntouched` pins the codes (light 0.1877 → 119, 0.5 → 188, 1.0 →
255) against `Srgb.Encode` itself, so a rung that decoded and re-encoded would move them by a code or
two and a rung that decoded and stopped would put them 70 codes away.

The tone map still does not apply there, for the reason it never did — an 8-bit target has clipped at
white, so the shoulder has nowhere to act. The conversion and the curve are separate questions and this
rung answers them differently.

### The primaries matrix on the PQ rung, which the container change made necessary

Rec.2020 is the only RGB container DXGI offers for PQ, and the working space is Rec.709's. Writing PQ
codes from 709 light without a matrix would present every colour as a **Rec.2020** one — a more saturated
triangle than was painted — so the filter now carries the 709 → 2020 matrix in light, after the tone map
(the knee and ceiling are fitted in working-space multiples, and every row of the matrix sums to one, so
white is white on either side). `Win32PqEncode.To2020R/G/B` holds the coefficients once and the test
checks both that the shader contains those literals and that each row sums to one.

Under the linear container this matrix was not needed, because the working surface's primaries *were*
Rec.2020. It is a consequence of the container, not a defect found in it, and it is the kind of thing
that travels with the format: on the scRGB rung there is no matrix, because linear Rec.709 and the
working space share their primaries, and Skia's own conversion there is the decode and nothing else.

**A wrong matrix was written first, and Skia was the check.** The first version carried negative
coefficients, which no 709 → 2020 matrix can: Rec.709 lies *inside* Rec.2020. The corrected
coefficients are all positive and agree with Skia's own conversion to four decimal places.

`Win32PqEncode` is ST 2084 with the standard's own fractions (not their decimal expansions), and the
shader is generated from the same constants, so the C# curve and the SkSL cannot drift. Both shader
variants are compiled in a test, because a shader that fails to compile would otherwise show up only
as a frame with no conversion on it.

### The tone map's inertness, per rung

Stage 2's guarantee was that the operator is the identity below its knee and visually inert on an
8-bit present. That holds, and **what "inert" becomes on each rung is different, so here it is rung by
rung**:

- **sRGB (8-bit)** — unchanged from stage 2 in appearance, and it is now a *structural* claim rather
  than an arithmetic one: there is no filter and no conversion, because the target's space is the
  space the pixels are already in. The same test pins the codes, and the catalogued 77 pages agree with
  the SDR surface within two codes on sixteen chrome pixels (see "The catalogue" above). No filter is
  handed to the target at all, so the shoulder still has nowhere to act on a target that has clipped at
  white. The memory check from stage 2 stands: a maximised window reports the **same 263 MiB** of local
  adapter usage on stage 2 (`01a7f67`) and on this branch.
- **scRGB (float)** — the same operator, applied in linear light on a target that can carry it, so it
  is still the identity below the knee and every colour at or under SDR white passes through unchanged.
  What changes is above the knee, where the 8-bit chain clipped and this one shows the shoulder: inert
  for SDR content, deliberately visible for extended content. **Inertness here is Skia's conversion
  doing the decode and the filter doing nothing to a value under the knee** — the filter is a shader,
  so it is not literally absent even when the curve is, which is a cost the SDR rung does not pay.
- **HDR10 PQ** — nothing is inert in the sense of "unchanged codes", because every value is re-encoded,
  and the filter also crosses the primaries. What is inert is the *operator*: the curve is flat below
  its knee, so a pixel at 0.5× SDR white is still 0.5× SDR white in nits, and the encode is what turns
  that into a code. Above the knee it compresses instead of letting the panel clip. So on this rung
  "the tone map is the identity" means the light is unchanged and the codes are not — the two are
  different statements and only the first one is the guarantee.

## 4. HDR metadata

On the PQ rung the chain is handed a `DXGI_HDR_METADATA_HDR10` block (`IDXGISwapChain4::SetHDRMetaData`,
vtable slot 40):

- `MinMasteringLuminance` / `MaxMasteringLuminance` are the display's **own reported** minimum and
  peak, in nits, from stage 1's `DisplayCapabilities`.
- The primaries are Rec.2020's, because that is the container the chain presents in and therefore the
  space the content is described in.
- `MaxContentLightLevel` and `MaxFrameAverageLightLevel` are both the peak. Nothing here measures a
  frame average, and it does not need to: the tone map compresses the working surface *to* the peak,
  so the peak is an enforced upper bound rather than a statistic — the safe direction for a consumer
  of the block, which can only tone map slightly early, never clip.
- **A display that reported no luminance gets no block, and no PQ rung either.** The ladder drops the
  rung before this runs (`LuminanceUnknown`), so a fabricated MaxCLL/MaxFALL cannot be advertised.

## 5. Re-negotiation, and the settle window

The ladder runs again when the **output** can have changed under the window: a move to another monitor,
a display mode change (`WM_DISPLAYCHANGE`), a DPI change (`WM_DPICHANGED`). The tone map is refitted at
the same time, so its ceiling moves with the output — which is the point: the two HDR panels the
working-space decision was measured against report **390 nits (1.92×)** and **430 nits (2.12×)** and
disagree about where they clip, so a chain negotiated on one must not be carried silently to the other.

**A resize is not one of those moments, and that distinction was a defect.** A size change is
frequent, cheap and about the window; a rung is about the output. They shared one entry point, so every
`WM_SIZE` re-ran the ladder — which asks the output by building a throwaway chain — on top of the
reallocation it was going to do anyway. A size change now reallocates the chain **in the format it
already has** and decides nothing: no probe, no chain, no ladder. `ASizeChangeDecidesNothingAndCreatesNoChain`
sends a hundred size changes through `Resize` and asserts zero probes, zero ladder evaluations and zero
chain creations, so the two paths cannot silently re-merge.

**A second cost was hiding in the resize, and it was not the reallocation.** `WaitForPresentBuffers`
waited the full 1000 ms timeout whenever the frame-latency object was not signalled — and a window
that has not presented since its last resize never signals it, so *every* size change cost a second
at any size. It is now skipped when nothing has been presented since the last wait and bounded at
100 ms. Measured on this machine at 1024 × 600: **989.84 ms → 1.01 ms per size change**, and 4K
**1015.03 ms → 1.12 ms**. Measured over a hundred consecutive size changes: **0** chain creations,
**0** ladder evaluations, before and after the split being 1 and 1 per message. The reallocation this
section once blamed for a second costs **1.27 ms** at 4K in the 8-bit format; the second was the wait.

A move is detected by the monitor handle, not by the window rectangle: a window can be dragged across
the seam between two panels of the same resolution without the rectangle telling them apart. A drag
emits one move per step, so this comparison is the one thing on the move path, and it is a handle
compare — see §10 for what it cost when it was more than that.

`ResizeBuffers` carries the negotiated format, so a resize keeps the rung rather than reverting to the
default. That is pinned by a test that drives a real chain in all three formats through a resize, and
by `ASizeChangeDecidesNothingAndCreatesNoChain` asserting the format after a run of size changes.

**The `HRESULT` is not the answer.** `SetColorSpace1` succeeding means the chain accepted the
request; the display path flips the output's reported colour space asynchronously afterwards, which is
what the spike watched settle over 4 s and 30 samples. A rung is only called *settled* when a re-read
of the output descriptor agrees.

**But the thing it has to agree with is the path being in an HDR mode, not the chain's own colour
space.** The first version compared `GetDesc1().ColorSpace` to the colour space it had just set and
reported "colour space 1 expected, output still reports 12" on every working display. That is not a
divergence at all: `GetDesc1` describes the mode the *desktop path* is compositing in, `SetColorSpace1`
describes the chain being handed to the compositor, and an scRGB chain on a desktop in Windows' HDR
mode is colour space 1 going into a path reporting 12, with the compositor doing the PQ conversion for
scanout. The expectation is now `DisplayPath.IsHdr(pathColorSpace)` — the path is in PQ or HLG because
the desktop is in HDR — and the SDR rung expects nothing and closes on its first present without even
asking the output. Which field means what is worth stating once: **the chain's colour space is what we
asked for, the path's is what Windows is in, and only the second one can be observed.**

A window that closes without agreement is still **reported, not acted on**: `PresentSettle` records
the sample count and the last value, and the report prints them beside the rung, so a display that
never settles into HDR is visible as a fact rather than as a silent fallback.

**The window is a ceiling, not a dwell, and it was shaped wrong.** Asked why the watch takes four
seconds, the old code could not answer: it sampled on a 135 ms grid (the deadline divided by the
sample budget) and spent the whole budget before closing, so the number that appeared in the log was
the ceiling rather than anything measured. The first run this layer did printed *"output still reports
12 after 29 sample(s) in 4058 ms"* because the expectation was wrong; the first run with the path gate
printed *"in an HDR mode after 1 sample(s) in 141 ms"* — the answer was available immediately and 141 ms
were spent waiting for the next grid slot. It now works like this:

- **The rung's own gate is the window's first read.** The ladder had to read the display path anyway to
  decide whether an HDR rung was eligible, so that read is sample one. When the path already agrees —
  which is every case in the two runs on real hardware — the window closes there and nothing is
  watched, queried or scheduled again.
- **A disagreement opens a window sampled per present for 250 ms**, then every 500 ms. The transition
  it is watching is over within a frame or two once it starts.
- **It never delays a present.** Sampling happens after the frame is presented and only observes. A
  frame shown while the path is mid-switch is a frame the display handles; a frame withheld is a stall
  the user sees, which is a cost this layer has already paid twice.
- **The 4 s bound is the spike's observation with a job**: the display path settles within a few
  seconds of the desktop switching into HDR, and 4 s is what it watched. It exists to stop the code
  claiming *settled* while Windows is still switching, not to make anything wait.

`TheFirstReadSettlesTheWatchWhenThePathAlreadyAgrees` pins the case that runs on every HDR display, and
`AnOpenWindowSamplesEveryFrameAndThenBacksOff` pins the cadence and the ceiling.

This is not hypothetical on this machine: with the chain forced to scRGB, `CheckColorSpaceSupport(1)`
said *not presentable* and `SetColorSpace1(1)` still returned `S_OK`, and the output never agreed.
Both facts are printed.

## 6. The command

```
KolvirDemoApp.exe --present-ladder
```

Per monitor it creates a hidden window on that display, builds the Direct3D 12 device and chain the
toolkit would use there, and prints:

- the raw `CheckColorSpaceSupport` answer for colour spaces **0, 1 and 12**, each asked on the chain
  format its own rung presents in and labelled with that format, so a refusal about scRGB is a refusal
  on a float chain rather than on the 8-bit default;
- the display's reported colour space, bits per colour, luminance figures (and whether the full-frame
  figure carries any information), the path's SDR white level, and the peak in both white conventions;
- the rung chosen, with a reason for every rung dropped;
- the chain format **actually in use**, read back from DXGI's own description;
- the colour space set and the `HRESULT`, then the colour space the output reports afterwards over the
  settle window;
- the HDR metadata it handed over, if that rung was taken;
- the tone map ceiling and knee it fitted.

It needs a desktop but no debugger. On a machine with no hardware adapter it says so and suggests
`KOLVIR_D3D12_ALLOW_SOFTWARE=1` — which asks WARP, and whose answers say nothing about the display.

`Kolvir.Demo.App` is a `WinExe` on Windows, so it has no console of its own and the first version of
this command printed nothing at all when it was run from a shell. It now attaches to the console that
started it — or creates one when nothing did — rebinds standard output, and writes the same report to
`%LOCALAPPDATA%\Kolvir\present-ladder.txt`, printing that path last. A handle that is already there is
left alone, so `KolvirDemoApp.exe --present-ladder > report.txt` still redirects; the file is the copy
that can be sent back, which is the whole point of a command that answers a question about hardware
this machine cannot see.

## 7. The memory bill, per rung

`KOLVIR_PRESENT_CHAIN=8|10|16` forces the chain format so each rung's cost can be *measured* rather
than derived — a machine that answers only the SDR rung would otherwise never build a float or 10-bit
chain. It forces the chain, not the decision: the ladder still runs, its reasons are kept, and the
negotiation is labelled forced.

Measured with DXGI's own per-process figure (`IDXGIAdapter3::QueryVideoMemoryInfo`, local segment),
one window with a 3-buffer chain, plateau after the third present, in a fresh process per row.
**This machine's only adapter is WARP**, so these are software-rasteriser figures:

**These figures are unchanged by the container change, and by construction rather than by luck.** The
working surface is `RgbaF16` either way — the change was which colour space it is tagged with and what
the values mean, not what it costs — so every byte count below is the same number it was on the linear
container. The rows were measured before that change and are quoted as measured; the format is the only
thing they depend on.

| Size | 8-bit chain | 10-bit chain | F16 chain | 8 → 10 | 8 → F16 |
|---|---|---|---|---|---|
| 1024 × 600 | **39.3 MiB** | **46.3 MiB** | **53.3 MiB** | +7.0 | +14.0 |
| 1920 × 1080 | **56.0 MiB** | **79.7 MiB** | **103.5 MiB** | +23.7 | +47.5 |
| 3840 × 2160 | **223.2 MiB** | **318.2 MiB** | **413.0 MiB** | +95.0 | +189.8 |

The chain's own share, read before any frame (3 buffers × bytes-per-pixel × pixels):

| Size | 8-bit | 10-bit | F16 |
|---|---|---|---|
| 1024 × 600 | 7.1 MiB | 7.1 MiB | 14.1 MiB |
| 1920 × 1080 | 23.8 MiB | 23.8 MiB | 47.6 MiB |
| 3840 × 2160 | 95.1 MiB | 95.1 MiB | 189.9 MiB |

Three findings, stated as findings rather than folded into a model:

1. **The chain costs what the arithmetic says.** 3 × 4 bytes × pixels for the two 8-bit-per-channel
   formats, 3 × 8 for the float chain; measured within 0.2 MiB at every size. A 10-bit chain costs
   **nothing extra** over an 8-bit one — both are four bytes a pixel.
2. **Presenting an SDR window costs more than stage 2's arithmetic.** The 8-bit row measures 223.2 MiB
   at 4K against the 158.20 MiB of chain plus retained surface, and the missing ~65 MiB is present-path
   scratch Skia allocates on the first frame. It is not this layer's: the same window measures the
   same **263 MiB** on stage 2's commit and on this one.
3. **A non-SDR rung costs a second chain's worth at present time.** The 8 → 10 delta is exactly 3 × 4
   bytes × pixels and the 8 → F16 delta exactly 3 × 8 bytes × pixels — one extra buffer-sized resource
   per back buffer, allocated once each on first present and then resident (frame 1, 2 and 3 add one
   each; it does not grow after). A two-buffer chain allocates two, not three, so it scales with the
   buffer count. Re-tagging the present target (or leaving it untagged) changes nothing, so it is
   attached to the non-8888 colour type rather than to colour management. **Whether hardware does the
   same is unmeasured** — WARP is the only adapter here — and it is the largest single number in this
   table, so the per-window opt-in decision should be re-based on the 5090.

**What the ladder does not do.** There is no per-window opt-in API, no public switch to force a rung,
and nothing in this layer states what a real panel answers. A window on a display that offers nothing
above the SDR rung is unchanged, byte for byte.

## 8. Deliverable bytes

Features are measured on the **loose** row. `dev-docs/FEATURE-COST-POLICY.md` says so, and gives the
reason: the default publish embeds the Skia blob and that fixed cost swamps the contribution being
measured. The fixture is the policy's own — `Kolvir.Minimal`, one window and one label.

| Point | Commit | Loose, the policy row | vs `develop` | vs stage 2's base |
|---|---|---|---|---|
| `develop` | `cccf91d` | 3,927,040 | — | — |
| stage 1, capability query | `3d808e0` | 3,927,040 | **0** | — |
| stage 2, working surface | `01a7f67` | 3,945,472 | **+18,432** | — |
| stage 3, first commit | `04fcbb6` | 3,995,136 | **+68,096** | +49,664 |
| stage 3, mid-arc head | `a6ffde5` | 4,099,072 | **+172,032** | +153,600 |
| stage 2's base, extended container | `c06816f` | 3,958,784 | **+31,744** | — |
| **stage 3, pre-rebase head** | `d655b01` | **4,357,120** | — | +411,648 |
| stage 3, rebased | `8de2fb2` | 4,345,856 | — | +387,072 |
| **stage 3, diagnostics split out** | `06d32a2` | **4,121,088** | — | **+162,304** |

```
dotnet publish src/demo/Kolvir.Minimal -c Release -r win-x64 -p:PublishAot=true `
    -p:TrimmerSingleWarn=false -p:EmbedSkiaSharpNative=false
```

Two worktrees at equal path length (`C:\kv-base`, `C:\kv-head`), `git clean -xdf` before each, one
measurement per point, SDK 10.0.403 / ILCompiler 10.0.14. A loose `libSkiaSharp.dll` is present in every
publish directory, and its SHA-256 is the same in all of them
(`82F9B2EE2B2DC91F738AE4BAA54CD21FDD1181883C0FA207AB7066C708F07108`), so **none of the delta is native
payload**.

**The layer that ships costs 162,304 bytes on the policy row: 4.10 percent of the 3,958,784-byte base, and +194,048 against `develop` for the whole HDR feature.** The rows above it are what the tree measured before the diagnostic came out, and the difference between the last two is the point of §14: **224,768 of that 387,072 was the report, the bench, the resize trace and the colour probe**, which are no longer in the image at all.

**The middle rows are kept and are superseded, because the fixture reaches more of this layer than it
did.** The +103,936 endpoint row was measured before the diagnostic console, the colour report, the
bench and the demo pages arrived; each of those made more of the ladder reachable from a window that
only creates one, and the pre-rebase head measures 4,357,120 - not 4,099,072. Each row is what the tree
measured on the day, and the two at the bottom are the ones to quote.

**The rebase and the deletions took 11,264 bytes off it.** The pre-rebase head `d655b01` measures
4,357,120 and this head measures 4,345,856, on bases 13,312 apart in the other direction. That is the
one-pixel image route's shader cache, its per-draw conversion, the separate text pass and the gradient
expansion, and it is small because AOT trims what a fixture never calls: the machinery was reachable,
so it was in the image, and it is not any more.

**Where the layer's own bytes are, in one line.** About 3,400 lines of new C# in the shipping assemblies —
the ladder and its refusals, the per-format probe, the settle watch, the conversions, the metadata, the
`PresentState` snapshot and the observe seam — all reachable from any window that creates a chain, which is
what makes this layer's cost behave the opposite way to stage 1's. Stage 1 costs **0 bytes** because the
capability query is only reachable when something asks it a question (`TrimMode=full` removes it from an
application that never does); this layer is asked a question by every window's creation, so it is in the
image. The other ~1,900 lines are the diagnostic, and they are in an assembly §14 says nothing that ships
can reach.

**The endpoint was configuration-independent when the layer was 68,096 bytes, and an intermediate delta was
not.** That was measured on the loose and embedded rows together and is kept as the record of that arc:
`develop` to that head was 68,096 bytes on both rows, and the two stages split +18,944 / +49,152 embedded
against +18,432 / +49,664 loose — one 512-byte `FileAlignment` step, which is the padding boundary landing
in a different place rather than either stage's work differing. The rows measured this round are loose only,
because the policy's row is the loose one.
endpoint does not move, so the per-stage figures are the padding boundary landing in a different place
rather than either layer's work differing. Stage 2 measured which way it moved
(`WORKING-COLOR-SPACE.md` §6), and it is one section and nothing else: `.text` grows 9,728 bytes,
`.pdata` 512 and `.data` 2,048, identically in both rows, while `.rdata` trailing padding goes 54 → 6
on the loose row — a shrink of 48 — against 54 → 390 on the embedded row, a growth of 336. Every byte
of the difference between the two rows is rounding in `.rdata`.

**The shipping shape was checked when the layer was 68,096 bytes and has not been re-measured since;
the loose row is the policy row and the one to quote.** Earlier in this arc the default publish —
`EmbedSkiaSharpNative` unset, so the native is embedded and no loose `libSkiaSharp.dll` is emitted —
measured 9,383,936 on `develop` and 9,452,032 on that head: the same delta as the loose row, in a larger
denominator. The embedded `Kolvir.Native.libSkiaSharp.dll.gz` was byte-identical in all four rows
(`E4B7D7122C0D4E69831885AEA149472242E298E689095149AE80A41F198F2594`), so none of it was native payload.
The loose row's `libSkiaSharp.dll` is identical across this round's three points as well.

The publish is clean: `-p:TrimmerSingleWarn=false` printed no IL2xxx or IL3xxx diagnostic for this
fixture at any of the points measured, and no warning of any other kind.

**The policy's recorded fixture baseline is materially lower, and that difference is not this layer's.**
`FEATURE-COST-POLICY.md`'s table records 3,070,976 for the same fixture where `develop` measures
3,927,040. The 856,064 bytes divide exactly into 478,720 of code — the 504 commits from the layout
import `182fd8e`, 2026-11-14, to `cccf91d`, which is where the D3D12 interop, the capability query, the
working surface and the demo app all arrive (`182fd8e`'s Win32 backend has 23 files and no D3D12 file
at all) — and 377,344 that does not reproduce: publishing `182fd8e` itself by this method measures
3,448,320 against the 3,070,976 recorded for it. The most plausible reading of that 377,344 is a
toolchain older than the layout import, since the tree the figure describes is not in this history and
only one SDK band is installed on the machine that could test it; **that is unproven**. It is not a
defect, it is not explained, and it cannot affect a delta taken on one baseline: every row above shares
one method, reproduces to the byte, and is internally consistent with the rows measured beside it.

The fixture table carries no SDK pin of its own — the SDK 10.0.403 / ILCompiler 10.0.14 pin in
`FEATURE-COST-POLICY.md` belongs to the drag-and-drop paragraph below that table — so the recorded
3,070,976 is not attributable to the toolchain these rows were measured on. The rows above carry their
own pin for exactly that reason.

### Where the +103,936 went, and why it is superseded

This subsection is the arc as it was measured **before** the diagnostic console, the colour report, the
bench and the demo's present page arrived. Its table is kept because its finding — that strings are not
the cost, and that `PresentState` is the largest per line of code — is still the right reading of that
window. Its *endpoint*, 4,099,072, is not the endpoint of the layer that ships: see the table in the
previous subsection for that. Measured the same way, one publish per commit, same worktree and command,
`git clean -xdf` before each:

| Commit | What it added | Loose | Delta |
|---|---|---|---|
| `04fcbb6` | stage 3 as first measured | 3,995,136 | — |
| `f2ce12c` | the sRGB tag for the 8-bit target, the console, the interop constants, the per-format probe | 4,082,176 | **+87,040** |
| `eba4fa9` | the scRGB scale, the path gate, the settle rewrite, the move gate | 4,086,272 | **+4,096** |
| `fef8bda` | the frame rule, the resize split, the bounded wait, the refusal text | 4,089,344 | **+3,072** |
| `a6ffde5` | `PresentState` and the equality a refresh relies on | 4,099,072 | **+9,728** |

The four deltas sum to 103,936 exactly. **Strings are not the cost**: the commit that carries every new
refusal sentence, the resize and upgrade log lines and the settle descriptions is **3,072 bytes** for
all of it. `PresentState` is the largest per line of code — a public record with compiler-generated
`Equals`, `GetHashCode` and `ToString`, `init` accessors, and the surface's snapshot builder — and it is
the one to look at first if a saving is ever wanted; nothing was shrunk for this measurement.

**The +87,040 window is five commits, not one, and that is the first thing to get right.** `04fcbb6` is
the pre-rebase hash of `bdf19eb`, so the window spans the sRGB tag fix for the 8-bit target (the
user-visible gamma bug), the diagnostic console attachment, the interop constant sweep and the
per-format probe — plus two documentation commits that add nothing to the image.

**The map file answers it.** `-p:IlcGenerateMapFile=true` at both ends, the same worktree and command,
diffing the two `Kolvir.Minimal.map.xml` files by symbol:

| Where | Bytes |
|---|---|
| the long tail: about 420 symbols, none over 520 bytes | **+47,024** |
| `__generic_methods_hashtable` — the runtime table of generic method instantiations | **+13,284** |
| external native references — new P/Invokes, mostly the console attachment and the pacing object | **+5,488** |
| `PresentRungAnswer` and `PresentSpaceAnswer`: the two records, their `PrintMembers`/`ToString`, and the `List<T>` and enumerator instantiations over them | **+5,353** |
| the frozen segment and statics — every new string literal lands here | **+2,800** |
| probe code — `Sample`, `AnswerFor`, `AskAll`, `SupportFrom` | **+2,445** |
| the generic types table, metadata, the statics table, interface dispatch and `PresentChainFormat` uses | **+5,112** |

The map totals +81,506 against the executable's +87,040; the difference is container and section
alignment, which the map does not describe.

**Nothing pathological turned up, and the question closes here.** No single symbol accounts for more
than 0.6 % of the delta. The largest is the runtime generic-methods table at 13 KB, which is
bookkeeping for generic instantiations rather than code anyone wrote; the largest single method is
`Win32PresentProbe.Sample` at 700 bytes. The long tail is mostly `EqualityComparer<T>` and
`ObjectEqualityComparer<T>` EETypes at 112 bytes each — dozens of them, over framework types such as
`CultureInfo`, `CalendarData`, `Attribute`, `Delegate` and `WeakReference` — the signature of a
type-keyed lookup becoming reachable somewhere in that window rather than of anything deliberately
introduced. That is ordinary AOT overhead for a feature this size, and 2.2 % of a minimal image for a
present path that now works on hardware is not a problem to solve.

If a diet were ever wanted, the candidates are the two answer records' generated `PrintMembers` and
`ToString` (only a diagnostic prints them) and the `List<T>` and enumerator instantiations over them —
a few kilobytes, not tens, and not worth doing for correctness or clarity. Nothing was removed.

**The removal test proved nothing, and that is worth writing down.** Three targeted removals at
`f2ce12c` each changed the image by exactly **0 bytes**: gutting the body of `SampleOutput` (no
throwaway window, chain, resizes or monitor query), restoring the frame-latency flag that disables
pacing, and restoring the wrong `IID_IDXGIOutput6`. Each removed a *path* and none removed a *byte*,
which looks contradictory until the window is counted correctly: the 87 KB arrives from five commits,
so removing pieces of two of them could not show up. A neat zero is not evidence of absence; it is
evidence that the experiment was aimed at the wrong window.

The sentence worth keeping is this one: that window costs **13 KB of generic-method table, 5 KB of
native references, 5 KB of two records, 3 KB of strings and statics, 2.5 KB of probe code and 47 KB of
long tail** — and it is not the throwaway probe, not pacing and not the IID. Three targeted removals at `f2ce12c` each
changed the image by **0 bytes**: gutting `SampleOutput`'s body (the throwaway window and chain), putting
back the wrong frame-latency flag so pacing is never enabled, and putting back the wrong
`IID_IDXGIOutput6`. So the figure is not the throwaway probe, not the pacing path and not the corrected
IID; it is the rest of what those two commits added — new types, the per-rung sampling and the decision
built from it — and attributing it further needs a NativeAOT map file rather than more removals. It is
recorded as unattributed rather than guessed at.

`1d6ff73`, the commit that first pinned the interop constants, does not build on its own: its
`Win32PresentProbe` constructor call is out of step with the type until the next commit. Nothing ships
from it, but a bisect that lands there fails, which is worth knowing and was not fixed here.

## 9. Three constants were wrong, and now none can be

The interop in `Win32D3D12Interop.cs` hard-codes what the SDK headers define: interface identifiers,
formats, colour spaces, swap-chain flags and `HRESULT`s. Three of them were wrong, none failed a build,
and none failed a test - which is why `Win32D3D12ConstantTests` now pins every one of them against the
header's own literal, by name, with the value written out again.

1. **`IID_IDXGIOutput6` was `4b21` where the header says `4b84`.** Every `QueryInterface` for it
   returned `E_NOINTERFACE`, so `GetDesc1` was never reached, no display reported a luminance, the PQ
   rung was dropped on every machine - and the whole HDR half of the feature did nothing on hardware
   that reports 390 and 430 nits. The SDR white levels were right the whole time, which is what
   isolated the failure to the DXGI half of the capability query.
2. **`DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT` was `0x100` where the header says `64`.**
   `0x100` is `DXGI_SWAP_CHAIN_FLAG_FULLSCREEN_VIDEO`, so every chain creation carrying it was refused,
   the surface's fallback created a chain without it, and the waitable object the tier asks for was
   never created. Turning it on exposed the second half: `ResizeBuffers` has to be given the flags the
   chain was created with or DXGI answers `E_INVALIDARG`, and a paced chain keeps the buffer it last
   presented until it signals, so the resize also waits for that signal now. This one predates this
   layer.
3. **`DXGI_HDR_METADATA_TYPE_HDR10` was `0` where the header says `1`.** `0` is
   `DXGI_HDR_METADATA_TYPE_NONE`, so the PQ rung asked the chain to set no metadata at all and the
   block was refused, silently, on the one rung that has metadata to set.

The same sweep turned up a zero-peak hole in the ladder: a display that answers `0 - 0` nits (a
software rasteriser does) was taken as having reported a peak, so PQ could be chosen with a zero-nit
ceiling and `MaxCLL`/`MaxFALL` of 0. A peak of zero is now treated as nobody having reported one.
## 10. A drag between displays hung the window, and what it cost

Dragging the window from one display to the other froze it for close to a second. Every cost in the
path was on the input thread, and they were additive:

1. `RenegotiateOutput` drained the GPU (`Submit(synchronous: true)`), dropped the retained buffer and
   purged Skia's cache before it knew whether anything would change.
2. It then ran the ladder by **resizing the live chain into each rung's format** — three
   release-and-reallocate cycles of three window-sized buffers — and resized a fourth time to land.
3. It ran the settle watch, 29 samples across 4,058 ms, which at the time blocked.
4. It ran from `WM_MOVE`, which during a drag means hundreds of times.
5. And underneath all of it, `WaitForPresentBuffers` waited its full 1000 ms timeout on a chain that
   had not presented since the last resize — the same second described in §5, which stayed in the
   resize path after this one was fixed and was found by the user's next report.

The rules the path now follows, and the reason for each:

- **Never probe the live chain.** Support is a property of the output, so the rungs are asked on one
  throwaway 64×64 chain, built on that display's origin, reshaped into each rung's format and released
  immediately. The visible chain is left alone until the decision is known, and is only resized when
  the decision differs from what it already holds (`Win32PresentProbe.Holds`) — once, not four times.
- **Only renegotiate when the monitor actually changes.** `Win32PresentMoveGate` compares monitor
  handles and counts the changes. A drag within one display asks for nothing.
- **Never do the work on the input path.** A change of monitor sets a 120 ms timer instead of doing
  the work; repeated moves reset it, so a drag across the seam produces one negotiation once the
  pointer stops. `WM_DISPLAYCHANGE` and `WM_DPICHANGED` post the same way.
- **The settle watch never blocks, and usually does not exist.** The rung's own gate is the window's
  first read, so a path that already agrees closes it there (§5). It never delays a present and never
  gates a frame.

Measured on this machine (Microsoft Basic Render Driver, 3840×2160 — a software rasteriser, and not
evidence about hardware):

| | before | after |
|---|---|---|
| one renegotiation, decision unchanged | 1009.48 ms | **4.53 ms** |
| negotiations a cross-seam drag triggers | one per move | **1** |
| where it runs | inside `WM_MOVE` | 120 ms after the moves stop |
| resizes of the window's chain to decide | 3, plus 1 to land | **0** |
| throwaway chains per negotiation | 3 (one per rung) | **1** |
| one size change, 1024 × 600 | 989.84 ms | **1.01 ms** |
| one size change, 3840 × 2160 | 1015.03 ms | **1.12 ms** |
| chain creations during 100 size changes | 100 | **0** |
| ladder evaluations during those 100 | 100 | **0** |

`ARenegotiationIsCheapEnoughForADrag` measures the first figure and fails above 100 ms;
`ASizeChangeDecidesNothingAndCreatesNoChain` measures the size rows and counts the probes, the ladder
evaluations and the chains.

**One claim in the first version of this section was wrong and is corrected here.** It said a genuine
4K reallocation still cost about a second, and that the second was the allocation. It was not: it was
`WaitForPresentBuffers` timing out (§5). With that fixed, the reallocation at 4K in the 8-bit format
costs **1.27 ms** on this machine, and removing `Submit(synchronous: true)` or `PurgeResources` from
the drain had moved the old figure by under 2 % because the time was being spent in the wait, not in
the drain. No part of the resize path is expensive now; the part that was expensive was never the GPU.

## 11. What the hardware answered

The run on the RTX 5090 with the QD-OLED G8 and the second HDR panel answered the question the spike
opened with, and it is the first time any of this has been true on real hardware.

| Display | Rung | Chain | scRGB scale | Tone-map ceiling | Knee | Settle |
|---|---|---|---|---|---|---|
| `DISPLAY3` | **1 scRGB** | `R16G16B16A16_FLOAT`, colour space 1 | **2.35×** (188/80) | 2.29× | 1.14× | HDR path after 1 sample in 141 ms |
| `DISPLAY1` | **1 scRGB** | `R16G16B16A16_FLOAT`, colour space 1 | **2.55×** (204/80) | 1.91× | 1.00× | HDR path after 1 sample in 147 ms |
| `DISPLAY2` | 3 sRGB | `B8G8R8A8_UNORM`, colour space 0 | 1.00× | identity | — | nothing waited on |

- **Rung 1 is reachable on both HDR panels.** scRGB is real on this hardware, on an F16 chain, and it
  is the first rung the ladder takes there — which is the finding the whole spike existed to produce.
- **The scales are the two paths' own white levels over 80**: 204/80 and 188/80. The numbers come from
  the same capability query the ladder gates on, so a display that reports a different white level gets
  a different scale with no code change.
- **The settle window closed on its first read on both**, in under 150 ms of wall time — and with the
  redesign in §5 that first read is the gate's own, so it now costs nothing at all.
- **`DISPLAY2` is the SDR case working as intended**: colour space 0, 8 bits, a 1.00× white level and
  no headroom, so it takes rung 3 with `PathNotHdr` printed against both HDR rungs.

### The refusal text was wrong on that very display

`DISPLAY2`'s report read `dropped scRGB (a measurement switch asked for another rung)` — on a display
nothing had forced. `PresentRefusal.PathNotHdr` had been added to the enum and never given a case in
the describer, whose wildcard arm said "a measurement switch asked for another rung". The gate was
right and the sentence was wrong, and the sentence is what a reader believes. `Forced` now has its own
arm, `PathNotHdr` has its own text, and the wildcard renders `unclassified refusal (<member>)` so the
next unhandled member is visible instead of plausible. `EveryRefusalDescribesItselfDistinctly` walks
the whole enum and asserts each member describes itself, that no two read alike, and that neither arm
is reachable by accident.

## 12. The page that shows it

`KolvirDemoApp` has a page for this: **HDR present path**, page id `hdr-present-path`, last in the
navigation list. It exists because a log is not a display: the numbers say what the path decided, and
the page puts that beside patches whose only purpose is to be looked at.

**Every figure on it comes from the present path's own state.** The page reads
`Window.Backend.PresentState` — the public snapshot the surface refreshes when it negotiates, settles
or changes — and never runs a capability query of its own. That distinction is the point of the page:
one that re-derived the answers could disagree with what is on screen, and it would then be misleading
exactly the person using it to check the renderer.

The record lives in `src/core/Kolvir/Graphics/PresentState.cs`, beside `DisplayCapabilities`, for the
same reason that one does: a Win32-only type would make the verification surface Windows-only. It
carries the rung and whether it is the one asked for or a fallback, the chain format DXGI holds, the
colour space set and the colour space the path reports, the luminance figures and SDR white, the tone
map's ceiling and knee or the identity with its reason, the scRGB scale and the white it came from, the
settle state and how long it took, and whether a change is queued — which is the state §0's rule
creates and is worth showing rather than inferring.

It is a **cached value with a value-equality**, which is what lets the page re-read it on a 200 ms tick
while costing nothing: an unchanged snapshot compares equal and no label is touched, and answering the
getter never enumerates an adapter, queries an output or touches a chain. The labels are:

| Label | What it says |
|---|---|
| Rung | the rung in force, and whether it is the one asked for or a fallback with a dropped rung above it |
| Chain | the format DXGI holds |
| Colour space | what was set beside what the display path reports — two different quantities, as §5 says |
| Display | peak, minimum and SDR white in nits, and headroom as a multiple of SDR white |
| Tone map | ceiling and knee, or "identity" with the reason the ceiling is unknown |
| scRGB scale | the factor and the white it came from, such as `2.55× — 204 nits over scRGB's 80-nit white` |
| Settle | settled after n milliseconds, pending after n, or diverged and reported rather than acted on |
| Last change | what changed and why: a monitor move, a display change, a DPI change |
| Upgrade | pending — frames are still going out on the previous chain — or none |

The visual half is drawn in multiples of SDR white — written into the working surface through
`Srgb.Encode`, because that surface holds sRGB-encoded values and above 1.0 is allowed:

- **Five patches at 0.5×, 1×, 1.5×, 2× and 2.5× SDR white**, each labelled. On a correct HDR path the
  ones above 1× are distinguishable; on a clipping present they merge into one white; on a path scaled
  wrongly they are all too dark. That row is what the 80-nit scRGB bug would have shown on sight.
- **A band from 0 to 2.5× across**, so the tone map's knee and the panel's own bend appear as a contour
  rather than as a number.
- **Small text on mid-grey**, because a path that is right in luminance and wrong in colour management
  shows up as text that is hard to read before it shows up anywhere else.
- **A plain white patch**, because "white is white" was the symptom the user spotted first, twice.

The band is drawn as columns rather than with `SKShader.CreateLinearGradient`, whose stops are 8-bit: a
gradient that goes above white cannot be described by 8-bit stops. The chart's own test reads the surface
back, decodes it, and asserts the patches are the multiples they claim — which is what catches a chart
that writes light into a surface that holds codes, and is the one thing the container change broke first.

On the headless render this page reports every row as "not reported" — there is no window and no
accelerated tier behind the image — which is the `PresentState.Unknown` path behaving as it should.

## 13. The resize trace, and how to send one back

The resize cost cannot be measured from here. This machine is Microsoft Basic Render Driver: it rebuilds
a 4K chain in about a millisecond, it cannot create an F16 flip chain at all, and its waitable object is
answered by a CPU rasteriser. The reader's machine waits on a real driver and allocates a real half-float
surface, so the tier records its own numbers instead of being asked to guess them.

```
dotnet build src\demo\Kolvir.Demo.App\Kolvir.Demo.App.csproj -c Release
src\demo\Kolvir.Demo.App\bin\Release\net10.0-windows\KolvirDemoApp.exe --resize-report
```

Resize the window the way it feels wrong — drag an edge for a second or two, drag it between the two
panels, maximise and restore — then close the window. The report is printed and written to
`%LOCALAPPDATA%\Kolvir\resize.txt`; send that file back.

**The trace is opt-in, and `--resize-report` is the switch.** It was always-on for one round, on the
argument that a report needing a flag is missing exactly when someone needs it. That argument was wrong
about what it bought: recording every rebuild, printing a line at start-up and writing a file on every
close is a diagnostic running in every ordinary session, paid for by every launch rather than by the run
that was asked to report. With the switch, the absence of a file means "the switch was not passed"
instead of a half-empty file that reads as a crash; without it the demo records nothing, prints nothing
and writes no file. The trace lives in `Kolvir.Backend.Win32.HdrDiagnostics` (§14), so the demo is the
one application that can turn it on and no other application carries it at all.

One line per chain rebuild, with the steps separated, because they fail on different hardware for
different reasons:

- **folded** — how many size messages were coalesced into this one rebuild. A drag should produce a
  handful of rebuilds with a large number on each, not one rebuild per message.
- **wait** — milliseconds spent waiting for a paced frame before reallocating. This is the number the
  reader's report should settle: it should be at most 2, and it is zero while a resize is settling.
- **realloc** — `ResizeBuffers` itself, which is cheap on WARP and not necessarily cheap on a driver
  that has to retire three 4K half-float buffers.
- **retained** — the retained surface rebuild, which at 4K in F16 is a 66 MB allocation.
- **present(worst)** — the present that followed the rebuild, and the worst present since the previous
  rebuild.

The summary line under the table gives the median and worst of each and the total number of size messages
that were folded. The trace costs two performance-counter reads per rebuild in the demo, and **nothing at
all in any application that does not reference `Kolvir.Backend.Win32.HdrDiagnostics`** — there the observation slot is null
and each call site is one null check.

**What to suspect before reading it.** Correcting `DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT`
from `0x100` to `64` enabled pacing on this tier for the first time — before that the flag was refused,
the chain was created unpaced and no waitable object existed, so nothing ever waited on anything. If the
report shows the wait dominating, that is the finding: pacing arrived with this layer and the tier had
never been written to accommodate it, and the fix is to bound the wait and let frames be late, which is
what §0 now requires.
## 14. A diagnostic never ships; the feature ships only when asked for

Two rulings produced this section, and they are the same rule applied to two different things.

The first, in the reader's words: *"We definitely shouldn't be shipping a diagnostic as part of production
Kolvir. And especially not one that adds 387K to the deliverable."* The second, relaxing the mechanism rather
than the goal: *"It doesn't have to be a separate assembly, it can live in core and the main backends; but it
needs to be able to be trimmed away when it isn't opted-into during startup."*

**The rule: a diagnostic never ships, and neither does a feature nobody asked for.** If a number is worth
printing it is worth an assembly that production does not reference. If a path is worth having it is worth a
switch whose default is off and whose opt-in is one line the application writes.

### What the diagnostic split answered, and what it could not

`Kolvir.Backend.Win32.HdrDiagnostics` is referenced by the demo and by the tests and by nothing else, so NativeAOT drops it
whole: an unreferenced assembly costs exactly zero in `Kolvir.Minimal` with no build matrix, and the code
keeps compiling and being tested. The seam is one internal interface (`IWin32PresentObserver`) and one null
static slot (`Win32PresentObservers.Current`), every call site is a null-conditional call, and it is a friend
assembly so **nothing had to become public**. That removed 224,768 bytes.

**It is not allowed to look like a product, either.** The reader's second ruling was about the assembly, not
the bytes: an instrument filed under `src/backends/` with an assembly called `Kolvir.Diagnostics` reads like
a library that ships. So it lives in `src/backends-diagnostics/`, the name says Win32 and says HDR, and the
project sets `IsPackable=false`. That last one is not belt-and-braces: the packaging job enumerates
`src/backends/*/*.csproj`, so before the move it would have been **packed and published** like a shippable
library - and it was the only non-product project in the repository without the flag. Verified rather than
asserted: `-getProperty:IsPackable` returns `false`, and `dotnet pack` on the project exits successfully and
produces no `.nupkg` anywhere in the tree.

It could not answer the second ruling, because the rest of the layer is not a diagnostic. The ladder's
decision, `CheckColorSpaceSupport` on each rung's own format, the settle watch, `Win32PresentConversion`,
`PresentState`, `HdrPreference` and the working-surface resolution are all function: without them there is no
HDR at all. Splitting them into an assembly would have been a second copy of the same trick applied to code
the demo genuinely links.

### Why a switch, and why not the extraction

The alternative was to hollow `Win32D3D12Surface` out: move its HDR fields into a holder object, reach that
holder through an abstract seam, and make the only site that names the implementation a registration call
nobody in the library makes. That is roughly six hundred lines across the tier's create, present and resize
paths - **and this present path has produced a hardware defect every round this season**. Rewriting it while
it is still unverified on the 5090 is the wrong trade, and it turned out to be unnecessary.

**Folding is not restructuring.** `[FeatureSwitchDefinition("Kolvir.Hdr")]` on
`KolvirHdrFeature.IsEnabled` lets the trimmer substitute the property to a constant, delete the branches it
guards, and then delete any field whose every read and write was inside one of those branches.
`Win32D3D12Surface` keeps its fields, its methods, its call graph, `Reallocate` and `Present` included; it
loses the HDR halves of them and nothing else moves.

The switch is declared once, in `src/core/Kolvir/Graphics/KolvirHdrFeature.cs`, in the one shape the trimmer
recognises:

```csharp
[FeatureSwitchDefinition("Kolvir.Hdr")]
internal static bool IsEnabled =>
    AppContext.TryGetSwitch("Kolvir.Hdr", out bool enabled) && enabled;
```

Both halves of that are load-bearing. Moving the name into a constant, or wrapping the `TryGetSwitch` call,
leaves code that compiles, runs and reports the right answer while the trimmer stops folding - which is why
`TheSwitchIsDeclaredInTheShapeTheTrimmerRecognises` reads the attribute rather than trusting the behaviour.

### Where the default lives, and why it is not opt-out

The reader's objection to a feature switch was that it reads as opt-*out*: an application would have to
proactively ask to be trimmed. It does not, because the false default ships in **Kolvir's own build assets**
(`buildTransitive/Kolvir.targets`), which every referencing project inherits:

```xml
<KolvirHdr Condition="'$(KolvirHdr)' == ''">false</KolvirHdr>
<RuntimeHostConfigurationOption Include="Kolvir.Hdr" Value="$(KolvirHdr)" Trim="true" />
```

An application that does nothing publishes the stripped image and pays nothing. HDR costs one property:

```xml
<KolvirHdr>true</KolvirHdr>
```

The declaration is skipped when the application has already written its own `RuntimeHostConfigurationOption`
for the same name, so setting the property and writing the item cannot collide into a duplicate key in
`runtimeconfig.json`. This is the rule `ApplicationOptions.FontFamily` already states: a default the library
can choose for everybody belongs in the library's build assets, and the opt-in belongs to the application.

### What the switch means, stated plainly

- **The gate is publish-time.** With the switch off the value is a constant, so `AppContext.TryGetSwitch`
  cannot turn it on at run time and a deferred `Enable()` is not a viable opt-in. That is the trade, and it
  is why the opt-in is a project property rather than a line in `Main`. It is the one thing a reader will
  assume wrongly if it is not said.
- **The runtime preference is separate and intact.** `HdrPreference` still decides, per window, whether a
  window that *has* the code uses `Auto` or `SdrOnly`. The build switch decides whether the code exists; the
  preference decides whether a given window uses it. Two questions, two answers, and conflating them would
  bite the first time an application built the path in and then did not want it on one monitor.
- **Compile-time presence is unaffected.** An application that leaves the switch off still compiles against
  the same public API and still sets `HdrPreference`; `TrySwitchHdrPreference` reports why it cannot take
  effect rather than pretending it did. Only the published image differs.
- **The demo opts in and `Kolvir.Minimal` does not**, and both are guarded by tests, because the demo is
  where the diagnostic commands live and the fixture is the number every feature is measured against.

### What it measured

Same method as every row in this document: `Kolvir.Minimal`, loose policy row, `dotnet publish -c Release -r
win-x64 -p:EmbedSkiaSharpNative=false`, build roots of equal path length, `git clean -xdf` before each,
SDK 10.0.403 / ILCompiler 10.0.14, `.pdb` excluded. `develop` was republished first as the method's own check
and reproduced its recorded figure exactly.

| Point | Commit | Loose | vs its base |
|---|---|---|---|
| `develop` | `cccf91d` | 3,927,040 | - |
| stage 2's base, extended sRGB container | `c06816f` | 3,958,784 | - |
| stage 3, diagnostic inside the backend | `8de2fb2` | 4,345,856 | +387,072 |
| stage 3, diagnostic split out | `06d32a2` | 4,121,088 | +162,304 |
| **stage 3 with the switch, `Kolvir.Hdr` off** | `3eaf157` | **3,965,440** | **+6,656 (0.17 %)** |
| stage 3 with the switch, `Kolvir.Hdr` on | `3eaf157` | 4,121,088 | +162,304 |
| **removed by the switch** | | **155,648** | |

`libSkiaSharp.dll` is SHA-256 `82F9B2EE2B2DC91F738AE4BAA54CD21FDD1181883C0FA207AB7066C708F07108`,
12,903,776 bytes, byte-identical in every row.

**The coordinator's target of "within a few KB of `develop`'s 3,927,040" cannot be met, and the reason is not
this layer.** Stage 2's container - the half-float sRGB surface the extended range needs - costs **31,744
bytes on its own**, before the ladder exists. A gate that removed *every* byte of stage 3 still lands on
3,958,784. The correct target is the base, and the switch meets it: **+6,656 over `c06816f`**, which is
**+38,400 over `develop`** in total for stages 2 and 3 together.

**The switch costs the HDR application nothing.** With `Kolvir.Hdr` on, the image is 4,121,088 - the same
byte as before the switch existed. The property folds to `true`, the branches become unconditional, and the
gate disappears; the only residues are the property type itself and the PE padding it lands in.

### What refused to fold, symbol by symbol

The claimed ceiling for any gate was ~106 KB, measured by differencing `IlcGenerateMapFile` output at head
and at base in the previous round. The switch went well past the executable's 162,304-byte delta because
that delta also carried metadata, strings and padding. The residue is published properly: base map against
switch-off map, by symbol name.

| | Symbols | Bytes |
|---|---|---|
| present only in the switch-off image | 219 | 6,162 |
| present only in the base | 191 | 5,239 |
| **net** | **28** | **923** |

The executable grew 6,656 bytes against a 923-byte symbol residue, so **5,733 bytes are metadata, string
data and PE alignment** - consistent with every earlier row, where the executable delta has run roughly five
times the symbol delta.

The 219 new symbols are not ladder code. They are the *shapes that are still named*:

- **vtable and boxed-type entries** for value types that outlive the gate - `PresentNegotiation`,
  `PresentChainFormat`, `PresentRung`, `PresentRungSpec`, `PresentRejection`, `PresentRefusal`,
  `PresentSettleState`, `HdrPreference`, `DisplayColorSpace`. Each is a field initialiser in
  `Win32D3D12Surface`'s constructor (`_present`, `_chainFormat`, `_presentState`, `_capabilities`) or a
  public API type on `IWindowBackend`. A constructor that writes a field is a use the trimmer cannot delete,
  and removing the initialisers would change the surface's shape - which is exactly what this route exists to
  avoid.
- **`PresentState.PrintMembers`**, the record's generated member, kept because `PresentState.Unknown` is still
  assigned in `RebuildPresentState`'s gated prologue.
- **~640 bytes of framework**, mostly the `Linq` `Any` instantiations over `(IntPtr, DxgiAdapterDesc1, bool)`
  that `Win32DisplayCapabilities.Query` uses - which is **stage 1's capability query**, a public property on
  `IWindowBackend`, and therefore kept to fill the interface vtable even though nothing in the fixture calls
  it.

**That is the honest answer to "what could not move and why":** 923 bytes of type metadata for public and
initialised types, and the interface-vtable cost of a capability query that stage 1 ships on purpose. No
ladder method, no probe, no conversion and no settle type survived.

### `[FeatureSwitchDefinition]` versus reachability, reported as asked

The coordinator asked for this mechanism to be evaluated rather than assumed, and it was the answer.

**What it buys that reachability cannot.** Reachability removes a method only when *nothing* reaches it, so a
branch inside a method that stays reachable keeps its body. The switch substitutes the property to a constant
and then folds the branch, so a method that must stay - `Reallocate`, `Present`, `NegotiateRung`, all
reachable from the surface's own vtable and its callers - loses its HDR half while keeping its signature.
Reachability alone could never have done that without the six-hundred-line extraction.

**What it costs, and why it is still the right primary.** The switch is a publish-time constant, so it cannot
express "opt in during startup". That is a real loss, and it is why `Hdr.Enable()` in `Main` is not the
shape the library offers: the opt-in is a project property, and a reader who expected otherwise will be told
so in three places (`KolvirHdrFeature`, the build assets and here). A runtime opt-in would have needed the
extraction, which buys nothing this switch does not and rewrites the path the hardware has not yet cleared.

**It is a complement at best, not a replacement**, for one more reason worth recording: it is also a precise
instrument for a "smallest image" publish mode later, where an application wants the ladder's *code* present
for compile-time checks and its *cost* absent at publish.

### The guard is structural, and the image is the proof

`TheHdrPathIsSwitchedOffByDefault` holds four facts: the build assets declare the false default and mark the
option for trimming, `Kolvir.Minimal` does not opt in, the demo does exactly once, and
`KolvirHdrFeature.IsEnabled` carries the attribute with the name the build assets declare. The last one is
the test that cannot pass while the switch is broken, because it reads the attribute the trimmer reads.

A test process holds one value of a publish-time constant, so the switched-off *behaviour* is verified by
running the switched-off build rather than by a unit test, and the evidence is recorded here rather than
asserted: a Debug demo built with `-p:KolvirHdr=false` and traced with `KOLVIR_GL_TRACE=1` prints
**no ladder line, no tone-map line and no colour-space line at all**, and a forced resize reallocates as

```
kolvir-d3d12: resize 3840x2019 chain 3840x2019 B8G8R8A8_UNORM (0x57) client 3840x2019
```

`B8G8R8A8_UNORM` and no `SetColorSpace1` call is exactly what `develop` did, which is what "no behaviour
change on the SDR rung" means in practice.

### The demo's answers did not move

The demo opts in, so its commands still run and still answer the same question. `--present-ladder` on this
machine still reports rung 3 with `PathNotHdr` on both HDR rungs, colour space 1 present on `Rgba16Float`
only, colour space set: none. `--colour-report` still reports `0, 0, 0` on every region. `--colour-bench` at
1280x720 over 120 frames a cell still gives route 5.52x and container 1.41x, with 602 and 592 pixels
differing and the rectangles bit-identical on both surfaces. Every one of those is WARP - the software
adapter this machine has - and none of them is evidence about a 5090.

### What crossed into stage 2's files, and one thing deliberately left alone

The switch needed **one line** of stage 2's work: `WorkingColorSpace.Resolve` now begins
`KolvirHdrFeature.IsEnabled && ...`, because a surface that can hold above white is not built when nothing
can present it. Everything else is in stage 3's own files plus `Kolvir.csproj` (three `InternalsVisibleTo`
lines) and the build assets, which predate both stages. `WorkingSpace`, the container's encoding and the
primaries are untouched.

**One thing deliberately left alone, and reported rather than fixed.** `Win32GlTrace` - the opt-in
`kolvir-gl:` / `kolvir-d3d12:` trace - is a diagnostic of the same kind and still lives in the shipping
backend. It predates this layer and is reachable from the GL and D3D12 surfaces everywhere, so moving it is
a change to files this PR does not otherwise touch. It should follow the same rule, and it is recorded here
as the next candidate rather than done quietly at the end of this one.