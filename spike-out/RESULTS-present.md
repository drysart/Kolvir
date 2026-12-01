# HDR working space spike — measured results

Run 2026-12-01 14:47:00 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## `-- present` - minimal HDR present window

- Window: 1200x1000 client, hwnd 0x14407A4.
- Device: **Microsoft Basic Render Driver — software (WARP), LUID 0x0000000200005816, DXGI_ADAPTER_FLAG 0x4, key 1414-8c-0**.
- **This is WARP**: the format, the colour space and every `HRESULT` below are real, but nothing here proves how a GPU would present it.
- `IDXGIFactory2::CreateSwapChainForHwnd` -> 0x00000000 (format B8G8R8A8_UNORM, 3 buffers, FLIP_DISCARD, scaling STRETCH, 1200x1000).
- `IDXGISwapChain4` is available: `SetHDRMetaData` will be called with the values below.

| `DXGI_COLOR_SPACE_TYPE` | `CheckColorSpaceSupport` flags | present? | overlay? |
|---|---|---|---|
| 0 - `RGB_FULL_G22_NONE_P709` | 0x1 | True | False |
| 12 - `RGB_FULL_G2084_NONE_P2020` | 0x1 | True | False |

- `GRContext.CreateDirect3D` succeeded.
- A barrier-only command list is available: the back buffer is transitioned to PRESENT each frame.

The scene is drawn once into an `RgbaF16` surface tagged **linear / Rec.2020**, clamped at 4.926x SDR white (1000 nits), and that one image is presented through both chains. The conversion at present is Skia's own colour management: linear Rec.2020 to PQ/Rec.2020 for the HDR chain, linear Rec.2020 to sRGB (with the Rec.2020-to-sRGB primaries matrix) for the SDR chain.

- **Reference white: 203 nits.** BT.2408's HDR10 reference white, and the value step 1.2 measured Skia using: an sRGB white lands at PQ code 593 = 203 cd/m2.
- **Peak luminance assumed: 1000 nits, and it is an assumption.** It is the clamp of the identity tone map and the value written to `MaxMasteringLuminance`. It is *not* read from the panel: that needs `IDXGIOutput6::GetDesc1`, whose vtable slot could not be verified on the machine this harness was built on, and a wrong slot would crash it on yours. No tone curve is applied, so the only thing this number changes is where the clamp sits - every bar's absolute value is fixed by the reference white alone (1x = 203 nits, 10x = 2030 nits).

- Source image built: 1200x1000 `RgbaF16` linear/Rec.2020, clamped at 4.926x SDR white.
What the presented image holds, before any present conversion. 1.0 is SDR white, so a working space with headroom is the only reason these can be above 1:

| Sample point | Linear (multiples of SDR white) | Stored F16 |
|---|---|---|
| 1x bar | (1.0003, 0.9995, 0.9995) | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 |
| 2x bar | (2.0006, 1.9989, 1.9990) | halves r=2.000000 g=1.999023 b=1.999023 a=1.000000 |
| 4x bar | (3.9980, 3.9980, 3.9980) | halves r=3.998047 g=3.998047 b=3.998047 a=1.000000 |
| 10x bar | (4.9258, 4.9258, 4.9258) | halves r=4.925781 g=4.925781 b=4.925781 a=1.000000 |
| 8x highlight | (4.9309, 4.9264, 4.8471) | halves r=4.925781 g=4.925781 b=4.855469 a=1.000000 |
| 8x highlight under 50% scrim | (3.9810, 3.3406, 2.2987) | halves r=3.697266 g=3.373047 b=2.417969 a=1.000000 |
| 4x bar under 50% scrim | (1.9902, 1.9902, 1.9902) | halves r=1.990234 g=1.990234 b=1.990234 a=1.000000 |
| scene backdrop | (0.1877, 0.1877, 0.1877) | halves r=0.187744 g=0.187744 b=0.187744 a=1.000000 |
| control strip: list row text | (1.0003, 0.9995, 0.9995) | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 |
| control strip: white panel | (0.0285, 0.1588, 0.8464) | halves r=0.106812 g=0.157593 b=0.772461 a=1.000000 |

- Present images written to `spike-out/present/`: `present-scene-sdr.png` is the 8-bit chain's encode; `present-scene-hdr-clamped.png` and `present-scene-hdr-reinhard.png` are the 10-bit PQ encode decoded back for viewing, clamp and Reinhard respectively. PNG cannot carry HDR, so the HDR ones are what that chain's pixels mean, not what the panel shows.
- First `Present(1, 0)` succeeded in **SDR** mode (B8G8R8A8_UNORM, sRGB).

Press **H** in the window to switch between SDR and HDR presentation; **Esc** or the close button quits. The scene is byte-identical in both states - only the present path changes.

**Self-test mode** (`KOLVIR_SPIKE_PRESENT_SELFTEST=1`): presenting SDR, attempting HDR, returning to SDR, then exiting instead of waiting for a key.


- Switching to **HDR**: `R10G10B10A2_UNORM` + `DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020`.
  - `IDXGISwapChain::ResizeBuffers(3, 1200, 1000, R10G10B10A2_UNORM, 0)` -> 0x00000000
  - `IDXGISwapChain3::SetColorSpace1(RGB_FULL_G2084_NONE_P2020)` -> 0x00000000
- `IDXGISwapChain4::SetHDRMetaData(HDR10, 28 bytes)` -> 0x00000000; values: R(35400,14600) G(8500,39850) B(6550,2300) WP(15635,16450) MaxML 1000 nits, MinML 50/10000 nits, MaxCLL 1000, MaxFALL 400.
  - **HDR mode active**: the chain is 10-bit and tagged PQ/Rec.2020.


- Switching to **SDR**: `B8G8R8A8_UNORM` + `DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709`.
  - `IDXGISwapChain::ResizeBuffers(3, 1200, 1000, B8G8R8A8_UNORM, 0)` -> 0x00000000
  - `IDXGISwapChain3::SetColorSpace1(RGB_FULL_G22_NONE_P709)` -> 0x00000000

Self-test complete: every mode that could be entered was presented and the window is closing. Nothing above was hidden - a mode that could not be entered printed why.
