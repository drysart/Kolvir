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

## The decision, and what it rests on

**Use `RgbaF16`, linear transfer, Rec.2020 primaries, tagged, as the working surface on every tier.**
**Interpolate gradients in sRGB by default** — by expanding stops, not by an API argument — with linear
available as an opt-in. **Negotiate the present format** through `CheckColorSpaceSupport` in the order
scRGB → HDR10 PQ → 8-bit sRGB, and **clamp the tone map against a measured headroom** rather than a
constant.

Each element, and the one measurement that carries it:

| Element of the decision | The measurement it rests on | Where |
|---|---|---|
| `RgbaF16` linear Rec.2020, tagged | **SDR fidelity:** mean **0.2755** codes per page, worst non-animation page **74** codes (`svg-icons`, `colour-picker`); the page that moves most in aggregate is a 60 %-opacity gradient composite, i.e. translucent blending being done correctly rather than loss | §3 |
| — does it kill performance? | **GPU fill 1.36×** at 4K and **1.40×** at 1080p, page draw **1.05×** at 1080p and **0.91×** at 4K, on an RTX 5090 at 200 frames per cell with median and p95 — under the 1.5× threshold this spike set in advance | §7.1 |
| — does it break ordinary `SKColor` controls? | **The SDR control strip is indistinguishable between HDR and SDR modes on calibrated hardware**, and mid-greys do not move — criterion 2, checked by eye on the only real panel here | §9.1.1 |
| — does anything above white survive? | P2 carries **9.994×** while P0 clamps at **1.000×**; a 50% scrim leaves **0.498** of a 4× bar under P2 against **0.027** under PQ | §4.1, §4.2 |
| Gradients interpolated in sRGB by default, by 17-stop expansion | **The verdict went against linear interpolation**: the user read B as the smooth one with a 50% grey middle and A as reaching mid-grey in its first 10–20%, which is the predicted **21.6%**. The API's colour-space argument does **not** fix it (bar C measures **0.5015**, identical to A); **17 pre-interpolated stops do** (**0.2157** against B's **0.2156**) at a worst-case cost of **2 codes** | §9.4, §4.1.1 |
| Present as a negotiated ladder, scRGB → HDR10 PQ → 8-bit SDR | **HDR10 PQ is presentable on the real panels (`0x1`)**. The ladder's order is a **design choice, not a measured one**: the harness asked about colour space **10**, which is `YCBCR_STUDIO_G22_LEFT_P2020`, not scRGB — so **scRGB (colour space 1) has never been asked** and its support is unknown. Corrected in full in §9.5 | §9.5, §8.1 |
| — and PQ banding, if that is the rung | Measured at source as **5.02 px per code** above white, worst run 9 px, and **judged acceptable by eye on the panel** — so dithering stays in the recommendation as cheap insurance (±0.5 code), not as a requirement | §4.3, §9.6 |
| Capability as measured headroom, not a constant | **≈2.0× SDR white (≈406 nits), one stop**, merging at 4.00× in both rows, against a 1000-nit marketing figure and two `GetDesc1` values — a constant would have been wrong by 2.5×. A second HDR panel on the same machine reports a different ceiling (**1.92×** against **2.12×**), which is the same point from the other side; and `GetDesc1` reports `MaxLuminance == MaxFullFrame` on every display seen, so the ladder rather than the descriptor is the ABL instrument | §9.2, §9.2.1 |
| The tone map never hands a display content above its advertised peak, and approaches it as a knee | A clamp at the ceiling is **visible on the panel that bends sharply**: it drew a dark ring at the border of every blurred dot whose content crossed it, in the mode that ships, and no shoulder at or below the peak left it (§9.7.3). The panel that reports the *lower* peak draws no contour at all, so the query cannot say who needs one — hence the defensive rule, at a measured cost of **0.9992×/1.0000× on SDR white** and **1.915×/2.110×** on a 6.00× core | §9.7.3, §8.1 |
| The memory bill, stated once | 4K per window: **158.2 MiB** for P0/P1 → **316.4 MiB** for P2/P3, three swap-chain buffers plus the retained texture plus one offscreen surface | §5 |
| The deliverable bill, stated once | **Zero.** The AOT payload is byte-identical to `develop` (**36,321,261** bytes, `libSkiaSharp.dll` 12,903,776) — no new native dependency, nothing to ship | §6 |

Three things did not survive contact with hardware and are recorded because they changed the answer:
**P1 was disqualified** by its blend operator (a 50% scrim leaves **0.027** of the bar, §4.2); **P3 was
disqualified** because an untagged surface locks a control developer out of tagging, whatever its
fidelity numbers say; and **the present format could not be chosen on paper** — HDR10 PQ is measured
presentable on the real panels, while the scRGB path this report first preferred has **never actually been
asked for** (the harness queried the wrong enumerant, §9.5), so its support is unknown rather than refused.

---

## What remains unverifiable, after this week's hardware run

The list below started as "what would ship untested" (§2.2 keeps the full version). One week of real
hardware closed part of it:

| Item | Status now |
|---|---|
| DXGI HDR presentation on a real panel | **Closed.** Both modes presented on an RTX 5090 + QD-OLED G8: `ResizeBuffers` to `R10G10B10A2_UNORM`, `SetColorSpace1`, `SetHDRMetaData`, four-second settle watch, PNG per toggle (§9) |
| Average-brightness limiting / ABL | **Measured, and simple on that panel.** Both ladder rows merged at 4.00×, so between 11.6% and 21.8% window coverage the mapping behaves as a flat clip (§9.2) |
| GPU fill-rate cost of each format | **Taken**, hardware, 200 frames per cell, median and p95 (§7.1) |
| Whether PQ's extended-region quantisation is visible | **Judged by eye: no banding on the smooth ramp**, banding only on the deliberately stepped bar (§9.6) |
| **The compositor's tone-mapping operator** | **Still unverifiable.** Windows tone-maps HDR into the display's range and, with a calibration profile installed as on this machine, may do so twice over. The operator is unknown and not ours; the ladder measures its effect empirically rather than reading the profile (§9.2) |
| **scRGB present path on hardware** | **Open, and previously mis-measured.** The harness asked `CheckColorSpaceSupport(10)`, which is a **YCbCr** P2020 space, and the report read the predictable `0x0` as scRGB being refused; the scRGB query is **colour space 1** and it has not been run (§9.5). Its memory cost is arithmetic, its banding advantage is measured at source (§4.3) |
| **macOS EDR presentation** | **Still unverifiable.** The API exists and Kolvir has a layer colour-space slot, but the only macOS machine available reports EDR headroom **1.000** |
| **Linux/Wayland colour management** | **Still unverifiable.** No stable protocol, no GTK4 support, and the only reachable Linux GPU is llvmpipe with no `VK_EXT_swapchain_colorspace` |
| **Windows GL and Linux GL at all** | **Still unverifiable.** No tier measured; those matrix rows are inference (§2) |
| **Headroom on any other panel** | **Partly closed — and the second panel disagreed with the first.** Two HDR panels now read: **390 nits (1.92×)** and **430 nits (2.12×)**, a 10 % difference on one machine (§9.2.1). A mini-LED or another OLED mode will differ again, which is the argument for reading it at start-up rather than shipping these values |
| **The EDID advertised-peak path** | **Not trustworthy, and now says so.** The CTA-861 HDR block was not found on any of six monitors, including ones that certainly carry it; the block walker is now spec-correct and self-checked against a synthetic EDID, but the stored blobs are frequently truncated to 128 bytes, so the absence is a fact about the registry, not about the panel (§9.3.1). Every advertised figure used in this report is `GetDesc1`'s |
| **Whether a knee removes the ring** | **Answered.** On `DISPLAY3` the contour appears **only** in `no curve`, and **every** shoulder — 2.12×, 1.59× and 1.25× — is clean; `DISPLAY1` never shows it in any state, including `no curve` at 1.92× reported against 6.00× content. Because a shoulder asymptotic at the peak never reaches it, the descriptor's accuracy governs wasted headroom rather than whether the artefact appears (§9.7.3) |
| **A capture of the restored blob row** | **Closed.** Every `T` press writes one, and the `no curve` state on `DISPLAY3` — the state that produced the ring — was captured under the restored row (§9.7.2). The user's own copy is not on this branch |
| **Clip or knee, inside the ring** | **Answered, by eye and with the caveat attached.** Inside the contour the disc is flat to the centre with a narrow graded band at the ring itself — "hard to say for certain", reported at the panel, **not instrumented**. That is a clip with a narrow knee: consistent with a **2.11×** core ringing against a reported **2.12×**, and enough to rule out a broad roll-off on that panel. `DISPLAY1` still rolls off whatever its 1.92× says, so **the shape differs between panels while the rule does not** (§9.7.3) |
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

It also now **reads the display**: `IDXGIOutput6::GetDesc1` on verified slot 27, with the two struct
sizes asserted at run time before any call, printing both luminance peaks and their ratio, the
primaries, the colour space, and Windows' SDR white level. The tone map's rail is set from that
measurement instead of from an assumed 1000 nits, and the scene carries a **two-area clipping ladder**
so the panel's small-window and sustained ceilings can be reported as four numbers rather than as
impressions. Section 9 is what that has said so far, and what it changed.

**Three hand-over runs have happened on real hardware** (RTX 5090 + Samsung Odyssey QD-OLED G8, Windows
HDR Calibration run). The first exposed a broken output lookup and a colour-space poll printing `-1`;
both are fixed and the fixes are in section 9.3. The second — a settle-state run — **measured the
panel's effective headroom at ≈2.0× SDR white (≈406 nits, one stop)** from the ladder, and returned four
visual checks of which three passed: the SDR control strip reads the same in HDR and SDR (**criterion 2,
confirmed on calibrated hardware**), mid-greys do not shift, and the backdrop blur is correct. The
gradient check failed because the scene had been built stepped; section 4.3 restores a genuinely smooth
light-linear ramp and measures the banding instead of asking about it. The third run answered the two
remaining questions: **the A/B taste verdict** (§9.4) and **whether the extended region visibly bands**
(§9.6 — it does not, so dithering is insurance rather than a requirement).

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

This is a deliverable in its own right. The current status of every item is the "What remains
unverifiable" table at the top of this document, updated after the hardware runs; what follows is the
reasoning behind each one.

1. **DXGI HDR presentation on a real panel** — `SetColorSpace1`, `SetHDRMetaData`, and whether the
   compositor honours a `R10G10B10A2_UNORM` flip chain. Everything above white is unverified visually
   *by us*: the calls return `S_OK` here and the harness presents, but there is no panel. The user's
   own run is now the instrument for this, and section 9 records what it has said so far.
2. **Tone-mapping the compositor applies.** Windows tone-maps HDR content for the display's actual
   headroom; the operator is not ours and is not known. On a display that has had Windows HDR
   Calibration run, as the user's has, there is *also* an installed profile, so the mapping may be
   applied on top of what the panel does. Section 9 explains why the ladder measures this empirically
   rather than trying to read the profile.
3. **Average-brightness limiting / ABL.** A large 10x-white area will be dimmed by the panel and by
   the compositor in a way no offscreen render can predict. This is what the **two-area ladder** in
   section 9 was built for: small patches approach the small-window peak, large bars run into the
   sustained clamp, and the two merging points are the measurement.
4. **macOS EDR presentation.** The API exists and Kolvir already has a layer colour-space slot, but the
   only macOS machine available reports EDR headroom **1.000**, so nothing can be observed.
5. **Linux/Wayland colour management.** No stable protocol, no GTK4 support, and the only Linux GPU we
   could reach is llvmpipe with no `VK_EXT_swapchain_colorspace`.
6. **Windows GL and Linux GL at all** — no tier was measured, so the GL rows are inference.
7. **GPU fill-rate cost of any of the four formats** — *taken*, by the user, on an RTX 5090. Section 7
   has the numbers; the WARP table is kept beside them because the two disagree in an interesting way,
   and the 200-frame re-run with median and p95 is what replaces the preliminary 24-frame figures.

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

The offline scene is `spike-out/hdr/scene-*.png`: bars at 1×, 2×, 4× and 10× SDR white, a gradient that
goes from 0 to 10×, an 8× highlight, the same highlight under a 50% black scrim, a 4× bar and the same
bar scrimmed, and a backdrop blur over the blobs. **Pictures:**
`spike-out/hdr/scene-reinhard-P0.png` … `-P3.png` (tone-mapped) and
`spike-out/hdr/scene-clamped-P0.png` … `-P3.png` (what an SDR display does).

**Tone map for the pictures: Reinhard, `L/(1+L)` on linear light per channel**, then sRGB encode and
round — the same operator for all four, so the four pictures differ only where the stored light differs.

The hand-over window (`-- present`, section 9) carries the same material plus two things this section
needed and the first scene did not have: a **smooth ramp that is linear in light**, from 0 to 10× SDR
white, one column per pixel, with the harness rail marked on it — and the **A/B gradient pair** of
section 4.3, which is the only way to judge the taste cost of a linear working space side by side.

One note so the offline pictures are not misread: that scene's gradient band's **left half is an
ordinary `SKColor` gradient** and its **right half is sixteen discrete steps** from 1× to 10× SDR
white, because those are the only values whose brightness is known. Stepping in the right half is the
scene, not a pipeline; the pipeline question there is whether the steps are distinguishable at all. The
hand-over window's ramp has no steps by construction (section 4.3), so banding there is the pipeline's.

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

### 4.1.1 The same change, measured on a purpose-built pair — and the fix that works

Section 4.3's bars exist because the numbers above come from a scene that also carries stepped values,
which muddies them. The hand-over window now paints the same black→white gradient **four ways** into the
same linear F16 working surface, and prints all four midpoints from the surface itself:

| Bar | How it is drawn | 50% midpoint (× SDR white) |
|---|---|---|
| **A** | `SKShader` linear gradient over two `SKColor` stops, no colour space | **0.5015** |
| **B** | per-pixel: interpolate the sRGB-encoded value, then convert to the working space | **0.2156** |
| **C** | `SKShader.CreateLinearGradient(SKPoint, SKPoint, SKColorF[], sRGB, tileMode)` — the colour-space argument | **0.5015** |
| **D** | 17 stops pre-interpolated in sRGB, expressed in the working space's own units | **0.2157** |

A is what an ordinary `SKColor` gradient becomes in a linear working surface — no source change, no new
API, just what Skia does when the destination is linear. B is what today's 8-bit sRGB pipeline produces.
The gap is **2.33× in light**, a little over one stop, and it is the largest non-correctness consequence
of choosing P2.

**C is the finding that matters, because it is the obvious fix and it does not work.** SkiaSharp 4.154's
gradient factories do take a colour space:

```
SKPoint start, SKPoint end, SKColorF[] colors, SKColorSpace colorspace, SKShaderTileMode mode
```

Passing `SKColorSpace.CreateSrgb()` there looks like "interpolate in sRGB", and measured on a linear
destination it changes **nothing**: C reads **0.5015**, identical to A to four decimals. The argument
declares the *colours'* space, so Skia converts the stops into the destination and then interpolates in
the destination — which is the behaviour A already had. There is no interpolation-space parameter in this
API, so §8's "pin interpolation to sRGB" cannot be implemented as a one-argument change.

**D is the remedy that does work, and it is a toolkit-side change, not an API one.** Emit the ramp's
stops pre-interpolated in the encoded domain, converted into the working space's units; the shader then
interpolates between values that are already correct, and lands on B. Measured: **0.2157 against B's
0.2156.** The cost is stop count, measured as the worst deviation from the true sRGB curve anywhere along
the ramp:

| Stops | Worst deviation (× SDR white) | Worst deviation (8-bit sRGB codes) |
|---|---|---|
| 3 | 0.0845 | 33 |
| 5 | 0.0224 | 14 |
| 9 | 0.0058 | 5 |
| **17** (used in the window) | **0.0015** | **2** |
| 33 | 0.0004 | 1 |

So a default of 17 stops is within a code or two of exact, and 9 is within 5 codes; both are cheap in a
shader (stops are a small constant array, not per-pixel work). This is the shape the recommendation takes
in §8: the working space stays linear, and the factory the toolkit hands out pre-interpolates by default.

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

### 4.3 Banding, on a ramp that is smooth in light

The earlier scene's gradient was stepped by construction, which made the banding question unanswerable —
the user asked exactly that ("does it even have an SDR half anymore?"), and the answer was no. The
hand-over window now paints one **smooth** bar: 1152 columns, each a different value, linear in light
from 0 at the left edge to 10× SDR white at the right, so it crosses white one tenth of the way across
and spends nine tenths of its length in the extended region. The stepped bar sits underneath it,
labelled, purely as the reference for what a step looks like.

Banding is then a count, not an opinion: how many adjacent columns share an identical stored code.

| Pipeline | Region | Codes across the ramp | Longest flat run | Mean width per code |
|---|---|---|---|---|
| **P0** `Bgra8888` sRGB | 0 → 1× white | 116 over 115 px | 1 px | 1.0 px |
| **P0** | above white | **1** (clamped) | 1037 px | — |
| **P1** `Rgba1010102` PQ | 0 → 1× white | 115 over 115 px | 1 px | 1.0 px |
| **P1** | 1× → 6× white | 115 over 577 px | **9 px** | **5.02 px** |
| **P2** `RgbaF16` linear | 0 → 6× white | no two adjacent columns share a value | 1 px | — |

Three things follow, and the third is the one that matters:

1. **Below white, 10-bit PQ is as good as 8-bit sRGB** — both give one code per column over the ramp's
   SDR tenth, which is why P1's SDR fidelity was never the problem (section 3).
2. **Above white, 10-bit PQ gives about five pixels per code** on a light-linear ramp, with a worst run
   of nine. That is a real quantisation of the extended region: a ramp that climbs 1×→6× over 577 px
   has only 115 distinguishable levels in it. It is not usually visible as banding — one PQ code is
   roughly 0.2% of luminance — but it is 5× coarser than the same ramp below white, which is the
   opposite of what "10-bit HDR has more precision" suggests, and it is a property of the transfer
   function rather than of the bit depth.
3. **Float has no such limit anywhere in the range**: F16's spacing at 4× white is 0.00195 against a
   per-column step of 0.00868, so no two columns can collide. If a working space has to carry headroom,
   the only one of these encodings that carries it without quantising it is P2.

**The 5-px-per-code figure is the live case on the measured panel, not a hypothetical.** The panel's chain
answered the present-format question (§9.5) — **HDR10 PQ is presentable (`0x1`)**, so 10-bit PQ is *a* real
HDR present path there, and the 5.02 px-per-code quantisation above white is what a user of it will actually
see. **It was then judged by eye and found invisible at this scale** (§9.6), which is why the mitigation
below is offered as cheap insurance rather than as a requirement. What is *not* known is whether the other
path — scRGB — was available there, because the harness asked about the wrong colour-space enumerant and the
scRGB query (colour space **1**) has never been run; §9.5 records that correction in full.

- **Dither when converting to PQ if it is free to do so.** A ±0.5-code ordered dither (or error-diffusion
  at present) costs a few instructions per pixel and turns a plateau into noise the eye integrates, at the
  price of slight grain. On the measured panel the **un-dithered** path was acceptable by eye, so this is
  protection for panels that are less forgiving — not a fix for an observed defect. **The measurement above
  is the un-dithered case**: the harness converts with no dither so the quantisation is visible as a
  number rather than averaged away.
- **Nothing else changes**: the working space is still float and still does not quantise (third row of the
  table), so the dither is a property of the present conversion only.

**Windows offers a second, PQ-free present path** — an `R16G16B16A16_FLOAT` swap chain with
`DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709`, **scRGB**. It is float end to end, so it has no transfer function
to quantise the extended region, and a `RgbaF16` working surface goes into it with no conversion at all. It
is genuinely the better path where it exists. **Whether it exists on the panels measured here is unknown**:
that would be `CheckColorSpaceSupport(1)`, and it has not been asked (§9.5). That is why §8 treats it as the
first rung of a negotiated ladder rather than a preference: the rungs are tried against
`CheckColorSpaceSupport`, in order, and **rung 1 must ask about colour space 1**, whose answer on real
hardware is an open question rather than a measured one.

So the HDR10/PQ path and scRGB should be treated as two present options behind the same working space,
chosen by what the display and the swap chain support, exactly as section 8 suggests — and the banding
argument above is an argument about which present format to prefer **where both are available**, not about
whether headroom can be carried cleanly. It is worth saying plainly because it is the one measurement in
this section that could be read as a limit on HDR itself rather than on one way of transporting it. Whether
both are available on any panel measured here is **not known**: HDR10 was answered `0x1`, scRGB was never
asked (§9.5).

The hand-over window asks the question instead of leaving it as a suggestion: `CheckColorSpaceSupport` is
called for colour space **0, 10 and 12** and the three flags are printed together, so which rungs a given
machine has is a reading rather than an assumption — **with the caveat that `10` is the wrong enumerant for
scRGB and the middle column therefore tests a YCbCr space** (§9.5). The scRGB rung is provable on hardware
the moment that constant becomes `1`; on the WARP box here every one of the three reads `0x0`, which is what
a software adapter should say and is not evidence about a panel.

The rail matters here too: the ramp is clamped at the printed rail (6.00× on that machine), which is
why the last 40% of the bar is one flat value. That flattening is the harness, is labelled on the bar,
and is above every merging point section 9 measured.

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
each format. A hardware GPU would move these by an order of magnitude — section 7.1 shows that it does —
so only the **ratio** between formats is worth reading here. 2 warm-up frames then **200** measured
frames per cell, synchronous submit between frames; the table is the **median** total, with the p95 in
the log (`spike-out/RESULTS-perf.md`). The p95/median spread on this machine is 1.08–1.21, which is
why the medians are quoted rather than a mean.

`Win32D3D12Surface.ReportTimings` is the tier's own statistic, but the tier hard-codes
`SKColorType.Bgra8888` at `:716`, `:836` and `:841` and passes **no colour space**, so it can only ever
report P0. The formats were measured through the same device and the same `GRContext` instead.

| Scene | Size | P0 | P1 | P2 | P3 |
|---|---|---|---|---|---|
| fill-heavy (40 layered translucent rects) | 1920×1080 | 4.301 ms | 4.757 ms (**1.11×**) | 13.002 ms (**3.02×**) | 12.982 ms (**3.02×**) |
| page (a recorded demo page, drawn once) | 1920×1080 | 2.279 ms | 12.254 ms (**5.38×**) | 8.652 ms (**3.80×**) | 2.923 ms (**1.28×**) |
| fill-heavy | 3840×2160 | 15.526 ms | 18.801 ms (**1.21×**) | 49.719 ms (**3.20×**) | 49.897 ms (**3.21×**) |
| page | 3840×2160 | 7.604 ms | 47.597 ms (**6.26×**) | 36.564 ms (**4.81×**) | 10.409 ms (**1.37×**) |

- **P1 is nearly free to fill** (1.11–1.21×) — 4 bytes per pixel, and blending in PQ code space needs no
  per-pixel transform — but **expensive to draw a page into** (5.38–6.26×), because every 8-bit sRGB
  draw is colour-converted into PQ.
- **P2 and P3 cost 3.0–3.2× to fill**, which is the 8-byte-per-pixel bandwidth: twice the bytes to read
  and write.
- **P3 is the cheapest way to draw ordinary content into an extended surface** (1.28–1.37×) precisely
  because it does no colour management. **P2 is 3.8–4.8×** on the same scene because every 8-bit draw
  is converted sRGB→linear.
- Draw is 0.1–0.2 ms in every cell; all of the money is in submit, which is where WARP rasterises.

**A caution about run-to-run variance on WARP.** Re-running the same harness on the same machine moved
individual cells by up to 25% between the 24-frame mean of an earlier run and the 200-frame median of
this one (page 1920×1080 P1: 4.88× then 5.38×; fill-heavy 1920×1080 P2: 3.10× then 3.02×). Only
differences of a full multiple, and the ordering of the formats, should be believed from this machine.
The adapter line for the runs recorded here is `Microsoft Basic Render Driver — software (WARP)`, LUID
`0x0000000200005816`, `DXGI_ADAPTER_FLAG` `0x4`.

**What this cannot tell you:** whether a real GPU's fixed-function blend and its shader ALU absorb the
P2 conversion. **That number has now been taken, and it does.** Section 7.1 is the hardware run.

### 7.1 On hardware: RTX 5090, 2026-12-01

Run by the user on `SEVEN2023` with the device line
`NVIDIA GeForce RTX 5090 — hardware, LUID 0x000000000001E332, DXGI_ADAPTER_FLAG 0x0, key 10de-2b85-53031462`.
Same harness, 2 warm-up frames and 24 measured frames per cell, synchronous submit — the numbers are
total ms per frame, with the `vs P0` ratio in brackets.

| Scene | Size | P0 | P1 | P2 | P3 |
|---|---|---|---|---|---|
| fill-heavy | 1920×1080 | 0.24 ms | 0.61 ms (**2.58×**) | 0.33 ms (**1.40×**) | 0.29 ms (**1.21×**) |
| page | 1920×1080 | 0.11 ms | 0.13 ms (**1.26×**) | 0.11 ms (**1.05×**) | 0.39 ms (**3.65×**) |
| fill-heavy | 3840×2160 | 0.78 ms | 0.79 ms (**1.02×**) | 1.06 ms (**1.36×**) | 1.12 ms (**1.44×**) |
| page | 3840×2160 | 0.15 ms | 0.15 ms (**1.00×**) | 0.14 ms (**0.91×**) | 0.15 ms (**1.01×**) |

**The performance objection to P2 is dead.** On hardware, drawing ordinary 8-bit sRGB content into a
tagged linear F16 surface costs **1.05×** on a page at 1080p and **0.91×** at 4K — i.e. nothing — and
the worst case anywhere is **1.40×** on the fill-heavy scene at 1080p. WARP's 3.5–4.2× was the software
rasteriser, exactly as section 7.1's predecessor suspected. The threshold in section 8 was "if it is
more than about 1.5×, the answer moves": it is not.

Two honest cautions about that table, because the totals are 0.11–1.12 ms:

- **Several ratios are inside the timing noise.** P3 at 3.65× on the 1080p page and 1.01× at 4K is the
  giveaway — the same format, the same scene, a factor of three apart. P1's 2.58× fill at 1080p against
  1.02× at 4K is equally unstable. At these magnitudes a single 24-frame mean cannot separate a real
  cost from scheduler jitter.
- **P1's shape inverted.** On WARP, PQ was cheap to fill (1.23×) and expensive to draw a page into
  (4.88–6.10×); on the GPU it is the other way round (2.58× to fill at 1080p, 1.00–1.26× to draw a
  page). Whatever the cause — 10-bit unorm unpacking in the blender versus the shader — it means the
  WARP ordering was not predictive and should not be quoted as if it were.

**So the harness takes 200 frames per cell now and reports median and p95**, which is the method the
numbers above need. `spike-out/README-run.md` has the command; the re-run replaces this table rather
than sitting beside it.

**How to take that number on hardware.** `dotnet run --project spike/Kolvir.Spike.Hdr -c Release --
perf` runs the table and identifies the device it ran on — description, whether it is hardware or
**WARP**, the adapter LUID, the raw `DXGI_ADAPTER_FLAG`, and Kolvir's vendor-device key — so a hardware
run cannot be mistaken for another WARP run.

---

## 8. Recommendation

**Use P2 — `RgbaF16`, linear transfer, Rec.2020 primaries, tagged — as the working space. Use
`Rgba1010102` + PQ as a *present* format, not a working space, and interpolate gradients in sRGB by
default while keeping linear as an opt-in.**

That last clause is not a hedge: it is the measured answer to the only objection that survived contact
with a real display (section 9.4), and it is a toolkit-side default rather than a change to the working
space.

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
P3 trades exactly that for speed. It is not needed as an escape hatch either: section 7.1 shows P2 at
1.05× and 0.91× on a real GPU, so there is no speed to escape to.

**Why not P1**, in one more line: it is HDR10-correct on paper (Skia maps SDR white to 203 nits, which
is measured and is right), but a working space whose blend operator turns a scrim into a black hole, and
which shifts every pixel of every existing page by a code, is a wire format being used for the wrong job.

**Suggested shape of the change, when someone builds it:**

- Working surface: `RgbaF16` tagged linear Rec.2020, on every tier. Present converts once, at the end.
- **Present format: a negotiated ladder, asked of the swap chain and never assumed.** In preference order:
  1. **`R16G16B16A16_FLOAT` + `DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709` (scRGB)** where
     **`CheckColorSpaceSupport(1)`** reports it presentable — **note the 1: this report previously wrote
     10 here, which is `YCBCR_STUDIO_G22_LEFT_P2020`, and the answer to that question was never about
     scRGB** (§9.5). Float end to end, no transfer function to quantise the extended range (section 4.3),
     and no conversion from the working surface at all — at 8 bytes per pixel in the chain instead of 4
     (82.9 MiB → 165.8 MiB of swap chain at 4K, section 5). **Whether this rung is available on either
     measured panel is unknown**, and an implementation must ask rather than assume either way.
  2. **`R10G10B10A2_UNORM` + `DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020`** (HDR10 PQ) — **measured
     presentable on the real panels (`0x1`), so this is the rung with hardware behind it.** Dither at
     present (±0.5 code) as **cheap insurance**: the panel showed no visible banding without it (section
     9.6), so this guards displays less forgiving than that one rather than fixing an observed defect.
  3. **The 8-bit sRGB chain** — what four of the six tiers get anyway, and what every HDR-incapable display
     gets regardless.
  Metal takes `MTLPixelFormat.RGBA16Float` + an extended-linear layer colour space, which is rung 1.
- **Gradients: interpolate in sRGB by default, linear as an opt-in.** This is the one taste objection to a
  linear working surface, it is real (the 50% point of a black→white ramp moves from 21.6% to 50% of the
  bar — section 9.4 has the measured verdict), and it is fixable in the toolkit rather than in Skia:
  pre-interpolate the stops in the encoded domain and hand the shader values that are already correct
  (section 4.1.1, bar D). 17 stops is within ~2 codes of exact and draws in the same shader; linear
  interpolation stays available as an explicit choice, which is what a light-linear ramp or a physical
  falloff actually wants.
- Keep the 8-bit path behind one switch. It is the fallback on four tiers and on every HDR-incapable display.
- Offer over-white content as an extended `ColorF`-style encoded colour, never a shader in the
  destination space — section 1.1(c) shows the shader wraps 2.0 to zero in a 10-bit destination.

**What the gradient work costs in-tree.** `SKShader.CreateLinearGradient` appears **three times** in the
whole repository — `src/core/Kolvir/Controls/ColorPicker.cs:1128`,
`src/demo/Kolvir.Demo.App/DemoIcon.cs:40` and `src/demo/Kolvir.Demo.App/Pages/DemoPage.cs:378` — and each
of those is a gradient whose appearance would change with the working space. `ColorRamp` is *not* in that
list: it already takes an explicit `ColorSpace`, defaults to Oklab, and is unaffected. So "every gradient
in every app changes" was a fear about *consumers* of the toolkit, not about shipped code; the remedy is a
default on the gradient factory the toolkit hands out, applied at three call sites plus whatever a consumer
writes itself.

**The one measurement that would change this recommendation — taken, and it did not.** The GPU cost of
drawing 8-bit sRGB content into a tagged linear surface was the open question: on WARP it was 3.5–4.2×,
and if hardware had made it more than about 1.5× the answer would have moved to P3 or to a hybrid. On an
RTX 5090 it is **1.05× on a page at 1080p and 0.91× at 4K**, worst case 1.40× (section 7.1). The
recommendation stands unchanged and the caveat is withdrawn.

### 8.1 What the real panel changes about *how* headroom is exposed

Section 9 measured the first real panel in this spike: an Odyssey QD-OLED G8, whose effective ceiling for
the areas the ladder lights is **≈2.0× SDR white, about 406 nits — one stop of headroom**, merging at
4.00× in both the small-area and large-area rows. Three consequences for whatever ships:

1. **Headroom is measured per display, never assumed.** 2.0× is a fifth of that panel's marketing figure
   and below every advertised number either panel gave — 390 and 430 nits from `GetDesc1` on the two
   panels, against a marketing claim of 1000. A constant baked into the toolkit (1000
   nits, 4.926×, "HDR is 10× white") would have been wrong by 2.5× on the very display the user is
   judging this on, and wrong in the direction that clips content early. Whatever carries the working
   surface's headroom to the tone mapper should be a number read from the display at start-up and
   re-read when the display mode changes — with the ladder as the way to check it.
2. **Two peaks were expected, and this machine reports one.** The sector defines `MaxLuminance` (small
   patch) and `MaxFullFrameLuminance` (sustained), and the gap between them is supposed to be the panel's
   whole average-brightness story. On all three displays this harness has read, **`MaxLuminance` equals
   `MaxFullFrameLuminance` exactly** — this driver exposes no average-brightness information at all. The
   harness still prints both and clamps above both, because other drivers do report a gap, but **no
   conclusion in this report may rest on `GetDesc1` distinguishing the two**: on this machine it does not.
   The instrument for that question is the two-area ladder, and what it measured was a *flat clip* between
   11.6% and 21.8% window coverage — the same merge point for the small and large rows.
3. **Clamping above the ceiling is not optional.** Because the panel's ceiling is only one stop above
   white, content that ignores headroom does not merely fail to be brighter — it flattens a 4× bar onto
   its 2× scrimmed twin, which is precisely what the user saw and what section 9.2 now measures instead
   of arguing about.
4. **A wall at the ceiling is itself visible, so the tone map has to be a knee — and it has to be aimed
   at the knee.** Handing a display content that goes to 8× when it can show 2× does not degrade
   gracefully: the display (or Windows) clips it, the clip has an edge, and that edge is drawn on the
   picture. Section 9.7 measured the shape of that edge — a dark ring at the border of every blurred dot
   whose content crosses the ceiling, at a radius that tracks the dot's *brightness* rather than its
   geometry, and absent below the ceiling (§9.7.2 has the row-by-row fit). It is the headroom finding
   showing up as an artefact in shipped content, and it says the toolkit owes two things together: **the
   measured ceiling**, and **a shoulder that approaches it without reaching it** rather than a clamp.
   The shoulder is the identity below half the ceiling, has slope 1 at the join and is asymptotic at the
   ceiling; on the reported 2.12× it costs **0.368× at the ceiling and nothing at all below 1.06×**, so the
   SDR range an ordinary `SKColor` control occupies is untouched to the last bit (criterion 2, again by
   construction rather than by hope). **The rule, and the property that makes it safe:** *fit the knee at the
   advertised peak, because an asymptotic approach then never reaches it* — so it never engages the clamp,
   whatever shape that clamp has and wherever exactly it starts. **The descriptor's accuracy governs how much
   headroom is wasted, not whether a contour appears.** That is what makes the rule robust to `MaxLuminance`
   being approximate: a number that is too high flattens highlights sooner than necessary, and cannot bring
   the artefact back. The measured backstop is that on `DISPLAY3` the contour appears **only** in the mode that
   ships today and **every** shoulder — at 2.12×, 1.59× and 1.25× — removes it (§9.7.3).

   The shape on `DISPLAY3`, as far as the eye can tell, is **a clip with a narrow knee** — flat to the centre
   of the disc with a short graded band at the contour (§9.7.3, reported with low confidence and not
   instrumented). That is the *worst* case for predicting from a descriptor and the best case for the rule
   above: a narrow knee is exactly what no capability query can report and exactly what an asymptotic approach
   cannot disturb.

   The defensive part is about *whether* to apply a shoulder at all, and it has to be defensive because the
   behaviour is not in any API: `DISPLAY1` reports 1.92×, is handed the same 6.00× content, compresses it just
   as hard, and draws **no contour in any state, including no curve** — its mapping is a smooth roll-off
   rather than a corner. Two panels, two shapes. So:

   > **Never hand a display content above its advertised peak**, because the capability query cannot tell you
   > which panels will turn an over-range crossing into a visible edge, and the artefact lands in shipped
   > content (the frost draws it).

   The cost of obeying it is measured: at the reported peak an sRGB white comes out at **0.9992× on the 1.92×
   panel and 1.0000× on the 2.12× panel** — untouched to within 0.08 % — while a 6.00× core is flattened to
   **1.915× and 2.110×**, the top two and a half stops squeezed into less than one. That flattening is the
   price of no contour, and it is the only price available. The probe states (`T` 3 and 4) put their knee below
   SDR white and dim ordinary content by **4.8 % and 9.3 %**; they bracket where the contour dies and are **not
   shipping configurations**. `T` step 2 (1.5× the peak) is an optional extra, not a decision input.
5. **Ask the adapter that owns the output, not the one the device was created on.** Section 9.2.1: this
   machine's device sits on adapter 2, which reports no outputs, while every display lives on adapter 0 of
   the same GPU. A capability query written against the device's own adapter returns "no outputs" and
   concludes the display cannot describe itself — which is exactly the wrong conclusion, arrived at
   honestly. The rule is one sentence: **enumerate every adapter, find the output whose monitor matches the
   window, and read the capability from the adapter that owns that output.**

None of this changes the P2 recommendation: it changes the *contract* around it. The working space has
to carry headroom that float holds without quantising (section 4.3), and the tone mapper has to approach
a measured rail with a knee rather than a wall — the rail being the peak the capability query reports,
which §9.7.2 shows is where the bend actually is.

---

## 9. The real panel: what it said, and what the harness now measures

**The panel is a Samsung Odyssey QD-OLED G8 (G81SF).** Its advertised 1000 nits is a *small-window*
figure — the manufacturer number is taken on a patch of roughly 3% average picture level — and a QD-OLED
dims as more of the screen lights up, so the sustained ceiling on a screen lit like a dialog box is far
lower, typically 250–400 nits. **Windows HDR Calibration has been run on it**, so an installed profile
may be tone-mapping HDR content into a calibrated range on top of whatever the panel itself does.

That last point is why this section measures rather than reads: `IDXGIOutput6::GetDesc1` is the honest
view an application gets, and the harness prints it, but **on a calibrated display the effective ceiling
can sit below what `GetDesc1` claims**. The ladder's merging points are the ground truth; everything the
harness prints about the display is context for reading them.

### 9.1 The observations, and which of them were the harness's fault

The user's three reports, verbatim, resolved one by one:

| Observation | Verdict |
|---|---|
| "when I hit H ... it switches to what looks like a more intense HDR appearance about a second later" | **Expected, not a defect.** Entering HDR is two stages — DXGI switches the chain and DWM/panel complete the mode change. Only the settled state is a valid sample. The harness now polls the output's `ColorSpace` every 120 ms for 4 s after every switch, repaints on each change and prints each transition with a timestamp, so the second stage is a printed time rather than a memory. |
| "once it gets above SDR white ... it looks like it gets brighter in steps" | **By construction.** The gradient is a series of discrete measured multiples, not a continuous ramp — 16 in the first build, 48 now, and labelled in the scene itself so it cannot be read as banding. |
| "about halfway through the HDR zone of the gradient ... it looks like it's at maximum brightness" | **The harness's fault, and now fixed.** The first build clamped the identity tone map at 4.926× = 1000 nits, which on a 1×→10× ramp is 44% of the way across: the flattening was our assumed peak, not the panel. The clamp is now a rail at 1.15× the larger of the panel's two reported peaks and never below 6.00×, printed at start-up, and deliberately above the ladder's top of 5.00× so the ladder cannot be measuring the harness. |
| "the 4× 50% scrim ... doesn't look 50% dimmer to me" | **Correct, and the number agrees.** The working surface holds 1.990 of 3.998 under the scrim — 49.8% of the light, exactly half. Perceived brightness is not proportional to luminance, so half the light reads as about one stop, not as "half as bright". Nothing to fix. |
| "under the brighter HDR appearance, both the 4× 50% scrim and the regular 4× bar look identical" | **Explained by the display's sustained clamp — this is the one that needed investigating, and it is not a compositing error.** Section 9.2 is how it is measured, and it came back at 4.00×. |

**Why "both look identical" is most likely correct behaviour.** A 4× bar is 812 nits and its scrimmed
twin is 406. If the panel's effective ceiling for a large lit area is at or below ~400 nits — which is
exactly the range a QD-OLED sustains, and lower still with a calibration profile in the path — then
*both* bars are pinned to the same output and looking identical is the right answer. What rules out a
fault in our pipeline is the measurement taken **before** any present conversion: the working surface
holds 1.990 for the twin against 3.998 for the bar, i.e. exactly half, in all four pipelines. A
compositing bug would have to be in the working surface to change that number, and it does not.

### 9.1.1 The four settle-state checks, as measured

Run after the display settled, on the calibrated panel, with HDR on. These are the criteria the
decision was set against, so they are recorded as pass/fail rather than as a plan:

| Check | Result | What it establishes |
|---|---|---|
| SDR control strip looks the same in HDR mode and in SDR mode | **PASS** | **Criterion 2, on a real calibrated panel.** A strip built entirely from ordinary `SKColor` draws through the same scene, same source, and reads the same in both present paths. Ordinary controls need no source change and do not shift colour when the mode changes. |
| Mid-greys identical between the two modes | **PASS** | Primaries and white point are applied once. A double conversion (working → PQ → panel → back, or sRGB tagging applied twice) would move mid-grey first and most visibly; it does not move at all. |
| Backdrop blur over bright content reads correctly | **PASS** | The blur runs over the linear working surface and survives present conversion in both modes. A working space with a broken blend operator would smear this the way P1's scrim does (section 4.2). |
| The gradient has steps | **FAIL, and it was the harness's** | The ramp had been replaced with 48 discrete multiples, so the banding question — and the "does it still have an SDR half?" question — could not be answered. Both are restored in section 4.3: a smooth light-linear ramp that crosses white one tenth of the way across, with the stepped bar kept beside it, labelled, as the reference. |

Two of those checks are worth more than any number in this document: the control strip and the
mid-greys are the two places where a colour-management mistake shows up **without** anybody needing to
know what to look for, and both came back clean on the only hardware in this spike that has a real HDR
panel and an installed calibration profile.

### 9.2 The two-area ladder, and the four numbers to report

> **Measured, 2026-12-01, on the user's machine (RTX 5090 + Odyssey G8).** Both rows merged at
> **4.00×**. So:
>
> - a 4.00× bar is **812 nits** and its 50% twin is **406 nits**, and they became indistinguishable
>   there — the display's effective ceiling for those areas is **at or below ≈406 nits = 2.0× SDR
>   white**, which is **about one stop of headroom**;
> - the two rows merged **at the same place** (small-area 14.5%…21.8% coverage vs large-area), so
>   between those coverages the mapping behaves as a **flat clip** rather than a gradual ABL dim-down;
> - that ceiling is **a fifth of the G8's 1000-nit marketing figure** and well below anything `GetDesc1`
>   or the EDID would have claimed, which is the concrete argument in section 8.1 for a measured rail;
> - the rail on that run was the harness floor of **6.00×** (the display read failed, section 9.3), and
>   4.00× merged comfortably below it — which is what proves the harness was not the thing clamping.

**And the ceiling has a visible shape when it is crossed by smooth content.** A blur of a bright disc reads
about half its core at the disc's own edge, so on a display clipping at ≈2× the contour where the blurred
content crosses that ceiling is a ring — with the right brightness in the middle and the right colour
outside it. Section 9.7 measured where each labelled blob's blur crosses 2.0× and predicts which dots
should show a ring and how far outside their edge it should sit. If the second monitor shows exactly that,
it is the ≈2× ceiling drawn as a picture: the first *visual* consequence of measured headroom, and a good
argument for clamps that follow the display rather than a constant.

#### 9.2.1 The second run: two HDR panels side by side, measured by `GetDesc1`

With both HDR monitors attached, `ProbeAll` read every output on every adapter:

| Output | `MaxLuminance` | `MaxFullFrame` | ratio | bits | colour space | ceiling at 203 nits |
|---|---|---|---|---|---|---|
| `\\.\DISPLAY1` | **390 nits** | 390 nits | 1.00 | 10 | HDR10 PQ | **1.92×** |
| `\\.\DISPLAY3` | **430 nits** | 430 nits | 1.00 | 10 | HDR10 PQ | **2.12×** |

(Both HDR panels on the machine. Which friendly name sits on which output is in the transcript the harness
prints — it resolves the monitor name per output — and it is deliberately not asserted here: the two rows
above are the two numbers, and the ladder merge of 4.00× (an upper bound of ≈406 nits within one 0.25×
step) is consistent with either of them.)

**The convention behind the last column, once, because it is the thing a reader will otherwise take for a
bug.** Every "multiple of SDR white" in this report is against **203 nits**, BT.2408's HDR10 reference
white — the value step 1.2 measured Skia using (an sRGB white lands at PQ code 593 = 203 cd/m²). That is
*not* the same number as the per-display **SDR white level**, which Windows reports per display path and
which the transcript prints as three different values (204, 80, 188 nits) for three different paths; those
describe where Windows puts SDR white *on each path*, and are a separate quantity. So 390/203 = 1.92× and
430/203 = 2.12×, and neither is 390/204. Using the path's own SDR white instead would move the multiples by
a percent or two — well inside every conclusion here, which is why the convention is stated rather than
switched.

**Three things this run settles about how a capability query has to be written:**

1. **The second panel does present PQ**, and its own ceiling is *different* from the first: 2.12× against
   1.92×, a 10 % difference between two panels on the same machine. That is the "measured headroom, not a
   constant" conclusion in one line, from `GetDesc1` rather than from ring geometry.
2. **`MaxLuminance == MaxFullFrameLuminance` exactly, on all three displays this harness has read.** This
   driver exposes **no average-brightness information at all**, so nothing in the transcript supports a
   claim that `GetDesc1` distinguishes small-patch from full-frame behaviour. The two-peaks discussion
   earlier in this report is therefore **unsupported by data on this machine**: the only ABL evidence
   available is behavioural, and it is the two-area ladder, which merged at 4.00× on *both* rows — i.e. it
   saw a flat clip rather than a gradual dim-down. The ladder is the instrument for that question; the
   descriptor is not.
3. **The adapter that owns the output is not always the adapter the device was created on.** On this
   machine the device was created on adapter 2 (LUID `0x1E332`), which reports **no outputs**, while every
   output lives on adapter 0 (LUID `0x14441`) — the same physical GPU, two adapter instances. That is
   precisely why the earlier build's `EnumOutputs` returned nothing, and it generalises: **the capability
   lookup must go through the adapter that owns the output, never through the adapter the device was
   created on.** An implementation that asks the device's own adapter will get "no outputs" on plenty of
   machines, and then correctly conclude that the display cannot describe itself. Section 8 carries this as
   a design rule.

**And the ring is where those two ceilings meet a smooth gradient** — see §9.7, where the same blob row is
matched against both panels' ceilings row by row, and where the arithmetic for the 4× blob lands 1 % under
`\\.\DISPLAY3`'s ceiling.

The scene builds the clipping ladder **twice**, because one ladder measures one of the two peaks and
silently pretends to measure the other:

- **small-area row** — seventeen 64×64 patches stepping 1.00× to 5.00× in 0.25× steps. Small enough to
  approach the *small-window* peak.
- **large-area row** — the same seventeen values as 64-px-wide, 120-px-tall bars across the window, so
  most of the window is lit and the *sustained* clamp is engaged. (The rows light **11.6%** and
  **21.8%** of the window respectively, counted against the whole window including the control strip as
  average picture level requires; the earlier build divided by the scene panel alone and so printed
  14.5%/27.2%. Neither is a full-screen white field, so the large row engages the clamp without reaching
  a true full-field limit, and a maximised window would push it further.)

Every bar has a **50% black scrim twin directly beneath it**, carrying half the light. That turns a
judgement into four numbers:

| Reading | What it measures |
|---|---|
| small row: where a patch merges with its neighbour | the **small-window peak** (that multiple × 203 nits) |
| small row: where a patch merges with its scrimmed twin | **half** the small-window peak (a cross-check on the line above) |
| large row: where a bar merges with its neighbour | the **sustained ceiling** |
| large row: where a bar merges with its scrimmed twin | **half** the sustained ceiling |

**How to read the pair of pairs:**

- **If the small row merges later than the large row**, average-brightness limiting and tone mapping are
  both present and now quantified — the gap between the two is the ABL story, and it should be roughly
  the ratio of `MaxLuminance` to `MaxFullFrameLuminance` printed above.
- **If both rows merge in the same place**, the panel is behaving like a flat clip and the
  interpretation is simpler.
- **If a scrimmed twin disappears while its bar is still distinguishable** at low multiples, that is
  *not* clipping: something is re-mapping the scrim and it is a real bug worth chasing. The two
  comparisons per row are what separate that case from plain clipping.

### 9.3 What the harness reads, and how the read is trusted

**The first hand-over run's display read failed, and both symptoms were its own fault.** It printed
"`IDXGIAdapter1::EnumOutputs` returned no outputs" — so the panel was never asked — and then printed
`watching the display's reported colour space for 4 s (currently DXGI_COLOR_SPACE_TYPE -1)`, which is a
poll reporting a value that is not a colour space. Both are fixed, and the fixes are the interesting
part because they are what a real implementation would have to do:

- **Output discovery swept every adapter, not one.** The first version asked `EnumOutputs` only on the
  adapter the device was created on, which is exactly where a display is least likely to be found on a
  multi-adapter machine. The harness now enumerates `IDXGIFactory1::EnumAdapters1` (slot 12) to
  exhaustion, and for each adapter prints its description, LUID, `VendorId`/`DeviceId` and **every**
  output with its device name, size, position and attachment state — so a failure to find the display
  is diagnosed by what *was* there rather than by what was missing. It then selects the output by
  matching `MonitorFromWindow` → `GetMonitorInfo`'s `\\.\DISPLAYn` against `DXGI_OUTPUT_DESC.DeviceName`,
  falling back to the monitor handle, then to our own adapter, then to anything — and **prints which
  rule fired**, so a wrong choice cannot pass silently.
- **The colour-space poll now fails visibly.** A read returns either a real `DXGI_COLOR_SPACE_TYPE` with
  its name, or the `HRESULT` and its symbolic name (`DXGI_ERROR_DEVICE_REMOVED`, `E_ACCESSDENIED`, …).
  When the output was never identified, it prints that there is no watch instead of pretending to run
  one. `-1` can no longer be printed as if it were a reading.
- **An EDID fallback that needs no DXGI at all.** The harness reads
  `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\*\*\Device Parameters\EDID`, parses the base block for the
  monitor name and the CTA-861 extension's **HDR Static Metadata Data Block** (extended tag `0x06`) for
  `desired_content_max_luminance` (`code × 50` nits), `desired_content_max_frame_avg_luminance`,
  `desired_content_min_luminance` (`max × (code/255)²`) and the offered EOTFs. Every luminance number in
  the report is labelled with its **source** — DXGI, EDID, or the harness floor — because they are not
  equally trustworthy: DXGI is what Windows currently believes, EDID is what the panel advertised at the
  factory, and the floor is what the ladder runs with when nothing answers.

**A real defect found in shipped code, by printing both readings at once.** The device layer reported
this machine's adapter as LUID `0x0000000200005816` with `Flags 0x4`; reading `DXGI_ADAPTER_DESC1`
directly gives LUID `0x0000000000005816` with `Flags 0x2` (`DXGI_ADAPTER_FLAG_SOFTWARE`, which is right
for WARP). The cause is a mis-declared structure in
`src/backends/Kolvir.Backend.Win32/Win32D3D12Interop.cs`, and the defect is an **offset shift of four
bytes**, not a size change:

```csharp
public long AdapterLuidLow;   // 8 bytes where the SDK's LUID is two 4-byte fields
public uint AdapterLuidHigh;  // therefore sits at 304, which is the real Flags
public uint Flags;            // therefore sits at 308, which DXGI never writes
```

Measured rather than reasoned from the declaration, by building both variants and printing `sizeof` and
`Marshal.OffsetOf` for each:

| Layout | `sizeof` | LUID low | LUID high | `Flags` |
|---|---|---|---|---|
| as shipped (`long` + `uint` + `uint`) | **312** | 296 | **304** | **308** |
| the SDK's (`LUID` + `uint`) | **312** | 296 | 300 | **304** |

**The size is 312 both ways** — the `long`'s extra four bytes fit inside the trailing padding, which is
exactly why nobody noticed — so a size check would have passed. What differs is where two fields land:
the shipped `AdapterLuidHigh` therefore reads the real `Flags`, and the shipped `Flags` reads the four
bytes DXGI never writes. On this machine that is `0x4` from unwritten padding where the real value is
`0x2`.

**This is very likely what broke the previous run's display enumeration.** The earlier harness matched
adapters by LUID, and the LUID it was given is `(realFlags << 32) | realLow` — a value that can only
match a real adapter when both the true high word and the flags happen to be zero. A wrong LUID selects
the wrong adapter (or none), and then asks that adapter for outputs it does not own, which is precisely
the reported symptom: `IDXGIAdapter1::EnumOutputs` returning nothing on a machine with a working display.
The new sweep shows the shape of it directly — on this box the display hangs off the adapter whose
correct LUID is `0x0000000000005816`, and the interop's `0x0000000200005816` matches **no row of the
adapter table at all**. So "a four-byte offset in the interop's adapter description broke display
enumeration" is the accurate sentence; "the display could not be asked" was one layer too kind to
ourselves.

Two consequences beyond this harness, both of which outlive the spike:

1. **`IsSoftwareAdapter` is reading padding, not `Flags`.** Kolvir's refusal of software adapters — the
   rule that decides whether an adapter is acceptable at all — is evaluated on memory DXGI never writes.
   On this box it read `0x4` where the true value is `0x2`, i.e. it would have called a WARP adapter
   *not* software had the distinction mattered at that point. The `-- perf` device line inherits the same
   wrong number.
2. **Any future display-path match by LUID inherits the same four-byte shift**, as does anything else
   reading `Flags`, `SubSysId` or any field at or after the LUID.

It is not in the spike's scope to change — nothing under `src/` does, and the fix is being landed as its
own pull request elsewhere rather than duplicated on this branch. It is reported here because it was
found by measurement, it affects the hand-over path directly, and it is a one-field change with a
non-obvious symptom. The harness now reads the structure with the correct layout and uses **that** LUID
for the display-config match.

**What is still verified by construction rather than by guess:** `IDXGIOutput6::GetDesc1` is called with
**slot 27**, checked twice —

- from the 10.0.26100 SDK headers — `IDXGIOutput` declares 12 methods, `IDXGIOutput1` 4, and
  `IDXGIOutput2`…`IDXGIOutput5` one each, with `IDXGIOutput6::GetDesc1` first on its own interface, so
  `3 + 4 + 12 + 4 + 1 + 1 + 1 + 1 = 27`;
- by applying the same count to three constants that already work in production —
  `SlotAdapterEnumOutputs = 7`, `SlotOutputGetDesc = 7`, `SlotAdapterGetDesc1 = 10` — all three of which
  it reproduces exactly. A counting method that gets three known-good slots right is worth using for the
  fourth.

Struct sizes are checked at run time and the call is refused rather than attempted if they are wrong:
`DXGI_OUTPUT_DESC1` must be 152 bytes and `DISPLAYCONFIG_PATH_INFO` 72. The harness prints
`MaxLuminance`, `MaxFullFrameLuminance`, `MinLuminance`, `ColorSpace`, `BitsPerColor`, both peaks as
multiples of SDR white and their ratio, all four chromaticities, and — through
`DisplayConfigGetDeviceInfo(DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL)` — **what Windows thinks SDR
white is on that display**, which is what decides how many multiples actually remain above white once
the OS has mapped them.

### 9.3.1 The EDID path, and why "not found" is not a panel's claim

**The six-monitor run is the finding: the block walker found nothing where it certainly should have.**
Across six monitors on the machine — including an Odyssey G81SF and a `SAM7CA3`, both of which advertise
CTA-861 HDR static metadata — the EDID path reported no HDR block for every one. Two things follow, and
they are both now fixed rather than worked around:

- **The walker had a real bug.** The data-block collection was walked to `offset + 127`, past the point
  where the detailed timing descriptors begin. CTA-861 byte 2 of the extension is that boundary, and it is
  now used as the end. The check for a block declared with no data blocks (`byte 2` outside 4…127) is
  separate, so a legally empty extension is no longer confused with a malformed one.
- **The likelier cause is truncation, and the harness now says which it is.** Windows frequently stores
  only the 128-byte base block in `Device Parameters\EDID`. A CTA-861 HDR block lives in an *extension*, so
  in that case the honest statement is not "the monitor declares nothing" but "the extension that carries
  the declaration is not in the registry". The report line now reads, verbatim on this machine's
  synthetic test: **"Windows stored only 128 bytes of EDID though it declares 1 extension block(s), so
  extension 1 — which is where a CTA-861 HDR block would be — is not in the registry"**. The EDID table
  gained `Bytes` and `Extensions` columns so the truncation is visible at a glance, and `not found`
  replaced a phrase that could be misread as a panel statement.

**And the parser is now proved where no HDR panel exists**, by running two synthetic EDIDs through the
same code path: a 256-byte EDID with an HDR block parses as **1000 nits max, 400 nits frame average, 1
extension**; the same EDID truncated to 128 bytes parses as the truncation message above. So the walker is
verified and the *registry* is the open question, which is the correct division: the parser is
self-checked, the stored blobs are not.

**Consequence for the report: no advertised figure here comes from EDID.** Every luminance used for a rail
or a comparison is `IDXGIOutput6::GetDesc1`'s, which did answer on both HDR panels (§9.2.1). The EDID path
stays in the harness as a fallback and as a diagnostic, labelled as untrusted.

### 9.4 The taste question, answered — and the arithmetic behind the answer

The A/B pair was the one thing in this spike no measurement could settle, so it went to the panel's owner.
The answer, verbatim:

> "B looks like a more smooth gradient from black to white, the middle of that gradient looks like 50 %
> gray. A goes from black to middle gray within the first 10-20 % of the bar, and then spends the rest of
> the bar crawling up the bright part of the gradient ramp."

That is a decisive vote against A, and it is **the arithmetic**, not an impression:

- sRGB 50 % grey is linear **0.2158** (measured 0.2156 in the working surface, bar B).
- So on a ramp interpolated in light, the *perceptually* half-way point sits at **21.6 % along the bar**.
- The user reported the perceptual midpoint inside "the first 10–20 % of the bar". The predicted 21.6 %
  is within the width of the observation; A is physically linear and perceptually wrong, which is exactly
  what an interpolation in light must be for a black→white ramp.

**So linear F16 as a working space is not the thing being rejected — linear *interpolation of every
gradient* is, and that is separable.** Section 4.1.1 measured the fix: the colour-space argument on
`SKShader.CreateLinearGradient` does **not** do it (bar C reads 0.5015, identical to A), but
pre-interpolating the stops in the encoded domain and handing the shader values that are already correct
reproduces B exactly (bar D reads 0.2157 against B's 0.2156) for 17 stops and a worst-case error of about
two 8-bit codes. That is a default on the factory the toolkit hands out, at three call sites in-tree, and
it is what §8 now recommends: **linear working space, sRGB gradient interpolation by default, linear
available as an opt-in.**

### 9.5 The present-format question: what was actually asked, and what that turned out to mean

`CheckColorSpaceSupport` on the panel's chain, reported by the user:

| Colour space | Flags | Presentable |
|---|---|---|
| 0 `RGB_FULL_G22_NONE_P709` | `0x1` | yes |
| **12 `RGB_FULL_G2084_NONE_P2020` (HDR10 PQ)** | **`0x1`** | **yes** |
| 10 — queried, **but this is `YCBCR_STUDIO_G22_LEFT_P2020`, not scRGB** | `0x0` | not presentable, and not a question about scRGB |

**Correction, and it is the kind this report exists to make against itself.** The harness asked about
**colour space 10** and the report read the answer as scRGB being refused. It is not: in
`dxgicommon.h` (SDK 10.0.26100.0),

```
RGB_FULL_G22_NONE_P709      = 0
RGB_FULL_G10_NONE_P709      = 1    // scRGB
YCBCR_STUDIO_G22_LEFT_P2020 = 10
RGB_FULL_G2084_NONE_P2020   = 12
```

so `10` is a **YCbCr studio-gamma P2020** space, and the question asked of an RGB desktop flip chain was
whether that was presentable. `0x0` was the only answer available, and it says nothing about scRGB.

**What survives, stated precisely:**

- **HDR10 PQ (`12`) is presentable — `0x1`. That finding is real** and stands.
- **The scRGB question — colour space 1 — has never been asked.** Nothing in this report measured the
  panel's or the compositor's support for `R16G16B16A16_FLOAT` + `RGB_FULL_G10_NONE_P709`, and nothing in
  it should be read as saying that path was tried and refused. It is **unknown**, not unavailable.
- The harness still queries `10` where it should query `1`; that is a one-constant fix, deliberately not
  made here because the spike's branch is a record rather than a work in progress and re-running it on a
  WARP adapter with no HDR display would answer a different question than a real panel does.

**What this changes in the recommendation: the ladder's order is a design choice, not a measured one.**
§8 puts scRGB first because it is the only present format with no transfer function to quantise (#4.3
measures that advantage at source), and because a working surface that is already linear F16 needs no
conversion to feed it. That reasoning stands on its own; what it does not have is a hardware answer to
"does `CheckColorSpaceSupport(1)` say `0x1` on this machine", and §8 now says so at rung 1 — **the rung
must ask about colour space 1, and its answer is unknown until someone asks on hardware.**

**The candour is the point.** This is the **second** time in the spike that a wrong constant produced a
confident wrong conclusion — the first was `DXGI_ADAPTER_DESC1`'s field layout (§9.3), where a
mis-declared `LUID` shifted every field after it. Both were caught by **reading the SDK header**, not by
any test: nothing in the harness could notice that it was asking the wrong question or reading the wrong
offset, because a plausible-looking answer to a wrong question is indistinguishable from a right one.
That is the argument for the layout and enum-name assertions the implementation branches now carry — assert
the size and the offset you expect, name the enumerant you mean, and let the build fail rather than the
report succeed.

### 9.6 The last question, answered: the ramp does not band, and the ramp is not the test
The question was whether the extended region's quantisation is *visible*, which no pixels-per-code figure
can say. The answer, from the panel:

> **No visible banding on the "SMOOTH RAMP" bar.** Banding is visible on the "DISCRETE" bar, and the
> smooth gradient "does look like the A interpolated in light bar — the darker part is all in the first
> 20% of the bar."

Three records, one of them a correction to this document:

1. **The 5.02 px-per-code figure is real at the sample level and not visible at this scale on a QD-OLED.**
   So dithering is **downgraded from a requirement to cheap insurance**: ±0.5 code at present costs a few
   instructions and protects panels that are less forgiving than this one, but **the un-dithered PQ path
   was judged acceptable by eye on real hardware** and the recommendation no longer claims dithering is
   necessary. §4.3 is amended to say so.
2. **The banding on the "DISCRETE" bar is by construction.** It is a stepped reference — 48 discrete
   multiples — drawn so there is a visible example of what a step looks like. It is not a defect and not a
   measurement of the pipeline.
3. **The smooth ramp looking like bar A is also by construction, and this document had not said so.**
   That bar is defined as a ramp **linear in light**, which is precisely why it carries the perceptual
   front-loading the user describes: half the light is reached in the first half of its *length*, and the
   perceptual mid-grey arrives at 10% of the bar. It exists as the **banding vehicle** — a long, smooth,
   quantisation-sensitive ramp that crosses white a tenth of the way across — and it is **not** the
   interpolation test. The interpolation test is A vs B vs D in §4.1.1, and its verdict is in §9.4.

That closes every question this spike opened. What it cannot close is in the list at the top of this
document.

### 9.7 The dark ring on the second monitor: measured, and not reproducible in our pixels

The user has a second HDR monitor and reported, precisely: over the blurred dots, "a ring of darker blue
around the actual border of the underlying dot that was blurred. The center of the dot looks right, then
there's the darker ring, and then the outside of the blur looks right." A phone photo confirmed the shape
and showed the frame also containing sharp, unblurred dots, a hard vertical boundary where the blur region
ends, and a saturated bar — none of which showed a halo.

**A dark ring at the source shape's edge, with core and far field correct, is an overshoot signature**, and
exactly two things produce it: a filter with a negative lobe near the edge (Lanczos, bicubic — not a
Gaussian), or alpha handled the wrong way round (premultiplied data filtered as if straight, or
premultiplied twice). Either would be ours, and the second would be a defect in shipped code, because the
same mechanism draws Kolvir's frost.

So it was measured rather than argued about. The harness now draws a bright disc (4× SDR white) on the
neutral field, applies the blur three ways, into premultiplied and unpremultiplied F16 surfaces, at
12 px radius and at 50 % alpha, and prints the stored values across the disc's own edge — offset 0 is the
edge, negative is inside, positive is the field:

| Configuration | Core (offset −6) | At the edge (0) | Field (offset +12) | Dip below the field |
|---|---|---|---|---|
| image filter, premultiplied | 0.6782 | 0.5249 | 0.2766 | **none** |
| image filter, unpremultiplied | 0.6782 | 0.5249 | 0.2766 | **none** |
| `Backdrop` layer, premultiplied | 0.9146 | 0.6836 | 0.3259 | **none** |
| `Backdrop` layer, unpremultiplied | 0.9146 | 0.6836 | 0.3259 | **none** |
| `Backdrop` layer, **no blur**, premultiplied | 1.4053 | 0.1876 | 0.1876 | none (a hard step) |
| `Backdrop` layer, **no blur**, unpremultiplied | 1.4053 | 0.1876 | 0.1876 | none (a hard step) |
| `Backdrop` layer, premultiplied, **50 % alpha** | 0.5508 | 0.4355 | 0.2566 | **none** |
| `Backdrop` layer, unpremultiplied, **50 % alpha** | 0.5508 | 0.4355 | 0.2566 | **none** |

Every profile is **monotonic through the edge** — core, fall-off, field, no feature at the source boundary.
Stored alpha is 1.0000 across the run in every case, so there is no fractional-alpha fringe to attribute to
anything. The separate dip metric, printed at four blur radii (0/8/16/32 px) for opaque and 50 % discs in
both alpha types, reads **0.0 % in all sixteen combinations**. And the two alpha types produce *identical*
values to four decimals, so there is no premultiply error in this path to find.

**What this establishes, and what it does not:**

- **Established:** the harness's blur path — image filter and `Backdrop` layer, premultiplied and straight,
  full alpha and half, with and without a kernel — does not produce a dark ring, a negative lobe or an
  alpha fringe at a bright edge. Kolvir's shipped frost mechanism is *not* implicated by this shape.
- **Not established at the time of writing that bullet:** whether our presented pixels were clean on that
  panel. **It is established now** — §9.7.1 measures the capture the second monitor returned and finds a
  monotonic profile with the inter-blob trough ten codes *above* the field, so the ring is not in our pixels.
  The capture written on every `H` and every move
  (`capture-<n>-<monitor>-<w>x<h>-<rung>-<tone>.png`) is exactly that check, and it has now been read.
- **What the photo settles:** the ring is not the frame's hard edges being sharpened — but a
  *content-dependent* downstream effect was still open at that point, and the blurred content is the only
  content in the frame whose bright part is above SDR white spread over a large soft area, which is precisely
  what a display's tone mapping or local dimming reacts to most. **§9.7.1 then closed it with the capture.**
- **The two instruments that decide it**, both now in the harness: the **`B` key** turns the backdrop blur
  off and redraws the same dots plainly — a ring that survives means it is added after our pixels, a ring
  that vanishes means it is in the blur path; and the **capture PNG** compares our pixels against what the
  panel shows.

Two things the pane's owner can check outside the harness, in five seconds each: set that monitor's
**sharpness to its neutral/0 setting** (or a neutral picture mode) and see whether the ring survives, and
confirm with `B` whether the ring is present at the dot's own edge **before** any blur.

This is deliberately **not** part of the HDR recommendation: a defect in the backdrop path would be its own
fix in `src/`, and the working-space conclusion does not depend on it either way.

**The best remaining explanation needs no bug at all, and it is a prediction the panel can settle.** Do the
arithmetic on the blur rather than on the filter: a blur of a disc reads `0.5 × core + 0.5 × field` at the
disc's own edge. With the scene's numbers — a 4× blob on the 0.19× field — the edge value is about
`0.5 × 2.8 + 0.5 × 0.19 = 1.65×` after the blur softens the core, and a brighter blob crosses 2× further
out. **The measured effective ceiling of the G8 is ≈2.0× (§9.2)**, so on a panel that clips there, the
contour where the blurred content crosses the ceiling is a visible ring — and where it sits depends on the
blob's brightness, not on the disc's geometry. That is exactly "right in the centre, a darker ring, then
right again outside", produced by a display clipping a smooth ramp that passes through its knee (Mach
banding at the plateau), with nothing wrong in the application.

Read off our own working surface after the blur (the harness prints this table at start-up, and the blobs
are labelled in the window), the ceiling crossings are:

| Blob (labelled) | Blurred core | 1.00× | 1.50× | 2.00× | 2.25× | 2.50× | 3.00× | 4.00× |
|---|---|---|---|---|---|---|---|---|
| 1.0× | 0.73× | never | never | never | never | never | never | never |
| 1.8× | 1.25× | 0.67 (in) | never | never | never | never | never | never |
| 2.6× | 1.78× | 1.06 (out) | 0.56 (in) | never | never | never | never | never |
| 3.3× | 2.31× | >1.5 out | 0.89 (in) | 0.50 (in) | 0.22 (in) | never | never | never |
| 4.1× | 2.81× | >1.5 out | 1.11 (out) | 0.78 (in) | 0.67 (in) | 0.44 (in) | never | never |
| 4.9× | 3.36× | >1.5 out | 1.22 (out) | 0.94 (in) | 0.83 (in) | 0.72 (in) | 0.44 (in) | never |
| 5.7× | 3.88× | >1.5 out | >1.5 out | **1.17** (out) | **1.00** (edge) | 0.89 (in) | 0.67 (in) | never |
| 6.5× | 4.38× | >1.5 out | >1.5 out | 1.28 (out) | 1.17 (out) | 1.06 (out) | 0.83 (in) | 0.39 (in) |
| 7.2× | 4.93× | >1.5 out | >1.5 out | 1.28 (out) | 1.22 (out) | 1.11 (out) | 0.94 (in) | 0.61 (in) |
| 8.0× | 5.45× | >1.5 out | 1.44 (out) | 1.28 (out) | 1.22 (out) | 1.11 (out) | 1.00 (edge) | 0.72 (in) |

Cells are the radius where the blurred profile crosses that ceiling, **as a fraction of the dot's own
18 px radius**; `in` is inside the dot, `out` outside it, `>1.5 out` means no crossing within 27 px (half
the dot spacing, where the neighbouring dot begins to contaminate the scan). Measured from our own
pixels, not from the `0.5 × core + 0.5 × field` approximation — the blur flattens the core, so a dot
labelled 4.1× reads 2.81× at its centre, not 4×.

**What the second monitor reported, verbatim:** "no ring at all on the first two blobs; the third has a
barely visible ring that looks *smaller* than the underlying dot; the fourth has a noticeable ring,
possibly also smaller; the fifth, sixth and seventh have very noticeable rings that grow *slightly* with
each blob and sit around the size of the underlying dot."

That observation gives two independent constraints, and they nearly meet:

1. **Presence** — a ring needs the blurred core to exceed the ceiling. Blob 1 (0.73×) and blob 2 (1.25×)
   are clean, so the ceiling is **above 1.25×**; blob 3 (1.78×) shows a faint ring, so it is **below
   1.78×**. That alone brackets the second panel to **(1.25×, 1.78×)** — and it *excludes* the 2.00×
   column, which predicts no ring at all on blob 3.
2. **Radius** — the rings on blobs 5–7 sit "around the size of the dot" and grow slowly. At 1.50× they
   would be at 1.11, 1.22 and beyond 1.5 radii, a 35 % growth that puts blob 7's contour nearly at the
   midpoint between dots, which is not "slightly". At 1.75× they read ≈0.95, ≈1.08 and ≈1.3 radii. So the
   radius test prefers the **upper half** of the bracket.

**Then the same run measured both panels' ceilings directly, and the two numbers do not agree — which is the
finding.** With both HDR monitors attached, `ProbeAll` read `\\.\DISPLAY1` at **390 nits (1.92×)** and
`\\.\DISPLAY3` at **430 nits (2.12×)**, both 10-bit HDR10 PQ (§9.2.1). Against the *nominal* painted values
— which is the arithmetic the observation was checked with — the row matches all seven blobs:

| blob | core (painted) | value at its own edge, `0.5·core + 0.5·0.188` | crosses 2.12× at | observed |
|---|---|---|---|---|
| 1, 2 | 1–2× | 0.59× / 1.09× | nowhere | no ring ✓ |
| 3 | 3× | 1.59× | inside the dot | "barely visible, smaller than the dot" ✓ |
| 4 | 4× | **2.09× — 1 % under the ceiling** | just inside the edge | "noticeable, possibly smaller" ✓✓ |
| 5 | 5× | 2.59× | just outside the edge | "very noticeable, around the size of the dot" ✓ |
| 6, 7 | 6–7× | 3.09× / 3.59× | further out, slowly | "slightly bigger each time" ✓ |

The fourth row is the one that names the mechanism: the blob's edge value lands **2.09× against a ceiling of
2.12×**, a 1 % margin, which is exactly why that ring is described as *near* the dot rather than clearly
inside or outside it. Nothing about that is a coincidence of the scene; it is the display's ceiling drawn as
a contour.

**But the measured profile says something the nominal arithmetic cannot: the blur attenuates the core**, and
the *domain* the profile is read in matters as much as the value. Read in the working space's own channels, the
blur pulls each disc's centre down to ≈**0.81** of its painted value at this radius (σ = 12, R = 24) — the
third disc's core is **2.11×, not 3×**. §9.7.2 carries the corrected row and the presence test that follows
from it: the discs that ring are the ones whose core crosses the point where the display's mapping stops being
smooth, and on `DISPLAY3` that point is between **1.48×** (the second disc, which never rings) and **2.11×**
(the third, which rings faintly) — half a percent under its reported **2.12×**. The "1.6–1.75×" figure this
section carried for a while was an artefact of two stacked mistakes — channels read after the Rec2020→sRGB
rotation, over discs that were white and radius 18 rather than cyan and radius 24 — so it is retired. The
honest line is that **a measurement made on the wrong geometry was wrong**, not that the panel disagreed with
`GetDesc1`.

**But the presence test describes discs crossing a corner, and says nothing about whether a panel has one.**
The run in §9.7.3 settles that, and it went against the reading above: `DISPLAY1` reports **1.92×** — inside
that bracket, so every disc from the third up should have ringed — and shows **no contour in any state**,
including no curve with its content clamped at 6.00×. A panel that rolls 6× content down to 1.9× smoothly has no
edge to draw; one that bends sharply does. So:

- **`MaxLuminance` is the right number to aim a shoulder at**, and it is **not** a predictor of whether a
  display needs one. The lower-reporting panel needed nothing; the higher-reporting one needed a shoulder.
- The rule that survives is the **defensive** one: never hand a display content above its advertised peak,
  because the capability query cannot tell you which panels will draw a contour and the artefact lands in
  shipped content. §8.1 item 4 carries that, with the measured cost of obeying it.

What remains genuinely open is the shape of the bend, not its position: **is the region inside the contour flat,
or still graded?** A plateau means the display clips; a smooth gradient means its curve bends a little below the
descriptor. That is in `README-run.md` §3, and it is the one thing about the ring that a picture answers better
than a table.

Either way **no Kolvir code is implicated by this row**: the ring appears only above the ceiling and tracks
brightness rather than the source geometry, which is the one thing the blur path provably does not do (the
sixteen configurations above).

#### 9.7.1 The capture from `DISPLAY3`, measured: our pixels are clean on the second panel

The user returned `capture-02-...-DISPLAY3-1200x1000-pq.png` — our own pixels, on the second monitor, on rung
2 (HDR10 PQ), at 1200×1000. It was measured rather than looked at: a horizontal profile through the blob row
at y = 755, sampled every 5 px across the first two blobs.

| Position | Value (R, G, B) | What it is |
|---|---|---|
| x = 20 | 119, 119, 119 | the neutral field |
| x = 60 | **119, 189, 238** | the first blob's core (cyan-green) |
| x = 65 → 95 | 187, 182, 174, 164, 152, 141, 133, 129 (green) | monotonic fall-off, no feature anywhere in it |
| x = 100–105 | **120–121, 129–131, 137–139** | the trough between the two blobs — **ten codes *above* the field, not below it** |
| x = 145–150 | **149, 237, 255** | the second blob's core |
| x = 190 | 131, 152 | falling, then rising again toward the third blob |

**Two things are proved by that row.** First, the profile is monotonic through every edge: no negative lobe,
no dip, no ring of any kind. Second, the trough between two blobs reads **129 against a field of 119** — ten
codes *above* the background rather than below it, which is exactly what a positive-only blur of two bright
discs must produce from their overlapping tails. A premultiply error, a negative-lobe kernel or a
straight-alpha blend would all put that trough *below* the field. Nothing does.

**So the ring is not in our pixels: it is produced after present, and the arithmetic identifies it as the
display's ceiling drawn as a contour** — blob four's edge at 2.09× against `DISPLAY3`'s 2.12×. That closes
the ring, clears the frost, and leaves a design point rather than a bug: handing a display content above its
ceiling makes that display's own clipping visible, and the fix is a tone map fitted to a measured ceiling
(§8.1 item 4), not a change to the blur.

**And it is the strongest portability statement in this report.** The same scene code, the same present path,
the same pixels, on a second display of a different type, with a different reported ceiling, and **our output
introduces no artefact on either** — the difference between the panels is entirely in what the panels do with
what they are given. Everything else about cross-panel portability here is inference from format selection
(§2.3); this is a measurement.

#### 9.7.2 Why the next build showed no rings at all, and why `T` looked inert

The run of `18faa23` reported the opposite of the run before it: **`T` looked almost identical on both
monitors, and there were no dark rings at all on either.** Both are defects in *this harness*, and both are
now fixed. Neither is evidence about the panels.

**`T` was inert because the window was never redrawn.** The tone operator itself was working — the check that
reads the presented image back confirmed the shoulder in the pixels — but `ToggleTone` rebuilt the image and
then captured it without calling `Frame()`, so the screen kept showing the previous frame until some unrelated
message forced a repaint. "Almost identical" was therefore guaranteed, and it is the more basic of the two
faults: **an experiment that changes the pixels and not the picture cannot produce a result.**

**The third defect was in the check itself, and it is the same mistake this report warns about elsewhere.**
The verification compared the operator's *output* — read through `PixelReader.Linear`, which rotates Rec.2020 to
sRGB primaries so the numbers match the rest of the report — against the operator's *input* in **linear
Rec.2020**, straight off the surface. Two colour domains, one subtraction: it reported a 0.79-nit error
concentrated in the cyan disc's red channel, which is exactly where Rec.2020 and sRGB differ most, and it read
as a half-float problem. Read in one domain the operator agrees with its own arithmetic to **0.02 nits**
(R/G/B 2.8164/4.4531/6.0000 → 1.8369/1.9688/1.9932 measured against 1.8374/1.9684/1.9933 predicted). The
check now reads both sides raw and says so in the transcript.

**A single fixed ceiling was the second half of the same problem.** The first build put every shoulder at
2.00×, nowhere near the boundary it needed to probe. One ceiling cannot bracket where a contour dies, and the
run had no way to move it without an environment variable. `T` now **cycles five states** and prints which one
it is in, with the rung, the chain format and the output's colour space, so two runs can be compared from the
transcript:

| `T` | State | Ceiling | Shoulder starts | Could ship? |
|---|---|---|---|---|
| 0 | no curve — what ships today, the display's own mapping does the compressing | — | — | today's behaviour |
| 1 | shoulder at the panel's **reported peak** | 2.12× (430 nits) | 1.06× | **yes** — white untouched to 0.08 % |
| 2 | shoulder at **1.5× the reported peak** — a measurement, above the panel's own limit | 3.18× (646 nits) | 1.59× | no — content still above the peak |
| 3 | shoulder at **0.75×** the reported peak | 1.59× (323 nits) | 0.79× | **no — probe, white at 0.952× (−4.8 %)** |
| 4 | shoulder at **1.25×** absolute | 1.25× (254 nits) | 0.62× | **no — probe, white at 0.907× (−9.3 %)** |

**Steps 3 and 4 put their knee below SDR white**, so they dim ordinary content and would break criterion 2 of
this spike if shipped. They exist to bracket where the contour dies, and they are labelled as probes in the
transcript, in the capture filenames and in the readme.

**The rings went for a reason that is measurable: the scene changed between the two builds.** Diffing the
blob row:

| | build that showed the rings (`b028f46`) | build that showed none (`18faa23`) |
|---|---|---|
| colour | **cyan, `SKColor(120, 200, 255)`** | white |
| radius | **24 px** | 18 px |
| pitch | **88 px** (row runs past the blur region's edge) | 56 px (all inside it) |
| blur | sigma 12 over `x < 596` | unchanged |
| core / nominal, measured | **≈0.87** at 4.1× | **≈0.68** at 4.1× |

So every core dropped about **22 %** — a smaller disc blurs down further, `1 − exp(−R²/2σ²)` with σ = 12 goes
from 0.865 at R = 24 to 0.675 at R = 18 — and, more decisively, **the chroma went**. What the user described
was a *darker blue* annulus: the contour was visible because it was chromatic against a cyan disc. Neutralise
the discs and the field and the same contour becomes a faint neutral step, which is exactly what "no rings at
all" looks like. The physics did not change; the visibility did.

**The restored row, measured in the working space's own channels.** The discs are back to the colour,
radius and pitch that produced the observation, with the brightness labelled above each — outside the disc,
because a label over a centre is sampled as if it were the core, which is a mistake this session made once
and the forecast caught. Crossing radii, as a fraction of each disc's own 24 px radius, read as the brightest
of the three channels in **linear Rec.2020 multiples of SDR white** — the domain the ceilings are stated in,
not the sRGB-primaries rotation `PixelReader.Linear` applies:

| Blob | core | at 1.92× (`DISPLAY1`) | at 2.12× (`DISPLAY3`) | what that should look like |
|---|---|---|---|---|
| 1.0× | 0.84× | never | never | no ring |
| 1.8× | 1.48× | never | never | no ring |
| 2.6× | **2.11×** | 0.38 (in) | **never — by 0.5 %** | a ring only on the dimmer panel; the marginal case |
| 3.3× | 2.76× | 0.75 (in) | 0.62 (in) | noticeable, **smaller** than the disc |
| 4.1× | 3.38× | 0.92 (in) | 0.83 (in) | near the edge, slightly in |
| 4.9× | 4.02× | 1.00 (edge) | 0.96 (in) | on the edge |
| 5.7× | 4.67× | 1.00 (edge) | 1.00 (edge) | at the edge — this disc straddles the blur region's boundary |
| 6.5× – 8.0× | **6.00×** (the clamp) | 1.00 (edge) | 1.00 (edge) | **sharp** discs at the rail: the contour is their own edge |

Two things about this table that are worth more than the fit itself.

**The core column can no longer exceed the clamp**, and it now reads exactly 6.00× for the three discs on the
right. The first version of it reported 6.21–6.31× for those discs — above a 6.00× clamp, which is impossible
for a value read out of the clamped image, and the reason was the same domain error as §9.7.2's third defect:
`PixelReader.Linear` rotates Rec.2020 to sRGB primaries, and for a cyan disc that rotation *lifts* a channel
above the clamp. The table is now read in the working space's own numbers and the clamp it was built with is
printed beside it.

**And the ring no longer needs a knee below the reported peak — it sits on the descriptor.** The presence test
runs off the two ends of this row: the second disc's core is **1.48×** and it never rings, the third's is
**2.11×** and it rings faintly, so the bend is bracketed by **(1.48, 2.11)**. The two panels report **1.92×**
and **2.12×**. `DISPLAY1`'s figure sits comfortably inside that bracket; `DISPLAY3`'s sits **half a percent
above** its upper end — the same half a percent by which the third disc misses it, which is why that contour is
"barely visible" rather than obvious, and why the discs either side of it are unambiguously one thing or the
other. The observations are not below the descriptor. They are on it.

That is a **better** result than the figure it replaces, and the correction is worth being blunt about: the
earlier "1.25×–1.78×" bracket came from two stacked domain mistakes — channels read after the Rec2020→sRGB
rotation, over discs that were white and radius 18 rather than cyan and radius 24. A measurement made on the
wrong geometry was wrong; the panel never disagreed with `GetDesc1`. The core column below shows the first
mistake directly: it once read 6.21–6.31× against a source clamped at 6.00×, which is impossible for a value
taken out of that source, and the rotation lifts a cyan disc's brightest channel by exactly that much (0.35134 /
0.55545 / 0.94951 in Rec.2020 units, clamped per channel at 6.00, rotated back → 6.3103 / 6.2617 / 6.2132).

**What this does not change:** the `DISPLAY3` capture measured in §9.7.1 was taken from the *previous* build,
so it proves our pixels were clean on that monitor for that scene. **The restored row now has its own capture**
— every `T` press writes one, and the `no curve` state on `DISPLAY3` was captured in the state that produced the
ring. Its name is `capture-<n>-<monitor>-<w>x<h>-<pq|sdr>-nocurve.png` in `spike-out/present/`; the user's copy
lives on their machine and has not been added to this branch, so what is committed is our own run's equivalent
for the same state. Any future report of an artefact can be settled from that pattern without a new build.

#### 9.7.3 The run that answered it, and the two things the descriptor cannot do

The five-state cycle (§9.7.2) was run on both panels. Read against the operator, step by step:

| Monitor | State | Observed |
|---|---|---|
| `DISPLAY1` (reports **1.92×**) | no curve (initial) | **no ring** |
| | shoulder at 1.92× | no ring |
| | shoulder at 1.44× (0.75× probe) | no ring |
| | shoulder at 1.25× (probe) | no ring |
| `DISPLAY3` (reports **2.12×**) | arrives in shoulder 1.25×, then **no curve** | **the ring is present** |
| | shoulder at 2.12× (reported peak) | **the ring is gone**, and stays gone |
| | shoulder at 1.59× (0.75× probe) | the ring is still gone |

**This is the first time the ring has been reproduced since the row was restored, and it was reproduced in the
mode that ships today** — no curve, on the panel that reports the *higher* peak. The panel that reports the
*lower* peak shows no contour in any state, including no curve, where its discs are still clamped at 6.00×
against a 1.92× panel.

**And the user repeated the cycle, which settles it: the contour appears on `DISPLAY3` only when the console says
`no curve`, and every shoulder state — 2.12×, 1.59× and 1.25× — is clean.** That is the answer to the question
this section has been circling for three builds, and it is cleaner than a ceiling sweep would have been. **The
ring exists only in the mode that ships today; any shoulder removes it.** Two consequences follow, and the first
one changes the recommendation's shape rather than its content.

**1. The rule does not need to know where the bend is.** A shoulder asymptotic at the advertised peak never
*reaches* the peak, so it never engages the clamp — whatever shape that clamp has, and wherever exactly it
starts. The descriptor's accuracy therefore governs only **how much headroom is wasted**, not **whether a contour
appears**. That is the property a toolkit author actually needs, because it means the recommendation survives
`MaxLuminance` being approximate, stale, or generous: too high a number wastes headroom and flattens highlights
sooner than necessary; it cannot reintroduce the artefact. Nothing in this recommendation depends on the
descriptor telling the truth about the bend.

**2. And three separate ceilings all removed it**, which says the safe zone is not a knife edge. That retires the
attempt to find the *largest* ceiling that still works: with every shoulder clean, the only thing pushing above
the peak would measure is how far over-range content can go before the clamp engages — a question about testing
the descriptor, not about shipping safely. `T` keeps a 1.5× step as an **optional extra** for anyone curious
about that, but the report does not block on it and the recommendation does not use it.

Two conclusions follow, and the second one corrects what §9.7 and §8.1 said an hour ago.

**1. A contour needs a corner in the display's mapping, not merely a crossing of its peak.** Both panels are
being handed the same 6.00× content and both have to compress it by roughly three stops into under one.
`DISPLAY1` does that without leaving a visible edge anywhere in the row — a smooth roll-off has no slope
discontinuity, so there is nothing for the eye to see. `DISPLAY3` bends sharply at its ceiling and draws one.
So the ring is not "content above the peak" but "content above a mapping that stops being smooth there", and
**the presence test that §9.7.2 built out of the disc brightnesses describes which *discs* cross a corner once
one exists** — it cannot say whether a given panel has one.

**2. `MaxLuminance` is the right number to aim a shoulder at, and it is not a way to predict whether a panel
needs one.** The lower-reporting panel needed nothing; the higher-reporting one needed a shoulder. That kills
the version of this conclusion that read "the bend is where the descriptor says it is, so the descriptor is
enough", and it replaces it with the defensive rule:

> **Never hand a display content above its advertised peak.** Not because every panel will draw a contour —
> `DISPLAY1` will not — but because **the capability query cannot tell which will**, and the cost of being
> wrong is a visible artefact in shipped content (the frost draws it), while the cost of being right is a
> measured amount of highlight flattening, given below.

That is a stronger argument for the toolkit owning a tone map than the one it replaces: it does not depend on
the descriptor being right about where the curve bends, only on the descriptor being an upper bound on what the
panel can show — which it is by construction.

**What each state actually costs.** The operator's parameters are `start = ceiling / 2`, `span = ceiling / 2`,
so the shoulder is the identity below half its ceiling and asymptotic at it:

| Ceiling | SDR white (1.00×) out | A 6.00× core out | Could ship? |
|---|---|---|---|
| no curve | 1.0000× | 6.000× (the panel then compresses it) | today's behaviour |
| **reported peak** — 1.92× / 2.12× | **0.9992× / 1.0000×** | 1.915× / 2.110× | **yes** — white untouched |
| 1.5× reported (the new step 2) | 1.0000× | 2.925× | no — still above the peak |
| 0.75× reported | **0.952× (−4.8 %)** | 1.436× | **no — probe, dims SDR white** |
| 1.25× absolute | **0.907× (−9.3 %)** | 1.249× | **no — probe, dims SDR white** |

**The two probe steps cannot be shipping configurations**, and that is now stated wherever they appear: their
knee sits at 0.72× and 0.62× of SDR white, so they dim ordinary content by 4.8 % and 9.3 % — which is exactly
the "less bright after each `T`" the user reported, and which would violate criterion 2 of this spike on a
`SKColor` button. **A shoulder at the reported peak leaves white untouched to within 0.08 %**; only the probes
move it.

**And the flattening is the price, not a defect.** Mapping a 6.00× core onto a panel that shows about 1.9×
squeezes the top two and a half stops into less than one, so a bright region grows and flattens — the "blur
looks more blown out" the user described. **That is the only possible outcome for content above the panel's
ceiling; the alternative is a contour.** Trying to keep both is not available, and the report should not
pretend otherwise.

**What the interior looks like — reported, with its confidence attached.** Asked directly, the user said:

> "There's a bit of fading to a darker color right at the edge of the ring itself, but it *looks* like once you
> get inside that, it's a uniform brightness to the center of the dot. It's hard to say for certain though."

So: **flat to the centre, with a narrow graded transition at the ring itself** — a clip with a narrow knee,
rather than a plateau with a hard step or a broad roll-off across the disc. **This is an observation by eye, at
the panel, reported as uncertain, and it is not instrumented.** It is recorded as exactly that, and it is *not*
promoted into the decision page, because nothing in the recommendation turns on it — which is why it was safe to
leave unknown, and is now also why it is safe to record as known-with-caveat.

Three things about it are worth stating:

1. **It is consistent with the numbers already in hand, with no strain.** The third disc's core is **2.11×** and
   it rings faintly against a reported **2.12×**; the second disc's **1.48×** never rings. A clip essentially at
   the descriptor lands inside the observed **(1.48, 2.11)** bracket, and a narrow transition band explains
   "barely" without needing a second property of the panel.
2. **It does not weaken the earlier conclusion that the descriptor cannot predict behaviour.** `DISPLAY1` still
   shows no contour at 6.00× content against a reported 1.92×. Two panels, two shapes: this one clips essentially
   at its figure, that one rolls off somewhere above it. **The shape differs; the rule is the same for both** —
   which is precisely why the rule is "never approach the number" rather than "model the number".
3. **A narrow knee is the hard case to see and the easy case to get wrong**, so it is worth one line of method:
   the eye cannot separate a plateau from a very short ramp, and this observation is at the resolution limit of
   looking. It is enough to rule out a *broad* roll-off on that panel, which is the only thing it was needed for.

The remaining optional extra is `T` step 2: all three shoulders removed the ring, so what is measured is "a
shoulder at or below the reported peak works", and nothing yet says how far above the peak a shoulder may sit
before the artifact returns. That is a question about the descriptor's accuracy, not about shipping safely, and
the report does not wait on it.

---

## 10. Manual test plan, for a real HDR display on Windows

This is what to open and what to look for, so the one thing that cannot be tested offscreen can be
tested the moment there is something to run. **A harness window exists now** (`-- present`, below);
what does **not** exist yet is a real Kolvir page doing this, so the window is the experiment rather than
the deliverable, and the button in the list is the proposal.

**What to open.** The spike ships the window: `dotnet run --project spike/Kolvir.Spike.Hdr -c Release --
present` (full instructions in `spike-out/README-run.md`). It is a standalone harness — one flip-model
swap chain, no change to `Win32D3D12Surface` — and it draws, in this order: the **two-area clipping
ladder** (seventeen 1.00×→5.00× values as 64×64 patches, then as 120-px-tall bars across the window, each
with a 50% scrimmed twin beneath it); a 48-step gradient from 1× to 10×; a field of 1×–8× blobs with an
8× highlight and its scrimmed twin; a backdrop blur over the blobs; and, below all of it, an ordinary SDR
strip cut from the `Buttons and input` demo page — a label, a button, a text box, a list with small
labels. **`H` toggles SDR/HDR in place, redrawing the same image**, so every criterion below is a
comparison between two states of one window rather than between two applications.

**What it prints while you look.** What the display reports about itself (`IDXGIOutput6::GetDesc1`:
both luminance peaks and their ratio, primaries, colour space, plus Windows' SDR white level), the
`CheckColorSpaceSupport` flags for both colour spaces before anything is attempted, the `HRESULT` of
`ResizeBuffers`, `SetColorSpace1` and `SetHDRMetaData` (with the exact HDR10 values written) on every
switch, a table of what the working surface holds at fourteen sample points **before** the present
conversion, and a **timeline of the output's colour space** for four seconds after each switch, so the
two-stage HDR entry has a time on it. A call that fails prints its `HRESULT` and method name and leaves
the window in SDR; it never carries on as if HDR had worked. The tone map is the identity — no curve of
ours — with a rail at 1.15× the larger of the panel's two reported peaks (never below 6.00×), printed at
start-up with the numbers it came from.

**Preconditions.** Windows HDR switched **on** for the display (Settings → Display → HDR), the app
windowed (not exclusive fullscreen), and the display's SDR-content-brightness slider left at default.
Take one screenshot with HDR on and one with HDR off, **after** the harness says the settle watch has
finished — the first appearance is not a valid sample (section 9.1).

**What a pass looks like:**

1. **The ladder's four numbers** — where each row's bars stop differing from their neighbours, and where
   each bar stops differing from its scrimmed twin (section 9.2). These are the measurement the section 2
   matrix could not make; two of them are the display's two peaks and two are cross-checks on them.
2. **The SDR strip is unchanged.** Compared with the HDR-off screenshot, the label, button, text box and
   list must look the same — same weight, same colour, same white level. This is criterion 2, and it is
   the check most likely to fail: a linear working space with the wrong white convention renders SDR
   content at 1/49th or at 1× the intended brightness, not in between.
3. **The scrim composites rather than crushing.** At multiples **below** the merging points, a scrimmed
   twin must be visibly dimmer than its bar and still clearly brighter than the surrounding grey. If a
   twin goes nearly black while its bar is bright, the working surface is blending in PQ, not linear.
4. **Nothing bands** beyond the obvious step edges of a deliberately stepped ramp, and no colour cast in
   the dark half (a PQ surface can band there; a 10-bit linear surface should not).
5. **The backdrop blur still looks like a blur** of HDR content, not a flat wash and not a clipped
   rectangle.
6. **No colour shifts in flat UI.** Compare a mid-grey panel border between HDR-on and HDR-off. A shift
   means the primaries or the white point are being applied twice.

**What to record.** The two settled screenshots, the four ladder numbers, whether the two rows merged in
the same place, and the console transcript. That set now covers everything that used to be unverifiable.

---

## 11. Rebuilding any of this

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
