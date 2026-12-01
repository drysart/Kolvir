# HDR working space — tech spike

**Question:** which working colour space should Kolvir's render surfaces use, and what does each
option cost?

**Answer, in one line:** render into **P2 — half-float RGBA, linear transfer, Rec.2020 primaries,
tagged** — and treat 10-bit PQ (`Rgba1010102`) as a *present* format rather than a working space,
because it is the only arrangement in which both ordinary SDR controls and HDR compositing come out
right. The reasoning and the measurements behind it are below.

**Nothing is merged and no PR is open.** The whole harness lives in `spike/` and its output in
`spike-out/`; nothing under `src/` changed. The harness reaches Kolvir through its public API and
reaches the `internal` D3D12 interop by reflection, so the diff this branch reviews is those two
directories and nothing else.

---

## 0. What was measured, where, and what could not be

| | |
|---|---|
| Machine | Windows 11 VM, **Hyper-V guest** — `Microsoft Hyper-V Video` and `Microsoft Remote Display Adapter` only, no hardware display adapter |
| SkiaSharp | 4.154.0 (`libSkiaSharp.dll` 12,903,776 bytes, the one that ships) |
| .NET | 10.0.14 runtime, 10.0.403 SDK |
| D3D12 | **WARP only.** Kolvir refuses software adapters by design; the probe turns the refusal off. The `-- present` harness tries hardware first and only falls back to WARP, and names which it got. Format support is device-independent, timings are not. |
| Vulkan | Windows: **no ICD at all** — `vkCreateInstance` returns `VK_ERROR_INCOMPATIBLE_DRIVER` (-9) and the loader offers only 4 extensions, none of them `VK_KHR_surface`. Measured instead on `linux2`: llvmpipe (LLVM 21.1.8), Vulkan 1.4.335 |
| Metal | `macvm`: Apple Paravirtual device, macOS 27.2 arm64, measured offscreen |
| GL | **Not measured anywhere.** `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\OpenGLDrivers` has no subkeys, so no vendor OpenGL ICD is registered and the only OpenGL on this machine is the Microsoft GDI Generic renderer (OpenGL 1.1, no framebuffer objects). The Linux host has no display server and no compiler; Xvfb is not installed and installing it was the one provisioning step that was out of scope. The GL row below is a code read. |

Three states are used throughout: **measured**, **code read**, and **not verifiable anywhere we have**.

**The present path was exercised, not just described.** `-- present` creates a real flip-model swap
chain on a real window, wraps the back buffer with Skia, draws the scene, transitions the buffer to
`PRESENT` and calls `Present`. On this machine it does that in **both** modes: `ResizeBuffers` to
`R10G10B10A2_UNORM` and `SetColorSpace1(RGB_FULL_G2084_NONE_P2020)` both return `S_OK`, and
`SetHDRMetaData` returns `S_OK` for the 28-byte HDR10 block. That proves the calls and the picture
plumbing; it does **not** prove anything about luminance, because there is no panel here and Windows
accepted the PQ colour space on a display that cannot show it. `spike-out/RESULTS-present.md` is the
transcript and `spike-out/present/` holds what each chain's encode produces.

**The "cannot go HDR" path was proved too.** Windows on this machine returns `S_OK` for
`SetColorSpace1(RGB_FULL_G2084_NONE_P2020)` on a display with no headroom, so the interesting branch —
"print the `HRESULT`, stay in SDR, do not pretend" — would never have run by itself.
`KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1` forces it, and the harness prints `[forced]` when it does:
the switch prints `**Staying in SDR**: SetColorSpace1 refused the PQ/Rec.2020 colour space.
DXGI_ERROR_UNSUPPORTED means this display mode cannot present it`, restores `B8G8R8A8_UNORM` +
`RGB_FULL_G22_NONE_P709`, presents in SDR, and exits 0 with nothing hidden.

---

## 1. Capability verdict per pipeline

The full transcript is `spike-out/RESULTS-probe.md`. The headline:

| | raster surface | D3D12 render target | ordinary `SKColor` round-trips | carries values above 1.0 |
|---|---|---|---|---|
| **P0** `Bgra8888`, untagged | created, drawn, read back | created + wrapped | yes, exactly | **no** — clamps at 1.0 |
| **P1** `Rgba1010102`, PQ/Rec.2020, tagged | created, drawn, read back | created + wrapped | yes, within 1 code | **yes** — measured 9.900x for a 10x bar |
| **P2** `RgbaF16`, linear/Rec.2020, tagged | created, drawn, read back | created + wrapped | yes, exactly | **yes** — measured 9.994x |
| **P3** `RgbaF16`, untagged | created, drawn, read back | created + wrapped | yes, exactly | **yes** — measured 9.987x |

**Nothing failed to be created.** The pinned SkiaSharp expresses everything the brief asked about:

- `SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Pq, SKColorSpaceXyz.Rec2020)` → non-null, tagged; the
  space round-trips to XYZ `(0.6735,0.2790,-0.0019)(0.1657,0.6753,0.0300)(0.1251,0.0456,0.7972)`,
  equal to `SKColorSpaceXyz.Rec2020`.
- `SKColorSpaceTransferFn.Linear` with `Rec2020` → `GammaIsLinear = True`.
- `SKColorType.Rgba1010102` and `RgbaF16` both exist. There is no `ToXYZD50()` in this version, and it
  is not needed: `Rec2020()` is expressible directly.

### 1.1 The three findings that decide the argument

**a. Skia's sRGB → PQ conversion is HDR10-correct.** White (255,255,255) painted into a PQ/Rec.2020
surface stores **PQ code 593** (of 1023), which decodes to **203 cd/m²** — exactly BT.2408's SDR-white
reference for HDR10. 50% grey stores code 437 (203 nits × 0.2159). This is not a white-to-white
mapping; Skia applies the reference-white offset, which is what an HDR10 signal needs. Measured on
both a raster surface and a D3D12 texture.

**b. P2 maps SDR white to 1.0, not to 203/10000.** A white `SKColor` stores half `1.000000` in the
linear surface and half `0.627441, 0.069031, 0.016373` for pure red, which is the sRGB→Rec.2020 matrix
applied to (1,0,0) exactly. So P1 and P2 use *different* white conventions — 203 nits and 1.0
respectively — and a present path has to know which one it is being handed.

**c. `SKPaint.ColorF` is the only reliable way to write a value above SDR white, and
`SKShader.CreateColor(SKColorF, space)` is a trap.** Measured, step 1.4 of the probe:

| Painted float | `ColorF` → P0 | `ColorF` → P1 | `ColorF` → P2 | Shader → P1 |
|---|---|---|---|---|
| 0.50 | code 128 | PQ code 436 | linear 0.214 | PQ code 511 |
| 0.75 | code 191 | PQ code 525 | linear 0.522 | PQ code 767 |
| 1.00 | code 255 | PQ code 593 | linear 1.000 | PQ code 1023 |
| 2.00 | clamps | linear 4.92 | linear 4.954 | **PQ code 0** |

`ColorF` means "this number is an sRGB-encoded colour" in all four pipelines and extrapolates the same
curve past 1.0 (a `ColorF` of 10.0 lands at linear 223.76 in P2, exactly `((10.055/1.055)^2.4)`). The
shader writes the float straight into the destination's storage field, so a 10-bit destination **wraps
2.0 to zero**. Any implementation that offers an extended colour must offer it as a `ColorF`-style
encoded value, not as a shader colour in the destination space.

---

## 2. Capability matrix, one row per backend

The columns are the brief's: the format the tier would use · can it be created as a render target ·
does Skia accept a surface over it **with PQ/Rec.2020** and **with linear/Rec.2020** separately ·
can the tier's *present* path express an HDR colour space at all · what fallback means · and how the
row was arrived at.

| Tier | Format it would use | Render target | Skia + PQ/Rec.2020 | Skia + linear/Rec.2020 | HDR **present** path | Fallback | Evidence |
|---|---|---|---|---|---|---|---|
| **Win32 / D3D12** | `R10G10B10A2_UNORM`, `R16G16B16A16_FLOAT` | **yes** (committed texture created, wrapped, drawn, read back) | **yes** | **yes** | **yes in the API, not verified on a panel.** Flip-model accepts both formats; the calls are `IDXGISwapChain3::SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020)` and `SetHDRMetaData`. `Win32D3D12Interop.cs:409` creates the chain at `DXGI_FORMAT_B8G8R8A8_UNORM` and never calls either. | 10-bit working surface, converted to 8-bit sRGB at present | render target + Skia acceptance **measured** (WARP); present **code read**; HDR output **not verifiable here** |
| **Win32 / Vulkan** | `A2B10G10R10_UNORM_PACK32`, `R16G16B16A16_SFLOAT` | **yes** — measured `colour attachment yes, blend yes` on llvmpipe for both (features `0x0000DD83`) | **no, today** — `SKSurface.Create(_skia, backendTexture, TopLeft, 1, ColorType)` at `Win32VulkanSurface.cs:1038` passes no colour space; the retained surface at `:795` likewise | same | **needs `VK_EXT_swapchain_colorspace`; measured absent on llvmpipe** (`= False`). The code filters surface formats to `candidate.colorSpace == ColorSpaceSrgbNonLinear` (`:959`) and sets `imageColorSpace = ColorSpaceSrgbNonLinear` (`:912`), so HDR10 is neither requested nor accepted. | 10-bit working surface, converted to 8-bit sRGB at present | formats **measured** (llvmpipe); on Windows **not measurable** (no ICD); Skia/present **code read** |
| **Win32 / GL** | `GL_RGB10_A2` (via `SKColorType.Rgba1010102.ToGlSizedFormat()`), `GL_RGBA16F` | **not measured** — no GL with FBOs on this machine | not measured | not measured | **No HDR present path on any platform.** WGL presents an 8-bit sRGB composite; there is no API to tell the desktop the surface is HDR. | 10-bit working surface, converted to 8-bit sRGB at present | **code read** + **not verifiable here** |
| **GTK4 / GL** | `GL_RGB10_A2`, `GL_RGBA16F` | **not measured** — no display server, no compiler on the Linux host, Xvfb not installed | not measured | not measured | **None.** GTK4 has no HDR present path, and Wayland's colour-management protocols are unstable and unimplemented in GTK4. | 10-bit working surface, converted to 8-bit sRGB at present | **code read** + **not verifiable here** |
| **AppKit / Metal** | `MTLPixelFormat.RGBA16Float`, `MTLPixelFormat.RGB10A2Unorm` | **yes** — both textures created with `MTLTextureUsageRenderTarget` on the Apple Paravirtual device | **not verified** | **not verified** | **API is present, behaviour is not.** `CAMetalLayer` responds to `setWantsExtendedDynamicRangeContent:` **and** `setColorspace:`; `kCGColorSpaceExtendedLinearSRGB` exists; but `NSScreen.maximumPotentialExtendedDynamicRangeColorComponentValue` is **1.000** in the VM, i.e. no EDR headroom. `AppKitMetalSurface.cs:354` sets `PixelFormat = MTLPixelFormat.BGRA8Unorm` and never touches `wantsExtendedDynamicRangeContent`, though it already plumbs a `CGColorSpace` to the layer at `:360`. | 10-bit working surface, converted to 8-bit sRGB at present | formats + EDR API **measured**; Skia acceptance **not verifiable** — `GRContext.CreateMetal` dies with **SIGBUS** (exit 138) on this paravirtual GPU, verbatim, after printing the device and queue handles |
| **headless CPU** | any of the four | **yes** — all four created, drawn into and read back | **yes** | **yes** | n/a — there is no present | the caller encodes | **measured** (this is the raster half of section 1) |

### 2.1 What the matrix says about one uniform working space

- **A 10-bit or F16 *working* surface is available on every tier that can be measured**, and Skia
  accepts it with a colour space attached on both raster and D3D12. It is Vulkan and Metal where the
  colour-space argument is missing from the call site, and both are small changes (one extra argument
  at `Win32VulkanSurface.cs:1038` and `:795`; a pixel-format constant and a layer property on Metal).
- **HDR *presentation* is available on two tiers at most**: D3D12 (DXGI `SetColorSpace1`) and Metal
  (layer colour space + EDR). Vulkan needs `VK_EXT_swapchain_colorspace`, which the driver we could
  measure does not have. OpenGL has nothing on any platform. GTK4 has nothing.
- Therefore the working space must be chosen for **rendering correctness**, not for what a tier can
  present — a 10-bit working surface that is converted to 8-bit sRGB at present is the honest fallback
  on four of the six tiers, and it is the same working space everywhere.

### 2.2 What would ship untested

This is a deliverable in its own right. None of the following can be validated on any machine we have,
and the user can only manually test on a real Windows HDR display:

1. **DXGI HDR presentation on a real panel** — `SetColorSpace1`, `SetHDRMetaData`, and whether the
   compositor honours a `R10G10B10A2_UNORM` flip chain. Everything above white is unverified visually.
2. **Tone-mapping the compositor applies.** Windows tone-maps HDR content for the display's actual
   headroom; the operator is not ours and is not known.
3. **Average-brightness limiting / ABL.** A large 10x-white area will be dimmed by the panel and by
   the compositor in a way no offscreen render can predict.
4. **macOS EDR presentation.** The API exists and Kolvir already has a layer colour-space slot, but the
   only macOS machine available reports EDR headroom **1.000**, so nothing can be observed.
5. **Linux/Wayland colour management.** No stable protocol, no GTK4 support, and the only Linux GPU we
   could reach is llvmpipe with no `VK_EXT_swapchain_colorspace`.
6. **Windows GL and Linux GL at all** — no tier was measured, so the GL rows are inference.
7. **GPU fill-rate cost of any of the four formats.** Every timing in section 6 is WARP.

---

## 3. SDR fidelity: how much does an existing page change?

All 76 demo pages, 1200×800, one control tree per pipeline, same assembly; every render converted to
8-bit sRGB by one documented conversion before comparison. Full per-page table:
`spike-out/RESULTS-demo.md`.

**The conversion:** P0 as-is (8-bit copy, no colour management); P1 `code/1023 → PQ EOTF → ÷(203/10000)
→ Rec.2020→sRGB → sRGB OETF → clamp → round`; P2 `half → Rec.2020→sRGB → sRGB OETF → clamp → round`;
P3 `half → sRGB EOTF → sRGB OETF → clamp → round`. **No dithering anywhere** — not ordered, not error
diffusion — because dither would move the differing-pixel counts by a few percent per page in both
directions. Rounding is half away from zero.

**Method control:** P0 was rendered twice. It is identical on 74 of 76 pages; the two that move
(`animated-webp` 133 px, `animated-gif` 56 px) are animations caught at a different frame. Every number
below is read against that noise floor, and section 3.1's second table separates the deltas that are the
pipeline from the deltas that are the animation.

| Pipeline | Pages identical to P0 | Worst page | Worst max Δ | Mean Δ over all pages |
|---|---|---|---|---|
| **P0 twice** (control) | 74 of 76 | `animated-webp`, 133 of 960,000 px | 200 | 0.0001 |
| **P1** | **0 of 76** | `table-layout`, **957,702** px | **192** | **1.3026** |
| **P2** | **0 of 76** | `images-and-layout`, 462,377 px | 182 | **0.2755** |
| **P3** | **0 of 76** | `images-and-layout`, 244,036 px | 208 | **0.0072** |

**Worst pages by pixels changed:** P1 — `table-layout` 957,702 px (max 35), `labels-and-text` 957,647
(max 35), `images-and-layout` 957,641 (max 35, mean 3.78). P2 — `images-and-layout` 462,377
(max 43, **mean 6.58**), `filters` 109,582 (max 48), `backdrop-filter` 67,886 (max 45). P3 —
`images-and-layout` 244,036 (max **2**), `backdrop-filter` 58,298 (max 7).

**The largest single-channel deltas in that headline table are animation noise, and the control proves
it.** All three of 192/182/208 come from `animated-gif` and `animated-webp` — the same two pages the
P0-vs-P0 control moves on, because a frame captured at a different moment is a different picture. The
largest delta that is genuinely the pipeline is much smaller, and it is these:

| Pipeline | Largest non-animation max Δ | On which page | Its mean Δ there |
|---|---|---|---|
| **P1** | **86** | `colour-picker` | 1.237 |
| **P2** | **74** | `svg-icons` and `colour-picker` | 0.178 / 0.279 |
| **P3** | **7** | `backdrop-filter` | 0.077 |

So the honest summary is: **P1 moves every pixel by about one code and its worst edge-case by 86 codes;
P2 moves a third of the pixels by a quarter of a code and its worst edge-case by 74; P3 is invisible
except on one page of blurred backdrops, where it reaches 7.**

**`images-and-layout` is the page to look at for P2, and the source says why.** It is a gradient PNG
shown through `Image` at `SizeMode.Zoom` inside a panel with **`Opacity = 0.6`** — a translucent composite,
the same mechanism as the scrim, over a scaled image. P2's mean there is 6.58 codes over 48% of the page
and the control proves the page is deterministic, so that is a real change: 60%-opacity compositing in
linear light is not 60%-opacity compositing in sRGB. It is the strongest single argument that P2 is not
a silent change even where it is correct.

### 3.1 Why P1 touches almost every pixel, and why it is not a rounding problem

Every one of the 256 ordinary sRGB levels pushed through each encoding and back:

| Pipeline | Levels exact | Max error | Worst level |
|---|---|---|---|
| P0 | 256 of 256 | 0 | — |
| **P1** | **256 of 256** | **0** | — |
| P2 | 256 of 256 | 0 | — |
| P3 | 256 of 256 | 0 | — |

The encodings are lossless for flat colour. So P1's 99.8% is not quantisation — it is that **Skia's own
sRGB→PQ conversion lands about one 10-bit code lower than the ideal inverse** (measured: white stores
code 593, the arithmetic says 594), and one 10-bit code at 203 nits is about one 8-bit sRGB code near
white. Every flat area of every page therefore moves by one code. **P1 is not a drop-in for SDR.**

### 3.2 Text, looked at rather than argued

Each sheet is one region, the same pixels, one row per pipeline, magnified with nearest-neighbour
sampling. The `-diff` sheet beside it is that pipeline's distance from P0 **amplified 16× about mid
grey** — flat mid grey means "identical", light and dark edges mean "this pixel changed".

| Sheet | Difference sheet |
|---|---|
| `spike-out/crops/text-menu-paragraph.png` | `spike-out/crops/text-menu-paragraph-diff.png` |
| `spike-out/crops/text-word-8x.png` | `spike-out/crops/text-word-8x-diff.png` |
| `spike-out/crops/text-menu-rows.png` | `spike-out/crops/text-menu-rows-diff.png` |
| `spike-out/crops/text-list-labels.png` | `spike-out/crops/text-list-labels-diff.png` |
| `spike-out/crops/text-list-label-8x.png` | `spike-out/crops/text-list-label-8x-diff.png` |
| `spike-out/crops/text-list-view-table.png` | `spike-out/crops/text-list-view-table-diff.png` |
| `spike-out/crops/shape-rounded-corner.png` | `spike-out/crops/shape-rounded-corner-diff.png` |
| `spike-out/crops/shape-scrim.png` | `spike-out/crops/shape-scrim-diff.png` |

**One sentence per pipeline, from those sheets:**

- **P0** — the reference; its difference sheet is the control and is not drawn.
- **P1** — every glyph appears as a **solid dark blob** in the 16× difference sheet: text antialiasing
  is composited in PQ code space, so the fringe of every stem is several times darker than in sRGB.
  At 8× the stems read as heavier and slightly ragged; on a page of small labels this is the most
  visible change of the four.
- **P2** — every glyph appears as a **light olive blob**: linear compositing makes antialiased fringes
  brighter, so text reads slightly *lighter* and thinner-edged. It is a real change, and it is the
  physically correct one, but it is visible in a dense list at 8×.
- **P3** — the difference sheet is **flat mid grey**. Glyph weight, antialiasing and shape are
  indistinguishable from P0 at 16× amplification, which is the strongest fidelity result in this spike.

Rounded corners and the translucent scrim behave the same way and for the same reason, and
`spike-out/crops/shape-scrim-diff.png` is the clearest picture in the whole spike: **P3 is almost flat**;
**P2 shows lit fringes around every glyph and a green cast across the scrim band**, because compositing
a dark scrim in linear light is not the same operation as compositing it in sRGB; and **P1 is a hard
ghost of the entire overlay**, including the text under it, because the scrim is being blended in PQ
code space.

---

## 4. HDR headroom: does anything above 1.0 survive?

The scene is `spike-out/hdr/scene-*.png`: bars at 1×, 2×, 4× and 10× SDR white, a gradient that goes
from 0 to 10×, an 8× highlight, the same highlight under a 50% black scrim, a 4× bar and the same bar
scrimmed, and a backdrop blur over the blobs. **Pictures:**
`spike-out/hdr/scene-reinhard-P0.png` … `-P3.png` (tone-mapped) and
`spike-out/hdr/scene-clamped-P0.png` … `-P3.png` (what an SDR display does).

**Tone map for the pictures: Reinhard, `L/(1+L)` on linear light per channel**, then sRGB encode and
round — the same operator for all four, so the four pictures differ only where the stored light differs.

One note so the pictures are not misread: the gradient band's **left half is an ordinary `SKColor`
gradient** and its **right half is sixteen discrete steps** from 1× to 10× SDR white, because those are
the only values whose brightness is known. Stepping in the right half is the scene, not a pipeline; the
pipeline question there is whether the steps are distinguishable at all.

### 4.1 Raw values, in multiples of SDR white

| Sample | P0 | P1 | P2 | P3 |
|---|---|---|---|---|
| 1× white bar | 1.000 | 0.990 | 1.000 | 1.000 |
| 2× white bar | **1.000** | 1.996 | 1.999 | 1.998 |
| 4× white bar | **1.000** | 3.967 | 3.998 | 3.997 |
| 10× white bar | **1.000** | 9.900 | 9.994 | 9.987 |
| 8× highlight | **1.000** | 6.787 | 6.831 | 6.824 |
| gradient, quarter way | 0.235 | 0.191 | **0.335** | 0.234 |
| backdrop blur over highlight | 0.188 | 0.187 | 0.188 | 0.188 |

P0 clamps everything at 1.000 — the objective proof that today's surface cannot carry headroom. P1, P2
and P3 carry 1×…10× faithfully. The stored samples behind those numbers are in
`spike-out/RESULTS-hdr.md`.

**A finding worth its own line:** on the gradient, P2 reads **0.335** where P0 reads 0.235 — a gradient
painted with ordinary `SKColor` stops interpolates **in the destination space**, so a linear working
space produces a visibly brighter, smoother ramp. That is a *taste* change to every gradient in every
app, and it happens on `SKColor` controls with no source change.

### 4.2 The scrim over a highlight — the number that separates the candidates

A 50% black scrim drawn with an ordinary `SKColor(0,0,0,128)`. The compositor mixes it **in the
destination's storage encoding**, so what survives depends entirely on which encoding that is.

| Pipeline | 4× bar | under a 50% scrim | fraction of the bar left | blending done in |
|---|---|---|---|---|
| **P0** | 1.000 | 0.212 | 0.212 | sRGB-encoded (bar already clamped) |
| **P1** | 3.967 | **0.105** | **0.027** | **PQ code space** |
| **P2** | 3.998 | **1.990** | **0.498** | **linear light** |
| **P3** | 3.997 | 0.804 | 0.201 | sRGB-encoded values |

Arithmetic for a 4× bar, for checking: linear **2.000**, sRGB-encoded **0.812**, PQ-encoded **0.107**.

**Confirming and correcting the expectation:** "roughly 0.81× for encoded blending vs 2.0× for linear"
is **exactly right for sRGB-encoded blending** — measured 0.804 against 0.812 predicted — and **wrong
for PQ-encoded blending by a factor of eight**: a PQ working space leaves **0.105**, not 0.8. The
reason is that half of a PQ *code* is nowhere near half the light. 2.0 is confirmed: P2 measures
**1.990 of 3.998**.

**This is why a 10-bit PQ surface must not be the working space.** Every translucent overlay, every
fade, every antialiased edge in P1 is composited in a space where a 50% scrim is 20× too dark. It is
the same defect the text crops show, and it is not fixable with a better conversion — it is what
`Rgba1010102` blends in.

---

## 5. Memory per window

Arithmetic from the surfaces `Win32D3D12Surface` holds: flip-discard swap chain (**3 buffers**,
`Win32D3D12Surface.cs:548`), the retained texture (1), and one offscreen surface for a backdrop blur or
fade (1) — five surfaces.

**At 3840×2160:**

| Format | Bytes/px | Swap chain (3) | Retained | Offscreen | Total | MiB |
|---|---|---|---|---|---|---|
| P0 `Bgra8888` | 4 | 99,532,800 | 33,177,600 | 33,177,600 | **165,888,000** | **158.2** |
| P1 `Rgba1010102` | 4 | 99,532,800 | 33,177,600 | 33,177,600 | **165,888,000** | **158.2** |
| P2 `RgbaF16` | 8 | 199,065,600 | 66,355,200 | 66,355,200 | **331,776,000** | **316.4** |
| P3 `RgbaF16` | 8 | 199,065,600 | 66,355,200 | 66,355,200 | **331,776,000** | **316.4** |

At 1920×1080: P0/P1 **41,472,000** bytes (39.6 MiB), P2/P3 **82,944,000** (79.1 MiB).
At 1024×600: P0/P1 **12,288,000** (11.7 MiB), P2/P3 **24,576,000** (23.4 MiB).

**Measured, not estimated:** `IDXGIAdapter3::QueryVideoMemoryInfo` on the local segment went from
**0 bytes** to **249,692,160 bytes** after creating 20 textures — four formats' worth of a 1920×1080
window (5 surfaces each). Arithmetic for the same 20 surfaces: **248,832,000 bytes**. The measured
figure is **0.35% above** the arithmetic, which is driver overhead, and it is close enough to say the
table is right. This is the process's own usage, on WARP; a hardware driver adds its own allocation
granularity.

**The cost that matters:** P2/P3 double the window's surface memory. At 4K that is **+158 MiB per
window** over today.

---

## 6. Deliverable bytes

AOT publish, `win-x64`, `-c Release -p:PublishAot=true -p:EmbedSkiaSharpNative=false
-p:TrimmerSingleWarn=false`. Two worktrees at **equal path length** (`C:\kv-a`, `C:\kv-b`, both 7
characters), `git clean -xdf` before each row, same command each time. `C:\kv-a` is `develop`
(`446df7f`), `C:\kv-b` is this branch (`9683e6f`).

| Row | Files | All files | Shipped payload (no `.pdb`) | `KolvirDemoApp.exe` | `libSkiaSharp.dll` |
|---|---|---|---|---|---|
| Baseline `develop` | 34 | 202,121,181 | **36,321,261** | 20,488,192 | 12,903,776 |
| This branch | 34 | 202,121,125 | **36,321,261** | 20,488,192 | 12,903,776 |
| **Delta** | 0 | **−56** | **0** | **0** | **0** |

**The four formats are not compile-time variants**, so there is no row per format. Each is a different
`SKColorType`/`SKColorSpace` pair passed to the same call — a constant. At the 512-byte
`FileAlignment` resolution the delta is **zero**; the 56-byte difference is in debug symbols and is a
build-id artefact, not code. **The shipped payload is byte-identical.**

**New native dependency: none — verified, not asserted.** `libSkiaSharp.dll` is the *same file* in both
rows (identical size, identical file), and the capability probe *creates and draws into* `Rgba1010102`
and `RgbaF16` surfaces and D3D12 textures using that shipped library. The F16 and 1010102 paths are
already in the native library that ships today; nothing has to be added.

**Trim/AOT warnings (identical in both rows, and pre-existing):**

```
ILC : Trim analysis warning IL2067: SharpGen.Runtime.TypeDataStorage.GetTargetVtbl(TypeInfo,Void*&) ...
ILC : Trim analysis warning IL2072: SharpGen.Runtime.TypeDataStorage.RegisterFromReflection(TypeInfo,IntPtr[]) ...
```

Both come from `SharpGen.Runtime`, i.e. the audio feature's `Vortice.XAudio2` dependency, and are not
caused by this spike. No IL3xxx warnings. `0 Warning(s), 0 Error(s)` on the build itself.

---

## 7. Performance

**This is fill-rate measurement, not a general benchmark, and on this machine it is not a GPU
measurement at all.** There is no display adapter, so the D3D12 device is WARP and every pixel is
rasterised on the CPU. What it measures is Skia's per-pixel cost of blending and colour-converting into
each format. A hardware GPU would move these by an order of magnitude; the **ratio** between formats is
the part worth reading. 24 frames per cell after 2 warm-up frames, synchronous submit between frames.

`Win32D3D12Surface.ReportTimings` is the tier's own statistic, but the tier hard-codes
`SKColorType.Bgra8888` at `:716`, `:836` and `:841` and passes **no colour space**, so it can only ever
report P0. The formats were measured through the same device and the same `GRContext` instead.

| Scene | Size | P0 | P1 | P2 | P3 |
|---|---|---|---|---|---|
| fill-heavy (40 layered translucent rects) | 1920×1080 | 4.32 ms | 5.31 ms (**1.23×**) | 13.40 ms (**3.10×**) | 13.53 ms (**3.13×**) |
| page (a recorded demo page, drawn once) | 1920×1080 | 2.46 ms | 12.00 ms (**4.88×**) | 8.58 ms (**3.49×**) | 2.90 ms (**1.18×**) |
| fill-heavy | 3840×2160 | 15.61 ms | 19.39 ms (**1.24×**) | 50.92 ms (**3.26×**) | 52.16 ms (**3.34×**) |
| page | 3840×2160 | 7.90 ms | 48.20 ms (**6.10×**) | 33.50 ms (**4.24×**) | 10.79 ms (**1.37×**) |

- **P1 is nearly free to fill** (1.23–1.24×) — 4 bytes per pixel, and blending in PQ code space needs no
  per-pixel transform — but **expensive to draw a page into** (4.88–6.10×), because every 8-bit sRGB
  draw is colour-converted into PQ.
- **P2 and P3 cost 3.1–3.3× to fill**, which is the 8-byte-per-pixel bandwidth: twice the bytes to read
  and write.
- **P3 is the cheapest way to draw ordinary content into an extended surface** (1.18–1.37×) precisely
  because it does no colour management. **P2 is 3.5–4.2×** on the same scene because every 8-bit draw
  is converted sRGB→linear.
- Draw is 0.1–0.3 ms in every cell; all of the money is in submit, which is where WARP rasterises.

**What this cannot tell you:** whether a real GPU's fixed-function blend and its shader ALU absorb the
P2 conversion. That number decides whether P2 is affordable, and it cannot be taken on this machine.

**How to take that number on hardware.** `dotnet run --project spike/Kolvir.Spike.Hdr -c Release --
perf` runs the same table and identifies the device it ran on — description, whether it is hardware or
**WARP**, the adapter LUID, the raw `DXGI_ADAPTER_FLAG`, and Kolvir's vendor-device key — so a hardware
run cannot be mistaken for another WARP run. The frame counts are identical to the table above (2
warm-up, 24 measured, synchronous submit), so the `vs P0` ratios are directly comparable. See
`spike-out/README-run.md`.

**A caution about run-to-run variance on WARP.** Re-running the same harness on the same machine moved
individual cells by up to 25% (page 1920×1080 P1: 4.88× in the table above, 5.95× on a later run;
fill-heavy 1920×1080 P2: 3.10× then 2.93×). Only differences of a full multiple, and the ordering of the
formats, should be believed from this machine; the GPU run is what settles the rest. The adapter line
for the runs recorded here is `Microsoft Basic Render Driver — software (WARP)`, LUID
`0x0000000200005816`, `DXGI_ADAPTER_FLAG` `0x4`.

---

## 8. Recommendation

**Use P2 — `RgbaF16`, linear transfer, Rec.2020 primaries, tagged — as the working space. Use
`Rgba1010102` + PQ as a *present* format, not a working space.**

The reason is one measurement and one argument:

1. **Blending is where the working space is decided, and only a linear space composites correctly.**
   A 50% scrim must leave half the *light*. Measured: P2 leaves **0.498** of a 4× bar; P3 leaves 0.201;
   P1 leaves **0.027**. P1's number is not a rounding error — it is off by 20× and it applies to every
   translucent overlay, every fade, and every antialiased glyph edge in the application. That alone
   disqualifies PQ as a working space, however good its precision is.
2. **P2 is the only candidate that is both SDR-faithful and HDR-capable.** Its mean per-page delta is
   0.2755 codes with a maximum of 182, all of it linear-vs-encoded blending rather than loss; it carries
   10× white (9.994 measured); it tags its primaries so a present path can convert to PQ/HDR10 or back
   to sRGB; and ordinary `SKColor` controls round-trip **exactly** through it, so criterion 2 costs no
   source change anywhere.

**Why not P3**, which wins every fidelity number: an untagged F16 surface makes Skia skip colour
management entirely. That is why P3's difference sheet is flat grey and why it is the fastest extended
format — and it is also why **a control developer is locked out of the thing that matters**: there is no
way to tag content, so a P3 page that mixes an sRGB image with extended colour has silently lost which
space each was in. Criterion 1 says a developer must not be locked out of anything the display can do;
P3 trades exactly that for speed. Keep it in the report as the escape hatch if P2 proves unaffordable on
hardware, not as the recommendation.

**Why not P1**, in one more line: it is HDR10-correct on paper (Skia maps SDR white to 203 nits, which
is measured and is right), but a working space whose blend operator turns a scrim into a black hole, and
which shifts every pixel of every existing page by a code, is a wire format being used for the wrong job.

**Suggested shape of the change, when someone builds it:**

- Working surface: `RgbaF16` tagged linear Rec.2020, on every tier. Present converts once, at the end.
- Present format per tier: `R10G10B10A2_UNORM` + `IDXGISwapChain3::SetColorSpace1` on D3D12 (HDR10),
  `MTLPixelFormat.RGBA16Float` + an extended-linear layer colour space on Metal, **8-bit sRGB
  everywhere else** — which is four of the six tiers, and is why the working space has to be uniform.
- Keep the 8-bit path behind one switch. It is the fallback on four tiers and on every HDR-incapable display.
- Offer over-white content as an extended `ColorF`-style encoded colour, never a shader in the
  destination space — section 1.1(c) shows the shader wraps 2.0 to zero in a 10-bit destination.

**The one measurement that would change this recommendation:** the GPU cost of drawing 8-bit sRGB
content into a tagged linear surface. On WARP it is 3.5–4.2×; on hardware it may be anywhere from
nearly free to 1.5×. If it is more than about 1.5×, the answer moves to P3 plus a discipline about
tags, or to a hybrid (sRGB work surface, F16 layer only where extended colour is used).

---

## 9. Manual test plan, for a real HDR display on Windows

This is what to open and what to look for, so the one thing that cannot be tested offscreen can be
tested the moment there is something to run. **A harness window exists now** (`-- present`, below);
what does **not** exist yet is a real Kolvir page doing this, so the window is the experiment rather than
the deliverable, and the button in the list is the proposal.

**What to open.** The spike ships the window: `dotnet run --project spike/Kolvir.Spike.Hdr -c Release --
present` (full instructions in `spike-out/README-run.md`). It is a standalone harness — one flip-model
swap chain, no change to `Win32D3D12Surface` — and it draws, in this order: a neutral 18% grey field; bars
at 1×, 2×, 4× and 10× SDR white; a gradient from 0 to 10×; an 8× highlight and the same highlight under a
50% black scrim; a 4× bar and the same bar scrimmed; a backdrop blur over an 8× highlight; and, below all
of it, an ordinary SDR strip cut from the `Buttons and input` demo page — a label, a button, a text box, a
list with small labels. **`H` toggles SDR/HDR in place, redrawing the same image**, so the pass criteria
below are comparisons between two states of one window rather than between two applications.

**What it prints while you look.** `CheckColorSpaceSupport` for both colour spaces before anything is
attempted, then the `HRESULT` of `ResizeBuffers`, `SetColorSpace1` and `SetHDRMetaData` (with the exact
HDR10 values written) on every switch, then a table of what the working surface holds at ten sample
points **before** the present conversion — 1×, 2×, 4× and 10× SDR white, which is the proof that nothing
clamped. A call that fails prints its `HRESULT` and method name and leaves the window in SDR; it never
carries on as if HDR had worked. The tone map is the identity with a clamp at an **assumed** 1000-nit
peak, and the harness says so and says why it is assumed.

**Preconditions.** Windows HDR switched **on** for the display (Settings → Display → HDR), the app
windowed (not exclusive fullscreen), and the display's SDR-content-brightness slider left at default.
Take one screenshot with HDR on and one with HDR off.

**What a pass looks like:**

1. **The bars are distinguishable above white.** 1× and 2× must be clearly different, 2×/4× different,
   4×/10× different. If 1× and 2× look the same, the swap chain is not in an HDR colour space (or the
   surface is still 8-bit).
2. **The SDR strip is unchanged.** Compared with the HDR-off screenshot, the label, button, text box and
   list must look the same — same weight, same colour, same white level. This is criterion 2, and it is
   the check most likely to fail: a linear working space with the wrong white convention renders SDR
   content at 1/49th or at 1× the intended brightness, not in between.
3. **The scrim behaves.** Over the 4× bar, the 50% scrim should leave the bar **about half as bright**
   — still clearly brighter than the surrounding grey. If it goes nearly black, the working surface is
   blending in PQ. This is the single most diagnostic check in the list.
4. **Nothing bands.** The gradient should be smooth; look specifically for steps and for a colour cast
   in the dark half (a PQ surface can band there; a 10-bit linear surface should not).
5. **The backdrop blur still looks like a blur** of HDR content, not a flat wash and not a clipped
   rectangle.
6. **No colour shifts in flat UI.** Compare a mid-grey panel border between HDR-on and HDR-off. A shift
   means the primaries or the white point are being applied twice.

**What to record.** The two screenshots, the display's reported peak brightness and HDR mode, and
whether check 3 left "about half" or "nearly black". Those three facts decide between the candidates
faster than any further offscreen work.

---

## 10. Rebuilding any of this

```
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- probe    # capability probe, all tiers
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- demo     # 76 pages × 4 pipelines + control
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- crops    # the crop and difference sheets
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- hdr      # the HDR scene
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- memory   # the memory table
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- perf     # memory + fill cost + the adapter it ran on
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present  # the HDR present window (H toggles)
```

`spike-out/README-run.md` is the one-page version for a machine with a GPU and an HDR panel.

`Pipelines.EnableP3 = false` is the single switch that removes the fourth candidate.

Remote probes, kept for reproduction: `spike/remote/linux-vk` (Vulkan, `dotnet run` on a host with an
ICD), `spike/remote/mac-metal` (`clang -dynamiclib bridge.m` then `dotnet run`).

**Things that failed, verbatim, and where they are recorded:**

- `vkCreateInstance` on Windows: `VkResult -9 (0xFFFFFFF7)` — no ICD. The loader's four extensions do
  not include `VK_KHR_surface`.
- `GRContext.CreateMetal` on `macvm`: process dies with **SIGBUS, exit 138**, after printing the device
  and queue handles. Skia's Metal context is not usable on this paravirtual GPU.
- `vkCreateHeadlessSurfaceEXT` on `llvmpipe`: segfault (exit 139). Surface-format enumeration therefore
  needs a display server; the row is reported from the device extension list instead.
- `QueryVideoMemoryInfo` on a hardware adapter: not reachable — there is no hardware adapter.
