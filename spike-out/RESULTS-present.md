# HDR working space spike — measured results

Run 2026-12-01 18:13:47 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## `-- present` - minimal HDR present window

- Window: 1200x1000 client on `\\.\DISPLAY17`, hwnd 0xAB082C.
- Device: **Microsoft Basic Render Driver — software (WARP), LUID 0x0000000200005816, DXGI_ADAPTER_FLAG 0x4, key 1414-8c-0**.
- **This is WARP**: the format, the colour space and every `HRESULT` below are real, but nothing here proves how a GPU would present it.
- The window is on monitor **`\\.\DISPLAY17`**; outputs are matched against that name.

| Adapter | Description | LUID | Vendor:Device | Outputs |
|---|---|---|---|---|
| 0 **(ours)** | Microsoft Basic Render Driver | `0x0000000000005816` | 1414:008C | `\\.\DISPLAY17` 1920x1080 at (0,0) attached |
| 1 | Microsoft Basic Render Driver | `0x0000000000005756` | 1414:008C | **none** (`DXGI_ERROR_NOT_FOUND` on the first call) |
| 2 | Microsoft Basic Render Driver | `0x000000001774E2F7` | 1414:008C | **none** (`DXGI_ERROR_NOT_FOUND` on the first call) |

- 1 output(s) across every adapter; 1 of them were kept for matching. (`DXGI_ADAPTER_DESC1` laid out at 312 bytes; the SDK's is 312, and a mismatch here would misreport every LUID.)

- Output used: `\\.\DISPLAY17` on adapter 0, selected by monitor name match (`\\.\DISPLAY17`).

- **The device layer and `DXGI_ADAPTER_DESC1` disagree about this adapter's LUID**: it reported `0x0000000200005816`, and reading the structure directly gives `0x0000000000005816` (flags `0x2`). `DxgiAdapterDesc1` in `src/backends/Kolvir.Backend.Win32/Win32D3D12Interop.cs` declares `long AdapterLuidLow` + `uint AdapterLuidHigh` + `uint Flags`, which puts `AdapterLuidHigh` at offset 304 (the real `Flags`) and `Flags` at 308 (four bytes DXGI never writes). Both layouts are 312 bytes, so a size check passes - the shift is invisible. This probe uses the direct reading; the display-config match below needs it.

| EDID (from the registry) | Model | Max luminance | Max frame average | Min luminance | EOTF |
|---|---|---|---|---|---|
| `MSH` | HyperVMonitor | no CTA-861 HDR block | - | - | - |

| What the display reports (`IDXGIOutput6::GetDesc1`) | Value |
|---|---|
| Device | `\\.\DISPLAY17` |
| `MaxLuminance` (small patch) | **0.0 nits** |
| `MaxFullFrameLuminance` | 0.0 nits |
| `MinLuminance` | 0.0000 nits |
| `ColorSpace` | RGB_FULL_G22_NONE_P709 (SDR, the one a desktop normally reports) |
| `BitsPerColor` | 8 |
| Red primary | (0.0000, 0.0000) |
| Green primary | (0.0000, 0.0000) |
| Blue primary | (0.0000, 0.0000) |
| White point | (0.0000, 0.0000) |
| Windows SDR white level | not read |

- no active display-config path matched this adapter, so the SDR white level was not read.
- **`MaxLuminance` is 0.0 nits, which is not a plausible panel peak.** The clamp falls back to the harness default and the ladder's top is not where the panel ends.
- **`ColorSpace` is not PQ/Rec.2020**, so Windows is not in HDR mode for this display right now. The PQ chain can still be created, but the panel will be showing an SDR-converted image: switch Windows HDR on before judging anything here.

| Adapter | Description | LUID | Vendor:Device | Outputs |
|---|---|---|---|---|
| 0 **(ours)** | Microsoft Basic Render Driver | `0x0000000000005816` | 1414:008C | `\\.\DISPLAY17` 1920x1080 at (0,0) attached |
| 1 | Microsoft Basic Render Driver | `0x0000000000005756` | 1414:008C | **none** (`DXGI_ERROR_NOT_FOUND` on the first call) |
| 2 | Microsoft Basic Render Driver | `0x000000001774E2F7` | 1414:008C | **none** (`DXGI_ERROR_NOT_FOUND` on the first call) |

- 1 output(s) across every adapter; 1 of them were kept for matching. (`DXGI_ADAPTER_DESC1` laid out at 312 bytes; the SDK's is 312, and a mismatch here would misreport every LUID.)

| Monitor | Adapter | Friendly name | `MaxLum` | `MaxFullFrame` | ratio | bits | EDID max | EDID frame-avg | EDID min | EOTF |
|---|---|---|---|---|---|---|---|---|---|---|
| **\\.\DISPLAY17** (this window) | 0 | Generic PnP Monitor (`Remote_Monitor`) | 0 nits | 0 nits | - | 8 | no HDR block | - | - | - |

- **Two panels, two ceilings.** The `MaxLum`/`MaxFullFrame` gap is each display's own average-brightness story, and the EDID column is what each display advertises — so a ladder reading on one monitor can be compared against the other's claims without assuming they are alike. Where a row says `no HDR block`, that display did not advertise HDR static metadata at all.

- Identity tone map clamp: **6.00x SDR white** (1218 nits) - the harness default, because neither DXGI nor the EDID reported a plausible peak.
  The rail is deliberately above both of the panel's numbers and above the ladder's top of 5.00x: if it were not, the ladder would be measuring this harness instead of the display. Where the ladder or the gradient flattens should therefore be the panel, and the printed peaks are what to compare the reported merging points against.

- The small-area row lights 11.6% of the window and the large-area row 21.8%. The denominator is the whole window, control strip included, because average picture level is about the display rather than about the scene panel. Neither is a full-screen white field, so the large row engages the panel's sustained clamp but does not reach a true full-field limit; a maximised window would push it further.

- Colour space of the output before any switch: **RGB_FULL_G22_NONE_P709 (SDR, the one a desktop normally reports)**, unchanged over 3 s of polling (31 samples).

- `IDXGIFactory2::CreateSwapChainForHwnd` -> 0x00000000 (format B8G8R8A8_UNORM, 3 buffers, FLIP_DISCARD, scaling STRETCH, 1200x1000).
- `IDXGISwapChain4` is available: `SetHDRMetaData` will be called with the values below.

| `DXGI_COLOR_SPACE_TYPE` | `CheckColorSpaceSupport` flags | present? | overlay? |
|---|---|---|---|
| 0 - `RGB_FULL_G22_NONE_P709` | 0x1 | True | False |
| 10 - `RGB_FULL_G10_NONE_P709` (scRGB, needs an F16 chain) | 0x0 | False | False |
| 12 - `RGB_FULL_G2084_NONE_P2020` | 0x1 | True | False |

- **scRGB is not reported as presentable in this mode** (`RGB_FULL_G10_NONE_P709`), so HDR10 is the only HDR path here. That is a result, not a failure: the flag is a property of the mode, not of the code.
- `GRContext.CreateDirect3D` succeeded.
- A barrier-only command list is available: the back buffer is transitioned to PRESENT each frame.

The scene is drawn once into an `RgbaF16` surface tagged **linear / Rec.2020**, clamped at 6.00x SDR white (1218 nits), and that one image is presented through both chains. The conversion at present is Skia's own colour management: linear Rec.2020 to PQ/Rec.2020 for the HDR chain, linear Rec.2020 to sRGB (with the Rec.2020-to-sRGB primaries matrix) for the SDR chain.

- **Reference white: 203 nits.** BT.2408's HDR10 reference white, and the value step 1.2 measured Skia using: an sRGB white lands at PQ code 593 = 203 cd/m2.
- **The tone map is the identity**, and its clamp is **6.00x** (1218 nits): the harness default, because no plausible panel peak was reported. No curve is applied, so a bar's absolute value is fixed by the reference white alone (1x = 203 nits, 10x = 2030 nits).
  The clamp sits *above* the panel's own limit on purpose, and above the ladder's top of 5.00x, so that where the ladder or the gradient flattens is the display rather than this harness. If the reported peak is wrong, the flattening point moves with it - which is why the peak is printed above.

- Source image built: 1200x1000 `RgbaF16` linear/Rec.2020 at scale 1.000, clamped at 6.00x SDR white.
What the presented image holds, before any present conversion. 1.0 is SDR white, so a working space with headroom is the only reason these can be above 1:

| Sample point | Linear (multiples of SDR white) | Stored F16 |
|---|---|---|
| small ladder 1.00x bar | (1.0003, 0.9995, 0.9995) | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 |
| small ladder 1.00x twin | (0.4980, 0.4975, 0.4976) | halves r=0.497803 g=0.497559 b=0.497559 a=1.000000 |
| small ladder 2.00x bar | (2.0006, 1.9989, 1.9990) | halves r=2.000000 g=1.999023 b=1.999023 a=1.000000 |
| small ladder 2.00x twin | (0.9959, 0.9951, 0.9951) | halves r=0.995605 g=0.995117 b=0.995117 a=1.000000 |
| small ladder 4.00x bar | (3.9980, 3.9980, 3.9980) | halves r=3.998047 g=3.998047 b=3.998047 a=1.000000 |
| small ladder 4.00x twin | (1.9902, 1.9902, 1.9902) | halves r=1.990234 g=1.990234 b=1.990234 a=1.000000 |
| large ladder 4.00x bar | (3.9980, 3.9980, 3.9980) | halves r=3.998047 g=3.998047 b=3.998047 a=1.000000 |
| large ladder 4.00x twin | (1.9902, 1.9902, 1.9902) | halves r=1.990234 g=1.990234 b=1.990234 a=1.000000 |
| smooth ramp at 1.00x | (0.9991, 0.9990, 0.9985) | halves r=0.999023 g=0.999023 b=0.998535 a=1.000000 |
| smooth ramp at 2.00x | (1.9981, 1.9981, 1.9970) | halves r=1.998047 g=1.998047 b=1.997070 a=1.000000 |
| smooth ramp at 10.0x | (6.0000, 6.0000, 6.0000) | halves r=6.000000 g=6.000000 b=6.000000 a=1.000000 |
| A/B: A midpoint (50%) | (0.5015, 0.5015, 0.5015) | halves r=0.501465 g=0.501465 b=0.501465 a=1.000000 |
| A/B: B midpoint (50%) | (0.2156, 0.2156, 0.2156) | halves r=0.215576 g=0.215576 b=0.215576 a=1.000000 |
| A/B: C midpoint (50%, sRGB colour-space argument) | (0.5015, 0.5015, 0.5015) | halves r=0.501465 g=0.501465 b=0.501465 a=1.000000 |
| A/B: D midpoint (50%, pre-interpolated stops) | (0.2157, 0.2157, 0.2157) | halves r=0.215698 g=0.215698 b=0.215698 a=1.000000 |
| 8x highlight | (6.0834, 6.0096, 4.7196) | halves r=6.000000 g=6.000000 b=4.855469 a=1.000000 |
| 8x highlight under 50% scrim | (3.9810, 3.3406, 2.2987) | halves r=3.697266 g=3.373047 b=2.417969 a=1.000000 |
| scene backdrop | (0.1877, 0.1877, 0.1877) | halves r=0.187744 g=0.187744 b=0.187744 a=1.000000 |
| control strip: list row text | (1.0003, 0.9995, 0.9995) | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 |
| control strip: white panel | (0.0285, 0.1588, 0.8464) | halves r=0.106812 g=0.157593 b=0.772461 a=1.000000 |

- `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\present-scene-sdr.png`: the 8-bit chain's encode, exactly what the SDR present path draws.
- `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\present-scene-hdr-reinhard.png`: the 10-bit PQ encode decoded back through a Reinhard tone map for viewing.
- `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\present-scene-hdr-clamped.png`: the same PQ encode decoded back and clamped, i.e. what an SDR viewer of an HDR signal sees.
PNG cannot carry HDR, so the two HDR ones are what that chain's pixels mean, not what a panel shows. **Every `H` also writes a pair**, `toggle-<n>-<mode>.png`, in the same directory.

**Blur-halo diagnostic.** A dark ring at the edge of a bright dot is an overshoot: a filter with a negative lobe, or an alpha-premultiplication mistake. A Gaussian cannot make one. The number is how far the darkest pixel just outside the dot sits below the background - zero is no ring.

| Blur radius | premultiplied, opaque | premultiplied, 50% alpha | unpremultiplied, opaque | unpremultiplied, 50% alpha |
|---|---|---|---|---|
| 0 px | 0.0% | 0.0% | 0.0% | 0.0% |
| 8 px | 0.0% | 0.0% | 0.0% | 0.0% |
| 16 px | 0.0% | 0.0% | 0.0% | 0.0% |
| 32 px | 0.0% | 0.0% | 0.0% | 0.0% |

- Figure: `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\blur-diagnostic.png` - premultiplied above, unpremultiplied below; opaque dot above a 50 % dot; radii 0 px / 8 px / 16 px / 32 px left to right.
- Both surfaces were drawn clamped at 6.00x SDR white and tone-mapped only for the PNG; the numbers come from the stored F16 values, not from the picture.

**Edge profile.** Red channel in multiples of SDR white, stored F16, read left to right across the disc edge at 34 px radius. `alpha` is the stored alpha. A correct blur is monotonic through the edge: core, fall-off, field. A dip below **both** the core and the field at offset 0 is a premultiply mistake, not a kernel.

| Offset from the edge (px) | -6 | -4 | -2 | 0 | 2 | 4 | 6 | 8 | 10 | 12 |
|---|---|---|---|---|---|---|---|---|---|---|
| r: filter, premultiplied, full alpha | 0.6782 | 0.6270 | 0.5762 | 0.5249 | 0.4741 | 0.4265 | 0.3818 | 0.3435 | 0.3086 | 0.2766 |
| a: filter, premultiplied, full alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: filter, unpremultiplied, full alpha | 0.6782 | 0.6270 | 0.5762 | 0.5249 | 0.4741 | 0.4265 | 0.3818 | 0.3435 | 0.3086 | 0.2766 |
| a: filter, unpremultiplied, full alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: backdrop, premultiplied, full alpha | 0.9146 | 0.8374 | 0.7603 | 0.6836 | 0.6099 | 0.5400 | 0.4751 | 0.4197 | 0.3699 | 0.3259 |
| a: backdrop, premultiplied, full alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: backdrop, unpremultiplied, full alpha | 0.9146 | 0.8374 | 0.7603 | 0.6836 | 0.6099 | 0.5400 | 0.4751 | 0.4197 | 0.3699 | 0.3259 |
| a: backdrop, unpremultiplied, full alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: backdrop, no blur, premultiplied, full alpha | 1.4053 | 1.4053 | 1.4053 | 0.1876 | 0.1876 | 0.1876 | 0.1876 | 0.1876 | 0.1876 | 0.1876 |
| a: backdrop, no blur, premultiplied, full alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: backdrop, no blur, unpremultiplied, full alpha | 1.4053 | 1.4053 | 1.4053 | 0.1876 | 0.1876 | 0.1876 | 0.1876 | 0.1876 | 0.1876 | 0.1876 |
| a: backdrop, no blur, unpremultiplied, full alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: backdrop, premultiplied, 50% alpha | 0.5508 | 0.5122 | 0.4741 | 0.4355 | 0.3987 | 0.3640 | 0.3313 | 0.3035 | 0.2786 | 0.2566 |
| a: backdrop, premultiplied, 50% alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |
| r: backdrop, unpremultiplied, 50% alpha | 0.5508 | 0.5122 | 0.4741 | 0.4355 | 0.3987 | 0.3640 | 0.3313 | 0.3035 | 0.2786 | 0.2566 |
| a: backdrop, unpremultiplied, 50% alpha | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 | 1.0000 |

- `filter` draws the disc once through an image-filter blur; `backdrop` draws it plainly and then re-renders the region through a blurred `Backdrop`, which is how the frost and the scene's blur actually work; `no blur` keeps the layer and drops the kernel. If a dip appears in `backdrop` and not in `filter`, the defect is in how the backdrop is sampled against the layer's alpha. If it appears in `no blur` too, the kernel has nothing to do with it.

- First `Present(1, 0)` succeeded in **SDR** mode (B8G8R8A8_UNORM, sRGB).

Press **H** in the window to switch between SDR and HDR presentation; **B** turns the backdrop blur off and on; **Esc** or the close button quits. The scene is byte-identical between present modes - only the present path changes.

**Self-test mode** (`KOLVIR_SPIKE_PRESENT_SELFTEST=1`): presenting SDR, attempting HDR, returning to SDR, then exiting instead of waiting for a key.


- Switching to **HDR**: walking the present ladder from the top.
  - trying **rung 1 (scRGB)** first: F16 end to end, nothing to quantise.
  - **rung 1 not attempted**: `CheckColorSpaceSupport(10)` = 0x0 - this output does not report it presentable. Dropping to the next rung rather than presenting a colour space the display refused.
  - trying **rung 2 (HDR10 PQ)**: 10-bit PQ/Rec.2020.
  - `CheckColorSpaceSupport(12)` = 0x1 (presentable).
  - `ResizeBuffers(3, 1200, 1000, R10G10B10A2_UNORM, 0)` -> 0x00000000
  - `SetColorSpace1(12)` -> 0x00000000
- `IDXGISwapChain4::SetHDRMetaData(HDR10, 28 bytes)` -> 0x00000000; values: R(35400,14600) G(8500,39850) B(6550,2300) WP(15635,16450) MaxML 1000 nits, MinML 50/10000 nits, MaxCLL 1000, MaxFALL 400.
  - **rung 2 active**: the chain is 10-bit and tagged PQ/Rec.2020.
- wrote `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\capture-01-__-_DISPLAY17-1200x1000-pq.png` (H #1): our pixels after the present conversion, at 1200x1000 on rung 2. **If this PNG is clean and the panel is not, the artefact is downstream of us** - the compositor or the display, not the working space.
  - wrote `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\toggle-01-hdr.png` (the PQ encode, decoded back for viewing).
  - watching the display's reported colour space for 4 s (currently RGB_FULL_G22_NONE_P709 (SDR, the one a desktop normally reports)); every change is printed and the window is repainted, so the settled state is the one to judge.


- Switching to **SDR**: back to rung 3.
  - switching to **rung 3 (8-bit SDR)**.
  - `ResizeBuffers(3, 1200, 1000, B8G8R8A8_UNORM, 0)` -> 0x00000000
  - `SetColorSpace1(0)` -> 0x00000000
  - **rung 3 active**: 8-bit sRGB.
- wrote `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\capture-02-__-_DISPLAY17-1200x1000-sdr.png` (H #2): our pixels after the present conversion, at 1200x1000 on rung 3. **If this PNG is clean and the panel is not, the artefact is downstream of us** - the compositor or the display, not the working space.
  - wrote `C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike-out\present\toggle-02-sdr.png` (the sRGB encode, decoded back for viewing).
  - watching the display's reported colour space for 4 s (currently RGB_FULL_G22_NONE_P709 (SDR, the one a desktop normally reports)); every change is printed and the window is repainted, so the settled state is the one to judge.

Self-test complete: every mode that could be entered was presented and the window is closing. Nothing above was hidden - a mode that could not be entered printed why.
