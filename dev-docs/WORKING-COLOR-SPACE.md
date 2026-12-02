# The working colour space

Kolvir's HDR render surfaces are **half-float RGBA, linear transfer, Rec.2020 primaries, tagged**, and
an application only gets one when it opts in: `HdrPreference` defaults to `HdrPreference.SdrOnly`, which
gives the 8-bit sRGB surface every build before this one had. The
argument for that shape — the blend operator, the memory bill, the fill cost, the panel measurements —
is in the HDR spike's report (`spike-out/RESULTS.md` on `spike/hdr-working-space`) and is not repeated
here. This page is what the code now does, what it measured, and what it deliberately does not do yet.

## 0. What opting in buys and costs

**`SdrOnly` is free and is the default.** An application that never sets the preference gets the
`Bgra8888` sRGB working surface and presents through the sRGB chain, which is the same surface, the same
chain and the same memory as a build without this feature. Nothing about it changes: not the memory, not
the fill cost, not the interpolation of a gradient, not the appearance of ordinary content.

**`Auto` costs the surface and, where the display allows it, the chain.** The working surface becomes
half-float linear Rec.2020, which is +31.64 MiB for a 4K window (126.56 to 158.20 MiB per window,
measured; see section 4), plus whatever the present ladder's rung costs. In exchange light above white
survives to the screen on a display that can present it, the tone map has something to shape, and a
translucent overlay composites over an HDR bar correctly instead of darkening it.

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
| Direct3D 12 | the retained texture: `RgbaF16`, linear Rec.2020, tagged | the swap chain's back buffer, unchanged |
| Vulkan | the retained texture | the swap chain's image, unchanged |
| GL (Win32, GTK4) | the retained offscreen buffer | the window's default framebuffer, unchanged |
| Metal | the retained offscreen buffer | the `CAMetalLayer` drawable, unchanged |
| CPU (DIB, bitmap, headless) | nothing: the tree paints into the 8-bit buffer that *is* the picture | — |

The split is the point. A **working surface** is where compositing happens, and only a surface that can
carry light can composite it correctly: a 50 % black scrim over a 4× SDR-white bar leaves **0.498** of
it on a linear surface, **0.201** on an sRGB-encoded one and **0.027** in PQ. A **present target** is
what the platform shows, and every one of them is 8-bit by construction — a DIB, a framebuffer, a
drawable. Presenting converts once, at the end, which is also the one place the colours have to be
converted.

`WorkingColorSpace` is the single place that pair is named:

```csharp
public static WorkingSpace Sdr { get; }     // Bgra8888, sRGB transfer, 4 bytes a pixel
public static WorkingSpace Linear { get; }  // RgbaF16, linear Rec.2020, 8 bytes a pixel

// The one place a window's surface is chosen, from its preference and from whether its backend can
// present an HDR path at all.
public static WorkingSpace Resolve(HdrPreference preference, bool backendCanPresentHdr);
```

A tier holds the `WorkingSpace` it resolved at creation and creates its retained buffer from it, so
`Auto` on Direct3D 12 gets the float surface and `Auto` anywhere else gets the sRGB one.

**The swap chain is untouched.** What a chain presents *in* — scRGB, HDR10 PQ or 8-bit sRGB,
negotiated per display — is the present ladder's decision and is a later change. Putting float buffers
into an untreated chain would also be wrong rather than merely early: `DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709`
(colour space 0) declares gamma 2.2, and linear values declared as gamma-encoded are a washed-out
picture. Float content needs colour space 1 (`RGB_FULL_G10_NONE_P709`, scRGB) or the chain converted to
PQ, and both of those are the ladder.

## 2. Gradients

A gradient painted with ordinary `SKColor` stops interpolates **in the destination**. On the untagged
8-bit surface it replaced, that meant in encoded values, and every ramp in every application was
designed against that. On a linear surface the same two stops are interpolated in light, and the
black→white midpoint moves from 0.2158 to **0.5015** — the colour arrives in the first fifth of the
ramp rather than at its middle, a 2.33× difference in light, and it is visible.

`Gradient` is the factory the toolkit hands out. By default it pre-interpolates the stops in the
sRGB-encoded domain and expands them to seventeen, so the shader interpolates between neighbours that
are already correct:

```csharp
using SKShader shader = Gradient.CreateLinear(start, end, [SKColors.Black, SKColors.White]);
using SKShader radial = Gradient.CreateRadial(center, radius, stops);
using SKShader light  = Gradient.CreateLinear(start, end, stops, GradientInterpolation.Linear);
```

Measured on a linear surface, at the 50 % column of a 256-px ramp:

| How the ramp is drawn | Midpoint (× SDR white) |
|---|---|
| `SKShader.CreateLinearGradient` with two `SKColor` stops | **0.5015** |
| `Gradient.CreateLinear`, the default | **0.2159** |
| the same, `GradientInterpolation.Linear` | 0.5000 |
| the true sRGB curve, for reference | **0.2158** |

Worst deviation from the true curve across the ramp is **2 codes**; nine stops would be 5 and three
would be 33. The cost is a shader constant array, not per-pixel work.

**What does not work.** Passing `SKColorSpace.CreateSrgb()` to the shader's `SKColorSpace` argument was
measured to change nothing (0.5015, identical to no argument), because that argument declares where the
*stops* are, and Skia converts them into the destination and then interpolates there. There is no
interpolation-space parameter in this API, which is why the fix is the expansion. `GradientInterpolationTests`
pins both behaviours so the distinction is a test rather than a note.

Call sites: `ColorPicker`'s hue strip, and the demo's icon and page gradients.

## 3. The tone map

`ToneMap` is fitted from the capability query, not from a constant:

```csharp
ToneMap toneMap = ToneMap.For(window.Backend.DisplayCapabilities);
float mapped = toneMap.Apply(linearLight);              // one channel
SKColorF folded = toneMap.Apply(premultipliedColor);    // unpremultiply, curve, premultiply
SKColorFilter? filter = toneMap.ColorFilterFor(destinationSpace);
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
never degenerates: a display reporting 1.05× would otherwise have a knee at 1.0 and a span of 0.05,
and one reporting 1.0001× a span of 0.0001, which is a step rather than a shoulder. Both bounds are
inert for the panels measured and only the second is ever reached (`c < 1.11×`).

**On an 8-bit present the operator is visually inert, and that is verified rather than assumed.** The
shoulder maps every value at or above white to something at or above white, and the 8-bit chain clamps
at white, so the code on screen is the same with the curve and without it: `TheToneMapCannotMoveAnEightBitPresent`
sweeps 0 → 20× in 0.005× steps for ceilings of 1.92, 2.12 and 4.00 and finds **no** 8-bit code that
differs. Stage 2 therefore cannot change an SDR image's appearance through the curve at all, only
through the surface conversion. The single exception is the degenerate-span window above: at 1.05× the
knee sits under white and **7** of the 401 sampled values move, the worst by **1 code**, all of them
dimmer and all inside a range no 8-bit chain can show. That is why `ColorFilterFor` refuses a
non-working-space destination outright — there is nothing there to apply it to.

**Unknown is exactly the identity.** A ceiling derived from nothing is worse than none: the decision
was made on a panel that reported 2.12× against a 1000-nit marketing figure, so an invented ceiling
would have been wrong by 2.5×, in the direction that clips early. Anything but both a peak and the
path's SDR white level gives `ToneMap.Identity`.

**Where it applies.** On linear light, at the present conversion, and only where that conversion's
target is the working space — Skia hands a colour filter values in the destination's colour space, so a
linear target gets the shoulder in light and an 8-bit target has already clipped at white. The
Direct3D 12 tier fits the operator from `IWindowBackend.DisplayCapabilities` when it builds the surface
and on each resize, and reports it under `KOLVIR_GL_TRACE=1`:

```
kolvir-d3d12: tone map identity (ceiling unknown)
kolvir-d3d12: tone map ceiling 2.12x SDR white, knee 1.06x
```

## 4. The memory bill, and what was done about it

Every figure below is per window and is arithmetic on the surfaces the code actually holds — three
chain buffers (8-bit, the present format the ladder will change) plus one retained working surface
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
two-buffer chain would pay for the working surface out of the third buffer — which is why it was
measured rather than adopted.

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

The GL tier's retained offscreen buffer is now allocated on the first paint that needs it rather than
with the render target, so a window that has not painted holds no window-sized float surface. This is
the only tier where a buffer could be deferred: on the other GPU tiers a delayed allocation would have
had to change the paint/present handshake for no steady-state saving, since the offscreen *is* the
retained frame and every window paints immediately.

## 5. Cost

**What it does not change.** The same page drawn into an 8-bit sRGB surface and into the working
surface, compared pixel by pixel after converting both to 8-bit sRGB: **mean 1.772 codes, worst 54**,
over a page of forty opaque panels, a black→white gradient and a hundred half-alpha antialiased
circles. The same page with every circle drawn opaque is **mean 0.137, worst 54**: the mean collapses
by more than ten times while the worst pixel does not move, which is the whole explanation of the
difference — the mean is how much half-alpha area the page has, and the worst is an antialiased edge,
which is fractional coverage in either scene. Linear blending is the intended change; conversion loss
would have shown up in the opaque page and does not.

That is also the reconciliation with the spike's per-page figures (mean 0.2755, worst 74 across the demo
application): the same two formats compared over different content. A demo page is mostly opaque
controls with a few translucent composites, so its mean sits near the opaque figure; this synthetic
page is deliberately blend-heavy, and its mean is that half-alpha area counted instead of described.

**What it costs to fill and draw.** The same page, 200 frames per format, 2 warm-up, three runs:

| Where | 8-bit sRGB p50 | Working p50 | Ratio |
|---|---|---|---|
| this machine, CPU rasteriser, 1920×1080 | 6.97–7.03 ms | 13.9–14.5 ms | **1.99–2.07×** |

That ratio is not the number this change is judged against, and it must not be read as one: a CPU
rasteriser pays for the eight bytes and for the colour conversion on every pixel. The spike measured
3.0–3.2× on WARP and then **1.05× on a page at 1080p, 0.91× at 4K and 1.36×/1.40× on a fill-heavy scene
on an RTX 5090**. **The 1.5× threshold is unverified on hardware by this branch.** It is closed by
running the spike's own harness on a machine with a real adapter:

## 6. Deliverable bytes

Features are measured on the **loose** row. `dev-docs/FEATURE-COST-POLICY.md` says so, and gives the
reason: the default publish embeds the Skia blob and that fixed cost swamps the contribution being
measured. The fixture is the policy's own — `Kolvir.Minimal`, one window and one label.

| Row | `develop` (`cccf91d`) | this branch (`01a7f67`) | Delta |
|---|---|---|---|
| **Loose**, the policy row: `-p:EmbedSkiaSharpNative=false` | 3,927,040 | 3,945,472 | **+18,432** (+18.0 KiB) |
| **Embedded**, the shipping shape: the gz inside the executable | 9,383,936 | 9,402,880 | **+18,944** (+18.5 KiB) |

```
dotnet publish src/demo/Kolvir.Minimal -c Release -r win-x64 -p:PublishAot=true -p:TrimmerSingleWarn=false
```

plus `-p:EmbedSkiaSharpNative=false` for the loose row, from two worktrees at equal path length
(`C:\kv-la`, `C:\kv-lb`) with `git clean -xdf` before each row. The two rows are the same work: the
embedded one is the loose one plus a fixed blob, which is why its denominator is two and a half times
larger while its delta is 512 bytes larger.

**The 512 is section padding, not code.** `FEATURE-COST-POLICY.md` step 1 already names the effect: a
delta that comes out 512 bytes apart depending on how it was built is the padding boundary moving.
The section tables show it directly. `.text` grows by the same 9,728 bytes in both rows, `.pdata` by
the same 512 and `.data` by the same 2,048 — identical in the loose and the embedded build. All of it
sits in `.rdata`, whose trailing padding moves in opposite directions because the embedded blob changes
the section's shape: **54 to 6 bytes on the loose row, a shrink of 48; 54 to 390 on the embedded row, a
growth of 336**. The code is one change and the two file sizes round it differently, which is why the
loose row's **+18,432** is the figure the policy asks for and "about 18 KiB" is the honest description
of both.

**No new native dependency.** The embedded `Kolvir.Native.libSkiaSharp.dll.gz` is byte-identical
between `develop` and this head: the half-float and Rec.2020 paths were already in the library that
ships, and no package, project or manifest changed. Nothing in the new code is per-pixel either — no
reflection, no LINQ, no general-purpose maths library, only `Math.Min`/`Max`/`Exp`/`Clamp`,
`System.Globalization` and the existing `GetType().Name` idiom the tiers already use for exception
logging. The surface change is the part every application pays for, because it is on the render path
rather than behind a call.

## 7. What could not be measured here

- **The 1.5× threshold.** This VM has no hardware display adapter; the only Direct3D 12 device is WARP
  and the only OpenGL is GDI Generic. The spike's hardware figures (1.36× at 4K, 1.40× at 1080p, 1.05×
  and 0.91× page draw) stand as the evidence and the 1.99–2.07× above is a software rasteriser that may
  not be extrapolated to one. **The threshold is unverified on hardware by this branch.**
- **Whether two flip buffers stall the CPU.** The chain here is display-paced and the software device
  is the bottleneck, so both buffer counts measure the same. Needs a real adapter.
- **Anything about a real HDR panel.** There is none on this machine, so `DisplayCapabilities` is
  unknown everywhere and the tone map is the identity in every running configuration. Its shoulder is
  covered by tests that read pixels, and its inertness on an 8-bit chain by a sweep of 8-bit codes, not
  by the display path.
- **macOS and Linux.** The Metal and GTK4 tiers compile in CI and are unchanged apart from the
  surface's format; nothing on this machine can run them.

## 8. Reproducing the measurements

```powershell
# tests: gradient midpoint, tone map shape and premultiplied alpha, same-page fidelity and cost
dotnet test tests/core/Kolvir.Tests --filter "FullyQualifiedName~GradientInterpolationTests|FullyQualifiedName~ToneMapTests|FullyQualifiedName~WorkingSurfaceTests" --logger "console;verbosity=detailed"

# the 1.5x threshold, on hardware (the spike harness, which names the device it ran on)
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