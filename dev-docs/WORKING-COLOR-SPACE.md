# The working colour space

Kolvir's render surfaces are **half-float RGBA, linear transfer, Rec.2020 primaries, tagged**. The
argument for that shape — the blend operator, the memory bill, the fill cost, the panel measurements —
is in the HDR spike's report (`spike-out/RESULTS.md` on `spike/hdr-working-space`) and is not repeated
here. This page is what the code now does, what it measured, and what it deliberately does not do yet.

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
public static SKColorType ColorType => SKColorType.RgbaF16;
public static SKColorSpace ColorSpace { get; } = SKColorSpace.CreateRgb(
    SKColorSpaceTransferFn.Linear, SKColorSpaceXyz.Rec2020);

public static SKImageInfo CreateImageInfo(int width, int height, SKAlphaType alphaType = SKAlphaType.Premul);
public static bool IsWorkingSpace(SKColorSpace? colorSpace);
```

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
k = max(c / 2, 1)                        the identity up to the knee
f(L) = L                                 for L ≤ k
f(L) = k + (c − k)(1 − e^(−(L − k)/(c − k)))   for L > k
```

The curve is the identity below the knee, has slope 1 at the join, is monotone, and approaches `c`
without reaching it — measured on the two panels the spike used:

| Ceiling | SDR white (1.00×) | A 6.00× core |
|---|---|---|
| 2.12× | **1.0000×** | 2.110× |
| 1.92× | **1.0000×** | 1.915× |

**Unknown is exactly the identity.** A ceiling derived from nothing is worse than none: the decision
was made on a panel that reported 2.12× against a 1000-nit marketing figure, so an invented ceiling
would have been wrong by 2.5×, in the direction that clips early. Anything but both a peak and the
path's SDR white level gives `ToneMap.Identity`.

**The knee is held up to white.** Half the ceiling is where the shoulder starts on a display with real
headroom, but it is never below SDR white: a knee at 0.96 — which is what half of 1.92× is — compresses
the ordinary range and costs 0.09 % on white. The spike's probe states that put the knee below white
dimmed ordinary content by 4.8 % and 9.3 % and were explicitly not shipping configurations.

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

Two things follow. The working surface costs **one extra window-sized half-float buffer**, not the
doubling of everything: the chain still presents through 8-bit buffers until the ladder says otherwise,
and when it does, the last column is the bill that decision brings with it. And the two-buffer chain
would pay for the working surface out of the third buffer — which is why it was measured rather than
adopted.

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
circles. The worst cases are the half-alpha edges, which is linear blending doing its job; the spike's
per-page mean over the demo application was 0.2755 codes.

**What it costs to fill and draw.** The same page, 200 frames per format, 2 warm-up:

| Where | 8-bit sRGB p50 | Working p50 | Ratio |
|---|---|---|---|
| this machine, CPU rasteriser, 1920×1080 | 7.04 ms | 14.26 ms | **2.03×** |

That ratio is not the number the change is judged against. A CPU rasteriser pays for the eight bytes
and for the colour conversion on every pixel; the spike measured 3.0–3.2× on WARP and then **1.05× on a
page at 1080p, 0.91× at 4K and 1.36×/1.40× on a fill-heavy scene on an RTX 5090**, against a threshold
of 1.5× set in advance. The hardware run is reproduced with
`dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- perf` on the spike branch, or with the page
benchmark above on a machine with a real adapter.

## 6. Deliverable bytes

AOT publish of `Kolvir.Demo.App`, `-c Release -r win-x64 -p:PublishAot=true
-p:EmbedSkiaSharpNative=false -p:TrimmerSingleWarn=false`, two worktrees at equal path length (`C:\kv-a`,
`C:\kv-b`), `git clean -xdf` before each row, shipped payload with `.pdb` files excluded:

| Row | Files | Shipped payload | `KolvirDemoApp.exe` | `libSkiaSharp.dll` |
|---|---|---|---|---|
| `display-capability-query` (65d4b0d) | 17 | 36,370,641 | 20,488,704 | 12,903,776 |
| this branch (aa3c571) | 17 | 36,412,673 | 20,508,672 | 12,903,776 |
| **Delta** | 0 | **+42,032** | **+19,968** | **0** |

`libSkiaSharp.dll` is the identical file (same size and same SHA-256) — the half-float and Rec.2020
paths were already in the native library that ships, so there is no new native dependency. The
executable grows by 19.5 KiB, which is `WorkingColorSpace`, `ToneMap` (including the SkSL source),
`Gradient` and the call-site changes. The two trim warnings the publish emits
(`IL2067`/`IL2072`, from `SharpGen.Runtime`) are present and identical in both rows.

The same comparison on `Kolvir.Minimal` is +40,496 bytes shipped and +18,432 in the executable, and no
file-count change.

## 7. What could not be measured here

- **The 1.5× threshold.** This VM has no hardware display adapter; the only Direct3D 12 device is WARP
  and the only OpenGL is GDI Generic. The spike's hardware figures govern and its own caution applies:
  a CPU rasteriser's ratio is not predictive.
- **Whether two flip buffers stall the CPU.** The chain here is display-paced and the software device
  is the bottleneck, so both buffer counts measure the same. Needs a real adapter.
- **Anything about a real HDR panel.** There is none on this machine, so `DisplayCapabilities` is
  unknown everywhere and the tone map is the identity in every running configuration. Its shoulder is
  covered by tests that read pixels, not by the display path.
- **macOS and Linux.** The Metal and GTK4 tiers compile in CI and are unchanged apart from the
  surface's format; nothing on this machine can run them.

## 8. Reproducing the measurements

```powershell
# tests: gradient midpoint, tone map shape and premultiplied alpha, same-page fidelity and cost
dotnet test tests/core/Kolvir.Tests --filter "FullyQualifiedName~GradientInterpolationTests|FullyQualifiedName~ToneMapTests|FullyQualifiedName~WorkingSurfaceTests" --logger "console;verbosity=detailed"

# the flip-chain comparison (Windows, a window, the tier's own 600-frame benchmark)
$env:KOLVIR_GL_OPTIONS='d3d'; $env:KOLVIR_D3D12_ALLOW_SOFTWARE='1'; $env:KOLVIR_GL_TRACE='1'
$env:KOLVIR_FLIP_BUFFERS='3'   # then '2'
KolvirDemoApp.exe --page measured-rendering --benchmark

# the AOT delta
dotnet publish src/demo/Kolvir.Demo.App -c Release -r win-x64 -p:PublishAot=true `
    -p:EmbedSkiaSharpNative=false -p:TrimmerSingleWarn=false -o out
```
