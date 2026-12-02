# The working colour space

Kolvir's HDR render surfaces are **half-float RGBA, sRGB encoding, sRGB primaries, tagged**, with values
above 1.0 carrying light above white. An application only gets one when it opts in: `HdrPreference`
defaults to `HdrPreference.SdrOnly`, which gives the 8-bit sRGB surface every build before this one had.

The container was decided against the one this change opened with. It began as **linear transfer, Rec.2020
primaries** — the textbook working space, the one the spike recommended — and that does not survive the
only test that matters for a toolkit: the product must not change appearance. Section 2 is the evidence,
because a branch that reverses its own premise owes the reader the measurement that reversed it.

## 0. What opting in buys and costs

**`SdrOnly` is free and is the default.** An application that never sets the preference gets the
`Bgra8888` sRGB working surface and presents through the sRGB chain: the same surface, the same chain and
the same memory as a build without this feature. Nothing about it changes — not the memory, not the fill
cost, not the interpolation of a gradient, not the appearance of ordinary content.

**`Auto` costs the surface and, where the display allows it, the chain.** The working surface becomes
half-float sRGB, which is **+31.64 MiB for a 4K window** (126.56 to 158.20 MiB per window, measured; see
section 5), plus whatever the present ladder's rung costs. In exchange light above white survives to the
screen on a display that can present it, and the tone map has something to shape.

**A backend that cannot present HDR resolves `Auto` to `SdrOnly`.** The surface follows the *resolved*
preference for that backend, not the property: GTK4 and Metal have no HDR present path, so they keep the
SDR surface however they are asked. That is why the default is free everywhere rather than only on
Windows, and why a platform gaining an HDR path is a change to one `Resolve` argument rather than a
change to what every application pays.

The decision is made when the window is created and does not follow a monitor move: only the present
rung follows the display. Changing it on a live window is a surface rebuild, which is a window recreate
rather than a chain renegotiation.

## 1. What each tier holds

| Tier | Working surface | Present target |
|---|---|---|
| Direct3D 12 | the retained texture: `RgbaF16`, sRGB, tagged | the swap chain's back buffer, unchanged |
| Vulkan | the retained texture | the swap chain's image, unchanged |
| GL (Win32, GTK4) | the retained offscreen buffer | the window's default framebuffer, unchanged |
| Metal | the retained offscreen buffer | the `CAMetalLayer` drawable, unchanged |
| CPU (DIB, bitmap, headless) | nothing: the tree paints into the 8-bit buffer that *is* the picture | — |

The split is the point. A **working surface** is where compositing happens and where light above white
can be held. A **present target** is what the platform shows, and every one of them is 8-bit by
construction — a DIB, a framebuffer, a drawable. Presenting converts once, at the end, which is also the
one place the colours have to be converted.

`WorkingColorSpace` is the single place that pair is named:

```csharp
public static WorkingSpace Sdr { get; }       // Bgra8888, sRGB, 4 bytes a pixel
public static WorkingSpace Extended { get; }  // RgbaF16, sRGB, extended above white, 8 bytes a pixel

// The one place a window's surface is chosen, from its preference and from whether its backend can
// present an HDR path at all.
public static WorkingSpace Resolve(HdrPreference preference, bool backendCanPresentHdr);
```

A tier holds the `WorkingSpace` it resolved at creation and creates its retained buffer from it, so
`Auto` on Direct3D 12 gets the half-float surface and `Auto` anywhere else gets the sRGB one. Both tiers
that allocate a buffer from a *static* space rather than the one they resolved — the GL offscreen buffer
and the Vulkan retained texture — were doing exactly that until this change; a window that had resolved
to the 8-bit surface was painting into a half-float one.

**The swap chain is untouched.** What a chain presents *in* — scRGB, HDR10 PQ or 8-bit sRGB, negotiated
per display — is the present ladder's decision and is a later change. Putting float content into an
untreated chain would also be wrong rather than merely early: `DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709`
(colour space 0) declares gamma 2.2, and float values declared as gamma-encoded are a washed-out picture.
Float content needs colour space 1 (`RGB_FULL_G10_NONE_P709`, scRGB) or the chain converted to PQ, and
both of those are the ladder.

## 2. Why sRGB-encoded, and what it costs to have chosen it

Three containers were measured against the same 75 demo pages, each compared with what the 8-bit sRGB
surface produces today:

| Container | Worst pixel | Pages above 8 codes | Pixels above 2 |
|---|---|---|---|
| Half-float, **linear**, Rec.2020 | **20–60 codes** on every translucent pixel | all 75 | — |
| Half-float, **encoded sRGB**, Rec.2020 primaries | 37 codes | 44 of 75 | ~half a million |
| Half-float, **encoded sRGB**, sRGB primaries | **2 codes** | 0 | **0** |

The first row is the reason this changed. A linear surface composites in light, and light is not what an
SDR page was designed in: every hover wash, every list highlight, every scrim and every antialiased edge
moves by 20 to 60 codes, and a half-alpha blend is the smallest of those differences rather than the
largest. That is not a colour-managed improvement, it is a different product.

The second row is the same mistake one step softer — a Rec.2020 container is better than a linear one and
still moves saturated blends by up to 37 codes (`59,59,255 → 96,73,255`). Keeping the primaries as well
as the encoding is the third row: a container that is sRGB with more room. Quantisation is then the only
difference, and its worst case is two codes on 0.011 % of the frame — a blend landing on a code boundary
that half-float keeps and 8-bit discards.

**What above white means.** The sRGB transfer function is defined on [0, 1]. Above 1.0 this container is
*this toolkit's* convention and not a standard colour space: the curve continues algebraically, so 2×
SDR white is stored as the encoded 1.3532 and decodes back to 2.0000. `Srgb` in the code is that pair of
functions and nothing else.

**scRGB is the standardised extended container and it is linear.** That is exactly why it is not this
one: adopting scRGB's space would put every blend back in light, which is the first row of the table
above. The standard container would be the right choice for an application that composites in light on
purpose; a widget toolkit whose job is to preserve what a page already looks like cannot be that.

**Wide gamut is deferred, and it is not cheap later.** This container cannot show a P3 or Rec.2020
colour: a wide colour clips at composite. Widening it is not a configuration change — the second row of
the table is what a 2020-encoded container costs on saturated blends, and a 709-primaries container clips
wide content rather than reproducing it. Wide gamut arrives as a **parallel layer merged at present**,
where a linear-light matrix is genuinely correct because there is nothing left above it to preserve, at
the cost of a second composite in the present path. "Deferred" here means "a different layer", not "a
cheaper version of this one".

## 3. Gradients

On an untagged 8-bit surface Skia interpolates gradients **in the stored values**, which is what every
ramp in every application was designed against. Under a linear working surface that stopped being true —
the black→white midpoint moved from the middle of the bar to its first fifth (0.5015 of the ramp's light
instead of 0.2158, a 2.33× difference) — and the first version of this change compensated with a factory
that pre-interpolated stops in sRGB and expanded them to seventeen.

**The factory is retired.** An sRGB-encoded container interpolates exactly the way the 8-bit one did, so
the compensation is not needed, and keeping it would have been the only thing in the path still moving
pixels: the stops would no longer lie on the ramp's own line. Measured at the middle of a 256-px
black→white ramp:

| Surface | Stored at the midpoint | Equivalent linear light |
|---|---|---|
| 8-bit sRGB, the surface every build before this had | code **128** | 0.2140× |
| half-float sRGB, this change | **0.5000** encoded | 0.2140× |
| what a linear container would have stored | 0.2158 | 0.2158× |

The two surfaces agree; a linear container would have put the ramp's midpoint at 0.2158 of the bar's
light, which is where the expansion came from. `AGradientMidpointKeepsItsPlaceOnTheExtendedSurface` pins
the three figures. Call sites — `ColorPicker`'s hue strip, the demo's icon and page gradients — are back
on `SKShader.CreateLinearGradient`.

The opt-in that the factory carried, `GradientInterpolation.Linear`, has no replacement: interpolation in
light cannot be expressed by a list of sRGB stops, and nothing in the toolkit asked for it.

## 4. The tone map

`ToneMap` is fitted from the capability query, not from a constant:

```csharp
ToneMap toneMap = ToneMap.For(window.Backend.DisplayCapabilities);
float mapped = toneMap.Apply(linearLight);              // one channel
SKColorF folded = toneMap.Apply(premultipliedColor);    // unpremultiply, curve, premultiply
```

For a reported peak `c` (as a multiple of the path's SDR white level) and a knee `k`:

```
k = min(max(c / 2, 1), 0.9 c)            the identity up to the knee
f(L) = L                                 for L ≤ k
f(L) = k + (c − k)(1 − e^(−(L − k)/(c − k)))   for L > k
```

The curve is the identity below the knee, has slope 1 at the join, is monotone, and approaches `c`
without reaching it — measured on the two panels the spike used:

| Ceiling | Knee | SDR white (1.00×) | A 6.00× core |
|---|---|---|---|
| 2.12× | 1.06 | **1.0000×** | 2.110× |
| 1.92× | 1.00 | **1.0000×** | 1.915× |

The knee is held up to SDR white because a knee below it compresses the ordinary range — the spike's
probe states that put the knee below white dimmed ordinary content by 4.8 % and 9.3 % and were
explicitly not shipping configurations. And it is held below nine tenths of the ceiling so the span
never degenerates: a display reporting 1.05× would otherwise have a knee at 1.0 and a span of 0.05, and
one reporting 1.0001× a span of 0.0001, which is a step rather than a shoulder. A ceiling at or below
1.0 has no headroom and is the identity outright.

**Where it applies: the present conversion.** The working surface stores encoded values, so the operator
cannot be applied to them directly — it is defined on light, and applying it to codes would be a
different curve. `PresentConversion` is the one place that composes:

```
decode the surface's sRGB-encoded values → apply the shoulder in multiples of SDR white
                                          → encode for the chain the tier presents through
```

On the 8-bit sRGB chain that exists today the composition is decode-then-encode — **identity apart from
quantisation** — so an unknown ceiling installs **no colour filter at all** and the present is the plain
blit it always was. There is no primaries matrix anywhere in the path: the working surface, the chain and
every ordinary colour are all tagged sRGB, so the only conversion between them is the transfer function.
The one matrix the feature will need belongs to the PQ rung, where the destination really is Rec.2020,
and it stays with the present ladder.

**On an 8-bit present the operator is visually inert, and that is verified rather than assumed.** The
shoulder maps every value at or above white to something at or above white, and the chain clamps at
white, so the code on screen is the same with the curve and without it: `TheToneMapCannotMoveAnEightBitPresent`
sweeps 0 → 20× in 0.005× steps through the full decode-curve-encode for ceilings of 1.92, 2.12 and 4.00
and finds **no** 8-bit code that differs. This stage therefore cannot change an SDR image's appearance
through the curve at all. The single exception is the degenerate-span window above: at 1.05× the knee
sits under white and **7** of the 401 sampled values move, the worst by **1 code**, all of them dimmer
and all inside a range no 8-bit chain can show.

**Unknown is exactly the identity.** A ceiling derived from nothing is worse than none: the decision was
made on a panel that reported 2.12× against a 1000-nit marketing figure, so an invented ceiling would have
been wrong by 2.5×, in the direction that clips early. Anything but both a peak and the path's SDR white
level gives `ToneMap.Identity`.

The Direct3D 12 tier fits the operator from `IWindowBackend.DisplayCapabilities` when it builds the
surface and on each resize, and reports it under `KOLVIR_GL_TRACE=1`:

```
kolvir-d3d12: tone map identity (ceiling unknown)
kolvir-d3d12: tone map ceiling 2.12x SDR white, knee 1.06x
```

## 5. The memory bill, and what was done about it

Every figure below is per window and is arithmetic on the surfaces the code actually holds — three chain
buffers (8-bit, the present format the ladder will change) plus one retained working surface
(half-float). They were confirmed against a measured allocation, not estimated: a 4K set of three 8-bit
buffers and one half-float buffer took **158.2 MiB** of private memory on this machine, which is the
arithmetic to the tenth.

| Size | Before (4 × 8-bit) | After (3 × 8-bit + 1 × F16) | After, two chain buffers | If the chain were also F16 |
|---|---|---|---|---|
| 1024 × 600 | 9.38 MiB | **11.72 MiB** (+2.34) | 9.38 MiB | 18.75 MiB |
| 1920 × 1080 | 31.64 MiB | **39.55 MiB** (+7.91) | 31.64 MiB | 63.28 MiB |
| 3840 × 2160 | 126.56 MiB | **158.20 MiB** (+31.64) | 126.56 MiB | 253.12 MiB |

Two things follow. **This corrects the spike's figure rather than restating it:** its 4K row said
158.2 → 316.4 MiB, which assumed the whole window — chain included — became half-float. The working
surface costs **one extra window-sized half-float buffer**, +31.6 MiB at 4K and +7.9 MiB at 1080p, and
the last column is the bill a float chain would bring with it when the present ladder decides to. The
two-buffer chain would pay for the working surface out of the third buffer — which is why it was measured
rather than adopted.

**`KOLVIR_FLIP_BUFFERS=2`** asks the Direct3D 12 tier for a two-buffer flip chain instead of three. The
tier's own benchmark, 600 measured frames after 30 warm-up, `--page measured-rendering --benchmark`, on
the only device this machine has (WARP, `KOLVIR_D3D12_ALLOW_SOFTWARE=1`):

| Buffers | p50 | p95 | draw (per-second mean/worst) | present | gpu wait |
|---|---|---|---|---|---|
| 3 | 2.338 ms | 2.716 ms | 0.20 / 0.24 ms | 0.06 ms | 16.9–19.1 ms |
| 2 | 2.365 ms | 2.821 ms | 0.22 / 0.40 ms | 0.07 ms | 15.1–18.2 ms |

**No difference survives the noise, so three stays the default.** The reading is not evidence that two
buffers are safe: the chain is display-paced at 32 presents/s and the software device takes 16–18 ms to
submit a frame, so the CPU never gets far enough ahead for the stall a two-buffer chain causes on
hardware. What the table says is that this machine cannot answer the question — which is the reason the
switch exists rather than a settled constant.

The GL tier's retained offscreen buffer is allocated on the first paint that needs it rather than with
the render target, so a window that has not painted holds no window-sized float surface. This is the only
tier where a buffer could be deferred: on the other GPU tiers a delayed allocation would have had to
change the paint/present handshake for no steady-state saving, since the offscreen *is* the retained
frame and every window paints immediately.

## 6. Cost, and what it does not change

**The same page, pixel for pixel.** Forty opaque panels, a black→white gradient and a hundred half-alpha
antialiased circles, drawn into an 8-bit sRGB surface and into the extended one, both read back as 8-bit
sRGB:

| Where | Mean | Worst | Pixels above 2 |
|---|---|---|---|
| CPU rasteriser, 1920×1080 | 0.0656 codes | 2 codes | 0 |
| **Direct3D 12 device**, 294,912 pixels | **0.0061 codes** | **1 code** | **0** |

The device row is the one that decides it, and it is the property the change exists to guarantee:
`Win32ExtendedSurfaceTests` draws four colours — a neutral, the blue-grey the decision was measured on,
and two saturated ones — at six alphas from 0 to 255, each as a **fill** written straight into the
surface, a **blend** over a dark background, and an **antialiased circle** whose edge is fractional
coverage. It runs through a real Direct3D 12 context (the software adapter on this machine, which is a
real device running the real Skia pipeline), not the rasteriser, because the two surfaces differ in the
pipeline only a device runs.

The two-code bound is the container's own: a blend landing on a code boundary that half-float keeps and
8-bit discards.

**What it costs to fill and draw.** The same page, 200 frames per format, 2 warm-up, three runs:

| Where | 8-bit sRGB p50 | Extended p50 | Ratio |
|---|---|---|---|
| this machine, CPU rasteriser, 1920×1080 | 6.04–6.10 ms | 13.21–13.56 ms | **2.19–2.22×** |

That ratio is not the number this change is judged against, and it must not be read as one: a CPU
rasteriser pays for the eight bytes on every pixel. The spike measured 3.0–3.2× on WARP and then **1.05×
on a page at 1080p, 0.91× at 4K and 1.36×/1.40× on a fill-heavy scene on an RTX 5090**.

**The threshold is now met on hardware, and the claim is scoped to what was measured.** `KolvirDemoApp
--colour-bench` on the reader's RTX 5090 (`10de-2b85-53031462`) at 3840×2160, 600 rects over 40 colours
plus two text runs, 300 frames per cell, puts the **container at 1.04×** — half-float 0.37 ms against
8-bit 0.35 ms medians — against the 1.5× threshold, and below the spike's own 1.36×/1.40× estimate. What
that verifies is the **render target**: drawing into the half-float surface costs about four percent per
frame on that card.

**It does not verify the present.** The bench shows no window, has no swap chain and no vsync; the
per-frame **present conversion** — decode, tone map and encode over a full 4K frame — is a different cost,
paid once per present rather than per fill, and it exists only on an HDR rung. It remains **unmeasured on
hardware**. The figures and the scoping are in `dev-docs/PRESENT-LADDER.md` §"What the 5090 answered".

## 7. Deliverable bytes

Features are measured on the **loose** row. `dev-docs/FEATURE-COST-POLICY.md` says so, and gives the
reason: the default publish embeds the Skia blob and that fixed cost swamps the contribution being
measured. The fixture is the policy's own — `Kolvir.Minimal`, one window and one label.

| Row | `e8b47be` | this head | Delta |
|---|---|---|---|
| **Loose**, the policy row: `-p:EmbedSkiaSharpNative=false` | 3,947,520 | 3,958,784 | **+11,264** (+11.0 KiB) |
| **Embedded**, the shipping shape: the gz inside the executable | 9,404,928 | 9,415,680 | **+10,752** (+10.5 KiB) |

```
dotnet publish src/demo/Kolvir.Minimal -c Release -r win-x64 -p:PublishAot=true -p:TrimmerSingleWarn=false
```

plus `-p:EmbedSkiaSharpNative=false` for the loose row, from two worktrees at equal path length
(`C:\kv-b1`, `C:\kv-b2`) with `git clean -xdf` before each row. The two rows are the same work and differ
by 512 bytes of section padding, which is the effect `FEATURE-COST-POLICY.md` step 1 names: `.text`,
`.pdata` and `.data` grow by the same amounts in both, and `.rdata`'s trailing alignment rounds the two
file sizes differently. The loose row's **+11,264** is the figure the policy asks for.

**No new native dependency.** `libSkiaSharp.dll` is the same file in both rows — same size, same SHA-256
(`82F9B2EE…`) — because the half-float, sRGB and extended paths were already in the library that ships.
No package, project or manifest changed either. Nothing in the new code is per-pixel: no reflection, no
LINQ, no general-purpose maths library, only `Math.Min`/`Max`/`Exp`/`Clamp`, `System.Globalization` and
the existing `GetType().Name` idiom the tiers already use for exception logging.

The stage costs less than the linear one it replaces (+11.0 KiB against +18.0) because two things left
with the container: the seventeen-stop gradient expansion, and the colour filter that was fitted to
every present. The decode-and-encode that replaced the filter is a shader the tier compiles once, and
when the ceiling is unknown it is not built at all.

## 8. What could not be measured here

- **The 1.5× threshold, for the present.** This VM has no hardware display adapter; the only Direct3D 12
  device is WARP and the only OpenGL is GDI Generic, and the 2.19–2.22× above is a software rasteriser
  that may not be extrapolated to one. The **render target** half is now measured on the reader's 5090 at
  **1.04×** and meets the threshold; the **present conversion** half — decode, tone map and encode over a
  full 4K frame, on an HDR rung — is still unmeasured on hardware and is not covered by that figure.
- **Whether two flip buffers stall the CPU.** The chain here is display-paced and the software device is
  the bottleneck, so both buffer counts measure the same. Needs a real adapter.
- **Anything about a real HDR panel.** There is none on this machine, so `DisplayCapabilities` is unknown
  everywhere and the tone map is the identity in every running configuration. Its shoulder is covered by
  tests that read pixels, and its inertness on an 8-bit chain by a sweep of codes, not by the display
  path.
- **A wide-gamut colour.** Deferred with the primaries, by decision: see section 2.
- **macOS and Linux.** The Metal and GTK4 tiers compile in CI and are unchanged apart from the surface's
  format; nothing on this machine can run them.

## 9. Reproducing the measurements

```powershell
# tests: the tone map's shape and inertness, the surface's convention, the page, and the device-path
# equivalence between the two surfaces
dotnet test tests/core/Kolvir.Tests --filter "FullyQualifiedName~ToneMapTests"
dotnet test tests/core/Kolvir.Tests --filter "FullyQualifiedName~WorkingSurfaceTests|FullyQualifiedName~WorkingSurfaceChoiceTests"
dotnet test tests/backends/Kolvir.Backend.Win32.Tests --filter "FullyQualifiedName~Win32ExtendedSurfaceTests"

# the 1.5x threshold, on hardware: the container (render target) half. Writes
# %LOCALAPPDATA%\Kolvir\colour-bench.txt and names the adapter it ran on.
# Run it on the machine being judged; nothing is shown and nothing is asserted.
KolvirDemoApp.exe --colour-bench 3840 2160 300

# the spike harness, which measured the same question before this branch existed
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- perf

# the flip-chain comparison (Windows, a window, the tier's own 600-frame benchmark)
$env:KOLVIR_GL_OPTIONS='d3d'; $env:KOLVIR_D3D12_ALLOW_SOFTWARE='1'; $env:KOLVIR_GL_TRACE='1'
$env:KOLVIR_FLIP_BUFFERS='3'   # then '2'
KolvirDemoApp.exe --page measured-rendering --benchmark

# the AOT delta, loose row (policy) then embedded row (shipping shape), equal-length build roots
dotnet publish src/demo/Kolvir.Minimal -c Release -r win-x64 -p:PublishAot=true `
    -p:EmbedSkiaSharpNative=false -p:TrimmerSingleWarn=false -o out-loose
dotnet publish src/demo/Kolvir.Minimal -c Release -r win-x64 -p:PublishAot=true `
    -p:TrimmerSingleWarn=false -o out-emb
# repeat both on the head, then compare Kolvir.Minimal.exe
```
